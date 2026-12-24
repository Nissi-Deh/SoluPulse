namespace SoluPulse.Core.Rules;

public enum ComparisonOperator
{
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    Equal,
    NotEqual,
}

public enum ConditionMode
{
    /// <summary>Toutes les conditions doivent être vraies.</summary>
    Tous,

    /// <summary>Au moins une condition doit être vraie.</summary>
    AuMoinsUn,
}

/// <summary>
/// Une condition structurée : métrique, opérateur, seuil, hystérésis. Un fichier de règles ne peut
/// donc jamais contenir de code exécutable (cahier des charges §6.6).
/// </summary>
public sealed record RuleCondition(string Metric, ComparisonOperator Operator, double Threshold, double Hysteresis)
{
    public bool IsBreached(double value, double? thresholdOverride = null) =>
        Compare(value, thresholdOverride ?? Threshold);

    /// <summary>
    /// La condition n'est levée qu'une fois la valeur revenue au-delà du seuil décalé de l'hystérésis,
    /// pour éviter les alertes qui clignotent (EF-DIA-06).
    /// </summary>
    public bool IsReleased(double value, double? thresholdOverride = null)
    {
        var threshold = thresholdOverride ?? Threshold;
        var releaseThreshold = Operator switch
        {
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual => threshold + Hysteresis,
            ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual => threshold - Hysteresis,
            _ => threshold,
        };
        return !Compare(value, releaseThreshold);
    }

    private bool Compare(double value, double threshold) => Operator switch
    {
        ComparisonOperator.LessThan => value < threshold,
        ComparisonOperator.LessThanOrEqual => value <= threshold,
        ComparisonOperator.GreaterThan => value > threshold,
        ComparisonOperator.GreaterThanOrEqual => value >= threshold,
        ComparisonOperator.Equal => value.Equals(threshold),
        ComparisonOperator.NotEqual => !value.Equals(threshold),
        _ => throw new InvalidOperationException($"Opérateur inconnu : {Operator}"),
    };

    public static string Symbol(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        ComparisonOperator.Equal => "==",
        ComparisonOperator.NotEqual => "!=",
        _ => "?",
    };
}

/// <summary>Une règle de diagnostic chargée depuis un fichier YAML (EF-DIA-01, EF-DIA-02).</summary>
public sealed partial record Rule(
    string Id,
    int Version,
    HealthDomain Domain,
    string Title,
    Severity Severity,
    ConditionMode Mode,
    IReadOnlyList<RuleCondition> Conditions,
    TimeSpan MinDuration,
    string ProbableCause,
    string SimpleExplanation,
    string? TechnicalExplanation,
    IReadOnlyList<string> Corrections,
    string SourceFile)
{
    public RuleCondition PrimaryCondition => Conditions[0];

    /// <summary>Raccourcis proposés sur la fiche (<see cref="RuleShortcuts"/>).</summary>
    public IReadOnlyList<string> Shortcuts { get; init; } = [];

    /// <summary>Qui peut régler le problème ; <c>null</c> pour le déduire des corrections proposées.</summary>
    public RuleHandler? Handler { get; init; }

    /// <summary>
    /// Période des compteurs de la règle (« ecrans_bleus_7j » : 7 jours), ou <c>null</c> si elle regarde l'état
    /// présent. Une correction ne peut pas fermer l'alerte avant que les anciens incidents sortent de la période.
    /// </summary>
    public TimeSpan? CounterWindow
    {
        get
        {
            var windows = Conditions.Select(c => WindowOf(c.Metric)).ToList();
            return windows.All(w => w is null) || (Mode == ConditionMode.AuMoinsUn && windows.Any(w => w is null)) ? null : windows.Max();
        }
    }

    internal static TimeSpan? WindowOf(string metric)
    {
        var match = Window().Match(metric);
        if (!match.Success)
        {
            return null;
        }

        var amount = int.Parse(match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
        return match.Groups[2].ValueSpan is "h" ? TimeSpan.FromHours(amount) : TimeSpan.FromDays(amount);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"_([0-9]{1,3})(h|j)\z")]
    private static partial System.Text.RegularExpressions.Regex Window();
}
