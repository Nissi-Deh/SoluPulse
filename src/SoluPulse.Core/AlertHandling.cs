namespace SoluPulse.Core;

public enum AlertTreatment
{
    /// <summary>L'utilisateur ne veut plus en entendre parler.</summary>
    Ignoree = 1,

    /// <summary>Corrigée, mais la règle compte encore les incidents des derniers jours.</summary>
    EnObservation = 2,
}

/// <summary>
/// Ce que l'utilisateur a décidé pour une alerte. Rangé par règle et par sujet, et non par alerte : une
/// alerte ignorée qui se ferme puis se rouvre reste ignorée.
/// </summary>
/// <param name="Until">Fin de la décision ; <c>null</c> si elle dure jusqu'à ce que l'utilisateur change d'avis.</param>
/// <param name="Baseline">En observation : la plus petite valeur vue de chaque compteur. Au-delà, le problème est revenu.</param>
public sealed record AlertHandling(
    string RuleId,
    string Subject,
    AlertTreatment Treatment,
    DateTimeOffset Since,
    DateTimeOffset? Until,
    IReadOnlyDictionary<string, double> Baseline)
{
    /// <summary>Une alerte critique ignorée revient au bout d'une semaine : une panne grave ne s'oublie pas.</summary>
    public static readonly TimeSpan CriticalPause = TimeSpan.FromDays(7);

    public static AlertHandling Ignore(Alert alert, DateTimeOffset now) => new(
        alert.RuleId, alert.Subject, AlertTreatment.Ignoree, now,
        alert.Severity == Severity.Critique ? now + CriticalPause : null,
        new Dictionary<string, double>());

    /// <summary>
    /// Compare les compteurs à leur niveau le plus bas depuis la correction. Ils baissent quand les vieux
    /// incidents sortent de la période ; la moindre hausse est un incident nouveau.
    /// </summary>
    public (AlertHandling Updated, bool Returned) Observe(IReadOnlyDictionary<string, double> counters)
    {
        ArgumentNullException.ThrowIfNull(counters);
        if (Baseline.Any(b => counters.TryGetValue(b.Key, out var value) && value > b.Value))
        {
            return (this, true);
        }

        var lowest = Baseline.ToDictionary(b => b.Key, b => counters.TryGetValue(b.Key, out var value) ? value : b.Value, StringComparer.Ordinal);
        return (lowest.Any(l => l.Value < Baseline[l.Key]) ? this with { Baseline = lowest } : this, false);
    }
}
