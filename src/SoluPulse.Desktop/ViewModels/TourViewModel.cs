using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>Une étape de la visite : la partie de l'écran à éclairer, et une phrase simple.</summary>
/// <param name="Target">Nom de l'élément dans la fenêtre, « menu:3 » pour une entrée du menu, vide pour l'accueil de la visite.</param>
public sealed record TourStep(string Target, string Title, string Text);

/// <summary>
/// Visite guidée, proposée à la première ouverture et disponible ensuite dans les paramètres. Elle montre la
/// page d'accueil et le menu ; elle ne change aucun réglage.
/// </summary>
/// <param name="showHome">Affiche la page d'accueil, que la visite explique.</param>
/// <param name="diagnose">Lance le diagnostic complet proposé à la fin.</param>
/// <param name="markerPath">Fichier qui retient que la visite a été faite ou passée.</param>
public sealed partial class TourViewModel(Action showHome, Func<Task> diagnose, string markerPath) : ObservableObject
{
    private bool _postponed;

    public static string DefaultMarker { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoluPulse", "visite.txt");

    public IReadOnlyList<TourStep> Steps { get; } =
    [
        new("", "Bienvenue dans SoluPulse", "SoluPulse surveille votre PC, vous explique les problèmes avec des mots simples et vous aide à les régler. Cette visite dure une minute."),
        new("Score", "La santé de votre PC", "Cette note sur 100 résume l'état du PC. La phrase à côté dit ce qui la fait baisser. À 80 ou plus, rien n'est urgent."),
        new("menu:1", "Problèmes à régler", "Chaque problème est expliqué, avec un bouton pour le corriger ou pour ouvrir le bon réglage. Rien n'est modifié sans votre accord."),
        new("Shortcuts", "Les tâches courantes", "Tester votre connexion, libérer de l'espace, vérifier un disque : chaque bouton ouvre la bonne page."),
        new("NavigationList", "Le menu", "Toutes les pages sont ici, rangées par famille : tester et entretenir, suivre, régler."),
        new("menu:9", "Revenir en arrière", "Une installation a mal tourné ? Cette page remet Windows comme avant. Vos corrections s'annulent aussi, depuis « Corrections effectuées »."),
        new("Diagnostic", "Votre premier diagnostic", "Ce bouton vérifie tout le PC en moins de 2 minutes. Vous pouvez le lancer maintenant."),
    ];

    [ObservableProperty]
    private bool _running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Step), nameof(IsWelcome), nameof(IsLast), nameof(IsMiddle), nameof(CanGoBack), nameof(Progress))]
    private int _index;

    public TourStep Step => Steps[Index];

    public bool IsWelcome => Index == 0;

    public bool IsLast => Index == Steps.Count - 1;

    public bool IsMiddle => !IsWelcome && !IsLast;

    public bool CanGoBack => !IsWelcome;

    public string Progress => IsWelcome ? "" : $"Étape {Index} sur {Steps.Count - 1}";

    /// <summary>À l'ouverture de la fenêtre : seulement si la visite n'a jamais été faite ni passée.</summary>
    public void StartIfFirstTime()
    {
        if (!_postponed && !Running && !File.Exists(markerPath))
        {
            Start();
        }
    }

    [RelayCommand]
    public void Start()
    {
        showHome();
        Index = 0;
        Running = true;
    }

    /// <summary>L'utilisateur vient voir une alerte : la visite attendra la prochaine ouverture.</summary>
    public void Postpone()
    {
        _postponed = true;
        Running = false;
    }

    [RelayCommand]
    private void Next()
    {
        if (!IsLast)
        {
            Index++;
        }
    }

    [RelayCommand]
    private void Previous()
    {
        if (!IsWelcome)
        {
            Index--;
        }
    }

    /// <summary>« Passer » ou « Terminer » : la visite ne revient plus toute seule.</summary>
    [RelayCommand]
    private void Finish()
    {
        Running = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(markerPath, "2.0");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // La visite sera proposée une fois de plus.
        }
    }

    [RelayCommand]
    private Task DiagnoseAsync()
    {
        Finish();
        return diagnose();
    }
}
