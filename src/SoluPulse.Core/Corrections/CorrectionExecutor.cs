using System.Collections.Concurrent;
using System.Security.Cryptography;
using SoluPulse.Core.Audit;

namespace SoluPulse.Core.Corrections;

/// <summary>La fiche présentée à l'utilisateur avant validation (EF-COR-02).</summary>
public sealed record PreparedCorrection(
    string Token,
    ActionDescriptor Action,
    Guid? AlertId,
    IReadOnlyDictionary<string, string> Parameters,
    ActionEstimate Estimate,
    DateTimeOffset ExpiresAt);

public sealed record CorrectionResult(Guid? ExecutionId, ExecutionState State, string Message, VerificationResult Verification);

/// <summary>
/// Où en est la correction en cours. <paramref name="Key"/> est son jeton de validation, déjà consommé : il distingue
/// deux corrections du même utilisateur. <paramref name="Percent"/> est nul tant que l'outil ne le donne pas.
/// </summary>
public sealed record CorrectionProgress(string UserSid, string Key, string Step, double? Percent);

public sealed class CorrectionRejectedException(string message) : Exception(message);

/// <summary>
/// Applique les actions du catalogue. Une action ne peut s'exécuter qu'avec le jeton à usage unique
/// délivré par <see cref="PrepareAsync"/>, c'est-à-dire après que la fiche a été affichée, puis
/// validée par le même utilisateur Windows (EF-COR-01). Seule exception : les actions marquées
/// automatiques, sans risque et sans paramètre, que SoluPulse peut lancer seul si l'utilisateur l'a
/// laissé activé (<see cref="ExecuteAutomaticAsync"/>). Avant d'agir, l'exécuteur journalise, tente
/// un point de restauration (EF-COR-03) et sauvegarde l'état (EF-COR-04).
/// Après, il relance la règle (EF-COR-06) et inscrit le résultat au journal d'audit (EF-COR-05).
/// </summary>
/// <remarks>
/// Une correction commencée va jusqu'au bout et laisse toujours sa trace, même si l'application se ferme :
/// l'annulation de l'appel ne compte qu'avant le début. Seul l'arrêt du service (<c>shutdown</c>)
/// l'interrompt ; elle reste alors « en cours » et est reprise au démarrage suivant.
/// </remarks>
public sealed class CorrectionExecutor(
    ActionCatalog catalog,
    IExecutionJournal journal,
    IAuditLog audit,
    IRestorePointService restorePoints,
    IAlertVerifier verifier,
    TimeProvider timeProvider,
    DiskActivity? disks = null,
    CancellationToken shutdown = default) : IDisposable
{
    public static readonly TimeSpan ValidationWindow = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PendingCorrection> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CorrectionProgress? _current;

    /// <summary>La correction en cours, une seule à la fois ; nul s'il n'y en a pas.</summary>
    public CorrectionProgress? Current => _current;

    public async Task<PreparedCorrection> PrepareAsync(
        string actionId,
        Guid? alertId,
        IReadOnlyDictionary<string, string> parameters,
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        var action = catalog.Get(actionId);
        var context = new ActionContext(parameters, caller);
        await action.ValidateAsync(context, cancellationToken).ConfigureAwait(false);
        var estimate = await action.EstimateAsync(context, cancellationToken).ConfigureAwait(false);

        PurgeExpired();
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var expiresAt = timeProvider.GetUtcNow() + ValidationWindow;
        _pending[token] = new PendingCorrection(action, alertId, parameters, caller, expiresAt);
        return new PreparedCorrection(token, action.Descriptor, alertId, parameters, estimate, expiresAt);
    }

    /// <summary>L'utilisateur a refusé : le jeton est détruit et le refus journalisé.</summary>
    public async Task CancelAsync(string token, CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (_pending.TryGetValue(token, out var pending) && pending.Caller.UserSid == caller.UserSid && _pending.TryRemove(token, out _))
        {
            await audit.AppendAsync(
                new AuditEntry(timeProvider.GetUtcNow(), "Refus", pending.Action.Descriptor.Id, null, pending.AlertId, nameof(ExecutionOrigin.Utilisateur), caller.UserName, null, "Refusée par l'utilisateur", null),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<CorrectionResult> ExecuteAsync(string token, CallerIdentity caller, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (!_pending.TryGetValue(token, out var pending) || pending.ExpiresAt < now)
        {
            _pending.TryRemove(token, out _);
            throw new CorrectionRejectedException("Validation absente ou expirée : la fiche de correction doit être réaffichée.");
        }

        if (!string.Equals(pending.Caller.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
        {
            throw new CorrectionRejectedException("La correction doit être validée par l'utilisateur qui l'a demandée.");
        }

        // Usage unique : un second appel avec le même jeton échoue.
        if (!_pending.TryRemove(token, out _))
        {
            throw new CorrectionRejectedException("Cette validation a déjà été utilisée.");
        }

        return await RunAsync(pending.Action, pending.AlertId, pending.Parameters, caller, ExecutionOrigin.Utilisateur, now, token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Exécution sans fiche, décidée par SoluPulse. Réservée aux actions du catalogue marquées
    /// automatiques (faible risque, sans paramètre) : toute autre action est refusée. L'exécution
    /// passe par les mêmes étapes et le même journal qu'une correction validée.
    /// </summary>
    public async Task<CorrectionResult> ExecuteAutomaticAsync(string actionId, Guid? alertId, CancellationToken cancellationToken)
    {
        var action = catalog.Get(actionId);
        var descriptor = action.Descriptor;
        if (!descriptor.Automatic || descriptor.Kind != ActionKind.Systeme || descriptor.Risk != RiskLevel.Faible || (descriptor.ParameterNames?.Count ?? 0) > 0)
        {
            throw new CorrectionRejectedException($"L'action « {descriptor.Title} » demande la validation de l'utilisateur.");
        }

        return await RunAsync(action, alertId, new Dictionary<string, string>(), CallerIdentity.Automatic, ExecutionOrigin.Automatique, timeProvider.GetUtcNow(), Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
    }

    private async Task<CorrectionResult> RunAsync(
        ISystemAction action,
        Guid? alertId,
        IReadOnlyDictionary<string, string> parameters,
        CallerIdentity caller,
        ExecutionOrigin origin,
        DateTimeOffset validatedAt,
        string key,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var repair = false;
        try
        {
            if (DiskActivity.IsRepair(action.Descriptor) && disks is not null && !(repair = disks.TryBeginRepair()))
            {
                throw new CorrectionRejectedException("Un test est en cours sur un disque branché. Attendez sa fin ou arrêtez-le, puis réessayez.");
            }

            // Les paramètres sont revalidés : l'état du PC a pu changer depuis l'affichage de la fiche.
            var context = new ActionContext(parameters, caller);
            await action.ValidateAsync(context, cancellationToken).ConfigureAwait(false);

            var record = new ExecutionRecord(
                Guid.NewGuid(), action.Descriptor.Id, alertId, origin, parameters,
                caller, validatedAt, timeProvider.GetUtcNow(), null, ExecutionState.EnCours, null, null,
                VerificationResult.NonApplicable, null);
            await journal.BeginAsync(record, cancellationToken).ConfigureAwait(false);
            _current = new CorrectionProgress(caller.UserSid, key, "Préparation", null);
            context = context with { Progress = new PercentReporter(this, key) };

            ActionOutcome outcome;
            try
            {
                outcome = await ApplyAsync(action, record.Id, context).ConfigureAwait(false);
            }
            catch (Exception ex) when (!shutdown.IsCancellationRequested)
            {
                outcome = ActionOutcome.Failed($"Correction non appliquée : {ex.Message}");
            }

            Step("Vérification du résultat");
            var verification = outcome.Success && alertId is { } verifiedAlert && !action.Descriptor.RequiresReboot
                ? await VerifyAsync(verifiedAlert).ConfigureAwait(false)
                : VerificationResult.NonApplicable;
            return await FinishAsync(record, outcome.Success ? ExecutionState.Reussie : ExecutionState.Echouee, outcome.Message, verification).ConfigureAwait(false);
        }
        finally
        {
            _current = null;
            if (repair)
            {
                disks!.EndRepair();
            }

            _gate.Release();
        }
    }

    /// <summary>Le pourcentage appartient à l'étape : il repart de zéro avec elle.</summary>
    private void Step(string name)
    {
        if (_current is { } current)
        {
            Update(current.Key, progress => progress with { Step = name, Percent = null });
        }
    }

    /// <summary>Sans effet si la correction <paramref name="key"/> n'est plus celle en cours : un outil peut lui survivre.</summary>
    private void Update(string key, Func<CorrectionProgress, CorrectionProgress> change)
    {
        while (_current is { } current && current.Key == key)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _current, change(current), current), current))
            {
                return;
            }
        }
    }

    private sealed class PercentReporter(CorrectionExecutor executor, string key) : IProgress<double>
    {
        public void Report(double value) => executor.Update(key, progress => progress with { Percent = Math.Clamp(value, 0, 100) });
    }

    /// <summary>Point de restauration, sauvegarde, action, et retour à l'état précédent si l'action échoue.</summary>
    private async Task<ActionOutcome> ApplyAsync(ISystemAction action, Guid executionId, ActionContext context)
    {
        var descriptor = action.Descriptor;
        if (descriptor.Kind == ActionKind.Guide)
        {
            return await action.ExecuteAsync(context, shutdown).ConfigureAwait(false) with { Success = true };
        }

        // Un point de restauration est tenté avant chaque action. S'il échoue (protection du système
        // désactivée, disque plein…), une action à faible risque continue avec sa propre sauvegarde ;
        // au-delà, elle n'est pas appliquée.
        var restoreNote = "";
        if (descriptor.RequiresRestorePoint)
        {
            Step("Création du point de restauration");
            var restorePoint = await restorePoints.CreateAsync($"SoluPulse - {descriptor.Title}", shutdown).ConfigureAwait(false);
            if (!restorePoint.Success && descriptor.RestorePointMandatory)
            {
                return ActionOutcome.Failed($"Correction non appliquée : le point de restauration n'a pas pu être créé ({restorePoint.Message}).");
            }

            if (!restorePoint.Success)
            {
                restoreNote = $" (Point de restauration non créé : {restorePoint.Message}.)";
            }
        }

        string? backup = null;
        if (descriptor.Reversible)
        {
            Step("Sauvegarde de l'état actuel");
            backup = await action.BackupAsync(context, shutdown).ConfigureAwait(false);
            if (backup is null)
            {
                return ActionOutcome.Failed("Correction non appliquée : la sauvegarde de l'état a échoué.");
            }

            await journal.SaveBackupAsync(executionId, backup, CancellationToken.None).ConfigureAwait(false);
            context = context with { Backup = backup };
        }

        ActionOutcome outcome;
        Step("Correction en cours");
        try
        {
            outcome = await action.ExecuteAsync(context, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            outcome = ActionOutcome.Failed(ex.Message);
        }

        if (!outcome.Success && backup is not null)
        {
            var rollback = await TryUndoAsync(action, context, backup).ConfigureAwait(false);
            outcome = outcome with { Message = $"{outcome.Message} Retour à l'état précédent : {rollback.Message}" };
        }

        return outcome with { Message = outcome.Message + restoreNote };
    }

    /// <summary>La correction est faite : une vérification impossible ne la transforme pas en échec.</summary>
    private async Task<VerificationResult> VerifyAsync(Guid alertId)
    {
        try
        {
            return await verifier.VerifyAsync(alertId, shutdown).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Quelle que soit l'erreur, le résultat de la correction doit être enregistré.
        catch (Exception)
#pragma warning restore CA1031
        {
            return VerificationResult.Indeterminee;
        }
    }

    /// <summary>Le bouton « Annuler » (EF-COR-04).</summary>
    public async Task<CorrectionResult> UndoAsync(Guid executionId, CallerIdentity caller, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var repair = false;
        try
        {
            var record = await journal.GetAsync(executionId, cancellationToken).ConfigureAwait(false)
                ?? throw new CorrectionRejectedException("Exécution introuvable.");
            if (record.State != ExecutionState.Reussie || record.UndoneAt is not null)
            {
                throw new CorrectionRejectedException("Seule une correction réussie et non annulée peut être annulée.");
            }

            if (record.Backup is null || !catalog.Contains(record.ActionId))
            {
                throw new CorrectionRejectedException("Cette correction n'est pas réversible.");
            }

            var action = catalog.Get(record.ActionId);
            if (DiskActivity.IsRepair(action.Descriptor) && disks is not null && !(repair = disks.TryBeginRepair()))
            {
                throw new CorrectionRejectedException("Un test est en cours sur un disque branché. Attendez sa fin ou arrêtez-le, puis réessayez.");
            }

            _current = new CorrectionProgress(caller.UserSid, executionId.ToString("N"), "Retour à l'état précédent", null);
            var outcome = await TryUndoAsync(action, new ActionContext(record.Parameters, caller), record.Backup).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            if (outcome.Success)
            {
                await journal.MarkUndoneAsync(executionId, now, outcome.Message, CancellationToken.None).ConfigureAwait(false);
            }

            await audit.AppendAsync(
                new AuditEntry(now, "Annulation", record.ActionId, executionId, record.AlertId, nameof(ExecutionOrigin.Utilisateur), caller.UserName, now, outcome.Success ? "Réussie" : "Échouée", outcome.Message),
                CancellationToken.None).ConfigureAwait(false);
            return new CorrectionResult(executionId, outcome.Success ? ExecutionState.Annulee : record.State, outcome.Message, VerificationResult.NonApplicable);
        }
        finally
        {
            _current = null;
            if (repair)
            {
                disks!.EndRepair();
            }

            _gate.Release();
        }
    }

    /// <summary>Des corrections interrompues attendent le bon moment pour être annulées.</summary>
    public bool RecoveryPending { get; private set; }

    /// <summary>
    /// Au démarrage du service : toute exécution restée « en cours » a été interrompue (coupure,
    /// plantage). Si une sauvegarde existe, l'état précédent est restauré ; sinon l'exécution est
    /// marquée interrompue (ENF-FIA-02).
    /// </summary>
    /// <returns>Le nombre d'exécutions traitées ; celles qui sont reportées restent « en cours ».</returns>
    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        // Sous le même verrou que les corrections : « en cours » veut alors toujours dire « interrompue ».
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Une correction demandée pendant la reprise sait ainsi qu'elle attend.
            _current = new CorrectionProgress(CallerIdentity.Automatic.UserSid, Guid.NewGuid().ToString("N"), "Reprise après une interruption", null);
            var recovered = 0;
            var postponed = false;
            foreach (var record in await journal.ListInProgressAsync(cancellationToken).ConfigureAwait(false))
            {
                var state = ExecutionState.Interrompue;
                var message = "Correction interrompue avant sa fin ; aucune sauvegarde à restaurer.";
                if (record.Backup is not null && catalog.Contains(record.ActionId))
                {
                    ActionOutcome outcome;
                    try
                    {
                        outcome = await TryUndoAsync(catalog.Get(record.ActionId), new ActionContext(record.Parameters, record.ValidatedBy, Recovery: true), record.Backup).ConfigureAwait(false);
                    }
                    catch (RecoveryPostponedException)
                    {
                        postponed = true;
                        continue;
                    }

                    state = outcome.Success ? ExecutionState.AnnuleeAuRedemarrage : ExecutionState.Interrompue;
                    message = $"Correction interrompue. Retour à l'état précédent : {outcome.Message}";
                }

                var now = timeProvider.GetUtcNow();
                await journal.CompleteAsync(record.Id, state, message, VerificationResult.NonApplicable, now, CancellationToken.None).ConfigureAwait(false);
                await audit.AppendAsync(new AuditEntry(now, "Reprise", record.ActionId, record.Id, record.AlertId, record.Origin.ToString(), record.ValidatedBy.UserName, record.ValidatedAt, state.ToString(), message), CancellationToken.None).ConfigureAwait(false);
                recovered++;
            }

            RecoveryPending = postponed;
            return recovered;
        }
        finally
        {
            _current = null;
            _gate.Release();
        }
    }

    /// <summary>L'état final et la trace d'audit s'écrivent toujours, même appel annulé ou service en train de s'arrêter.</summary>
    private async Task<CorrectionResult> FinishAsync(ExecutionRecord record, ExecutionState state, string message, VerificationResult verification)
    {
        var now = timeProvider.GetUtcNow();
        await journal.CompleteAsync(record.Id, state, message, verification, now, CancellationToken.None).ConfigureAwait(false);
        await audit.AppendAsync(
            new AuditEntry(now, "Execution", record.ActionId, record.Id, record.AlertId, record.Origin.ToString(), record.ValidatedBy.UserName, record.ValidatedAt, state.ToString(), message),
            CancellationToken.None).ConfigureAwait(false);
        return new CorrectionResult(record.Id, state, message, verification);
    }

    private async Task<ActionOutcome> TryUndoAsync(ISystemAction action, ActionContext context, string backup)
    {
        try
        {
            return await action.UndoAsync(context, backup, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested && !(context.Recovery && ex is RecoveryPostponedException))
        {
            return ActionOutcome.Failed(ex.Message);
        }
    }

    public void Dispose() => _gate.Dispose();

    private void PurgeExpired()
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (token, pending) in _pending)
        {
            if (pending.ExpiresAt < now)
            {
                _pending.TryRemove(token, out _);
            }
        }
    }

    private sealed record PendingCorrection(
        ISystemAction Action,
        Guid? AlertId,
        IReadOnlyDictionary<string, string> Parameters,
        CallerIdentity Caller,
        DateTimeOffset ExpiresAt);
}
