namespace SoluPulse.Core.Rules;

/// <summary>
/// Raccourcis qu'une règle peut proposer. Une règle ne donne qu'un de ces mots, jamais un programme ni une
/// adresse : c'est l'application qui sait quoi ouvrir.
/// </summary>
public static class RuleShortcuts
{
    /// <summary>Le problème se règle dans SoluPulse même.</summary>
    public static readonly IReadOnlySet<string> InSoluPulse = new HashSet<string>(StringComparer.Ordinal)
    {
        "applications", "espace", "internet", "programmes", "redemarrer",
    };

    /// <summary>Ouvre directement le bon réglage de Windows.</summary>
    public static readonly IReadOnlySet<string> InWindows = new HashSet<string>(StringComparer.Ordinal)
    {
        "chiffrement", "controle-de-compte", "proxy", "sauvegarde", "securite-windows", "test-memoire", "wifi", "windows-update",
    };

    public static bool Exists(string name) => InSoluPulse.Contains(name) || InWindows.Contains(name);
}

/// <summary>Qui peut régler le problème.</summary>
public enum RuleHandler
{
    SoluPulse,
    Vous,
    Technicien,
}
