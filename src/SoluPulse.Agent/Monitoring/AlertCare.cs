using SoluPulse.Core;
using SoluPulse.Core.Rules;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Monitoring;

/// <summary>
/// Les alertes ignorées et celles « en observation » : elles restent visibles, mais ne comptent plus dans le
/// score et ne sont plus notifiées. Une alerte en observation revient dès qu'un nouvel incident se produit.
/// </summary>
public sealed class AlertCare(AlertStore alerts, AlertHandlingStore store, AgentState state, TimeProvider time)
{
    public async Task<IReadOnlyDictionary<(string RuleId, string Subject), AlertHandling>> CurrentAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return (await store.ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(h => h.Until is not { } until || until > now)
            .ToDictionary(h => (h.RuleId, h.Subject));
    }

    public async Task<AlertHandling?> FindAsync(Alert alert, CancellationToken cancellationToken) =>
        (await CurrentAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault((alert.RuleId, alert.Subject));

    /// <summary>Les alertes ouvertes qui comptent : ni ignorées, ni en observation.</summary>
    public async Task<IReadOnlyList<Alert>> CountedAsync(CancellationToken cancellationToken)
    {
        var handled = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        return (await alerts.ListActiveAsync(cancellationToken).ConfigureAwait(false))
            .Where(a => !handled.ContainsKey((a.RuleId, a.Subject)))
            .ToList();
    }

    public Task IgnoreAsync(Alert alert, CancellationToken cancellationToken) =>
        store.SaveAsync(AlertHandling.Ignore(alert, time.GetUtcNow()), cancellationToken);

    public Task RestoreAsync(Alert alert, CancellationToken cancellationToken) =>
        store.DeleteAsync(alert.RuleId, alert.Subject, cancellationToken);

    /// <summary>
    /// Met l'alerte en observation après une correction. Impossible si la règle regarde l'état présent : le
    /// problème est alors encore là, et l'alerte doit le dire.
    /// </summary>
    public async Task<bool> ObserveAsync(Alert alert, CancellationToken cancellationToken)
    {
        if (state.Engine.FindRule(alert.RuleId) is not { CounterWindow: { } window } rule)
        {
            return false;
        }

        var counters = RuleEngine.Counters(rule, alert.Subject, state.Latest());
        if (counters.Count == 0)
        {
            return false;
        }

        // Une décision déjà prise reste : vérifier une alerte ignorée ne la remet pas en avant dans un mois.
        if (await FindAsync(alert, cancellationToken).ConfigureAwait(false) is null)
        {
            var now = time.GetUtcNow();
            await store.SaveAsync(new AlertHandling(alert.RuleId, alert.Subject, AlertTreatment.EnObservation, now, now + window, counters), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Après chaque évaluation : termine les décisions échues et les observations dont le problème est revenu.
    /// Renvoie les alertes encore ouvertes à signaler de nouveau.
    /// </summary>
    public async Task<IReadOnlyList<Alert>> ReviewAsync(CancellationToken cancellationToken)
    {
        var handled = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        if (handled.Count == 0)
        {
            return [];
        }

        var now = time.GetUtcNow();
        var latest = state.Latest();
        var active = (await alerts.ListActiveAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(a => (a.RuleId, a.Subject));
        var back = new List<Alert>();
        foreach (var handling in handled)
        {
            var alert = active.GetValueOrDefault((handling.RuleId, handling.Subject));
            var ended = handling.Until <= now;
            if (handling.Treatment == AlertTreatment.EnObservation && !ended)
            {
                if (alert is null || state.Engine.FindRule(handling.RuleId) is not { } rule)
                {
                    ended = true;
                }
                else
                {
                    (var updated, ended) = handling.Observe(RuleEngine.Counters(rule, handling.Subject, latest));
                    if (!ended && !ReferenceEquals(updated, handling))
                    {
                        await store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (ended)
            {
                await store.DeleteAsync(handling.RuleId, handling.Subject, cancellationToken).ConfigureAwait(false);
                if (alert is not null)
                {
                    back.Add(alert);
                }
            }
        }

        return back;
    }
}
