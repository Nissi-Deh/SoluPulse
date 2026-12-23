using Microsoft.Extensions.Options;
using SoluPulse.Core.Corrections;
using SoluPulse.Core.Rules;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Monitoring;

/// <summary>
/// Boucle principale du service (EF-COL-01) : au démarrage, initialise la base, charge les règles,
/// reprend les corrections interrompues ; ensuite, lance chaque collecteur à sa fréquence (EF-COL-11)
/// et compacte l'historique une fois par jour.
/// </summary>
public sealed class MonitoringService(
    SqliteDatabase database,
    AlertStore alerts,
    MeasurementStore measurements,
    ExecutionJournal journal,
    SqliteAuditLog audit,
    AgentState state,
    DiagnosticRunner runner,
    CorrectionExecutor executor,
    ActionCatalog catalog,
    SettingsService settings,
    IOptions<AgentOptions> options,
    TimeProvider time,
    ILogger<MonitoringService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxClockJump = TimeSpan.FromDays(1);
    private static readonly TimeSpan RecoveryRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AggregateRetention = TimeSpan.FromDays(730);

    /// <summary>Corrections et journal d'audit : ils nomment les comptes Windows, donc deux ans au plus.</summary>
    public static readonly TimeSpan JournalRetention = SqliteAuditLog.Retention;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await StartAsync().ConfigureAwait(false);

        // Durées mesurées par une horloge qui ne recule jamais : changer l'heure du PC n'arrête pas les relevés.
        var started = time.GetTimestamp();
        var clock = time.GetUtcNow();
        var next = runner.Collectors.ToDictionary(c => c.Name, _ => TimeSpan.Zero, StringComparer.Ordinal);
        var nextCompaction = TimeSpan.FromMinutes(10);
        var nextRecovery = RecoveryRetry;
        var running = new List<Task>();

        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            var now = time.GetElapsedTime(started);
            foreach (var collector in runner.Collectors.Where(c => next[c.Name] <= now))
            {
                next[collector.Name] = now + collector.Interval;
                running.Add(runner.RunCollectorAsync(collector, waitIfRunning: false, stoppingToken));
            }

            running.RemoveAll(t => t.IsCompleted);

            if (now >= nextCompaction)
            {
                nextCompaction = now + TimeSpan.FromDays(1);
                var reference = time.GetUtcNow() - now;
                var clockJump = (reference - clock).Duration();
                clock = reference; // Un saut ne suspend le ménage qu'une journée.
                await CompactAsync(clockJump < MaxClockJump, stoppingToken).ConfigureAwait(false);
            }

            if (executor.RecoveryPending && now >= nextRecovery)
            {
                nextRecovery = now + RecoveryRetry;
                running.Add(RecoverAsync());
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));

        await Task.WhenAll(running).ConfigureAwait(false);

        async Task RecoverAsync()
        {
            try
            {
                var recovered = await executor.RecoverInterruptedAsync(stoppingToken).ConfigureAwait(false);
                if (recovered > 0)
                {
                    logger.LogWarning("{Count} correction(s) interrompue(s) traitée(s).", recovered);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reprise des corrections interrompues impossible.");
            }
        }

        async Task StartAsync()
        {
            logger.LogInformation("Démarrage du service SoluPulse {Version}.", typeof(MonitoringService).Assembly.GetName().Version);
            await database.InitializeAsync(stoppingToken).ConfigureAwait(false);

            var rules = RuleLoader.LoadDirectory(options.Value.RulesDirectory, catalog.Ids);
            foreach (var error in rules.Errors)
            {
                logger.LogError("Règle ignorée : {Error}", error);
            }

            state.RuleErrors = rules.Errors;
            state.Engine = new RuleEngine(rules.Rules);
            var orphans = state.Engine.Restore(await alerts.ListActiveAsync(stoppingToken).ConfigureAwait(false));
            await runner.CloseOrphansAsync(orphans, stoppingToken).ConfigureAwait(false);
            logger.LogInformation("{Count} règles chargées depuis {Directory}.", rules.Rules.Count, options.Value.RulesDirectory);

            await RecoverAsync().ConfigureAwait(false);
            await settings.GetAsync(stoppingToken).ConfigureAwait(false);
            state.Ready = true;
        }
    }

    /// <param name="clockReliable">Faux si l'heure du PC vient de sauter : rien de daté n'est alors supprimé.</param>
    /// <param name="cancellationToken">Arrêt du service.</param>
    private async Task CompactAsync(bool clockReliable, CancellationToken cancellationToken)
    {
        if (!clockReliable)
        {
            logger.LogWarning("L'heure du PC a changé de plus d'un jour depuis le dernier ménage : aucune donnée ancienne n'est supprimée aujourd'hui.");
            return;
        }

        try
        {
            var retention = (await settings.GetAsync(cancellationToken).ConfigureAwait(false)).DetailRetentionDays;
            var deleted = await measurements.CompactAsync(time.GetUtcNow(), TimeSpan.FromDays(retention), AggregateRetention, cancellationToken).ConfigureAwait(false);
            if (deleted > 10_000)
            {
                await database.VacuumAsync(cancellationToken).ConfigureAwait(false);
            }

            logger.LogInformation("Historique compacté : {Deleted} mesures agrégées.", deleted);

            var now = time.GetUtcNow();
            var executions = await journal.PurgeAsync(now - JournalRetention, cancellationToken).ConfigureAwait(false);
            var entries = await audit.PurgeAsync(now - JournalRetention, now, cancellationToken).ConfigureAwait(false);
            if (executions + entries > 0)
            {
                logger.LogInformation("Durée de conservation : {Executions} corrections et {Entries} entrées d'audit retirées.", executions, entries);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Échec du compactage de l'historique.");
        }
    }
}
