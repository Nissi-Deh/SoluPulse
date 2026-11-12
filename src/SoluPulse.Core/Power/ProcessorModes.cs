namespace SoluPulse.Core.Power;

/// <summary>
/// Réglages du processeur que SoluPulse modifie dans le mode d'alimentation actif de Windows :
/// le turbo (« mode d'amélioration des performances ») et la préférence entre économie et vitesse
/// (0 = vitesse maximale, 100 = économie maximale), sur secteur et sur batterie.
/// </summary>
public sealed record ProcessorSettings(uint BoostAc, uint BoostDc, uint PreferenceAc, uint PreferenceDc);

/// <summary>Un mode proposé à l'utilisateur.</summary>
public sealed record ProcessorMode(string Id, string Label, string Description, ProcessorSettings? Settings);

/// <summary>
/// Les modes du processeur. Chacun se change à tout moment et se défait en revenant aux réglages
/// d'origine, enregistrés au premier changement.
/// </summary>
public static class ProcessorModes
{
    // Valeurs du turbo dans Windows.
    public const uint TurboOff = 0;
    public const uint TurboAggressive = 2;
    public const uint TurboEfficient = 3;

    public const string Cool = "frais";
    public const string Balanced = "equilibre";
    public const string Gaming = "jeu";
    public const string Original = "origine";
    public const string Custom = "personnalise";

    public static IReadOnlyList<ProcessorMode> All { get; } =
    [
        new(Cool, "Frais et silencieux",
            "Turbo coupé : le processeur reste à sa vitesse de base. Le PC chauffe le moins possible et le ventilateur se fait discret ; les calculs lourds et certains jeux sont plus lents.",
            new(TurboOff, TurboOff, 60, 70)),
        new(Balanced, "Équilibré",
            "Turbo efficace : il ne s'active que pour les tâches lourdes et longues. En navigation et en bureautique, le processeur ne s'emballe plus pour rien et chauffe moins ; en jeu, il garde sa vitesse.",
            new(TurboEfficient, TurboEfficient, 50, 50)),
        new(Gaming, "Jeu",
            "Turbo complet dès le moindre effort, pour le maximum d'images par seconde. Le PC chauffe davantage : à choisir avant de jouer, sur secteur de préférence.",
            new(TurboAggressive, TurboAggressive, 20, 33)),
        new(Original, "Réglages d'origine de Windows",
            "Les réglages du processeur tels qu'ils étaient avant que SoluPulse les change.",
            null),
    ];

    public static ProcessorMode? Find(string id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>Le mode qui correspond aux réglages lus ; « origine » si SoluPulse n'a encore rien changé.</summary>
    public static string Identify(ProcessorSettings current, ProcessorSettings? original)
    {
        if (All.FirstOrDefault(m => m.Settings == current) is { } mode)
        {
            return mode.Id;
        }

        return original is null || original == current ? Original : Custom;
    }

    /// <summary>Les réglages à écrire pour passer au mode demandé, ou null si le mode est inconnu.</summary>
    public static ProcessorSettings? Target(string id, ProcessorSettings current, ProcessorSettings? original) => id switch
    {
        Original => original ?? current,
        _ => Find(id)?.Settings,
    };
}
