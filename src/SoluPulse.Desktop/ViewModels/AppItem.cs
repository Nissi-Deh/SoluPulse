using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>Ce que la page sait d'une application installée.</summary>
/// <param name="Origin">Où se trouve la clé de désinstallation ; avec son nom, elle permet d'y relire la commande.</param>
/// <param name="CanUninstall">Elle indique un désinstalleur que l'application sait ouvrir.</param>
/// <param name="ByWinget">Elle a été installée par winget, qui la retire lui-même.</param>
public sealed record AppFacts(string Name, string Publisher, double? SizeMb, DateTimeOffset? LastUsed, bool Unused, string Origin, string Key, bool CanUninstall, bool ByWinget);

public enum UninstallStage
{
    None,

    /// <summary>La demande de confirmation est affichée sous la ligne.</summary>
    Confirm,
    Starting,
    Open,
    Elsewhere,
    Winget,
    Checking,
    Removed,

    /// <summary>L'application est toujours là ; <see cref="AppItem.Reason"/> dit pourquoi.</summary>
    Kept,

    /// <summary>Pas de désinstalleur connu : l'utilisateur est passé par les paramètres de Windows.</summary>
    InWindows,
}

/// <summary>Une ligne de la liste, avec l'avancement de sa désinstallation : tout s'affiche sur la ligne concernée.</summary>
public sealed partial class AppItem(AppFacts facts) : ObservableObject
{
    public AppFacts Facts { get; } = facts;

    public string Id { get; } = $"{facts.Origin}|{facts.Key}|{facts.Name}";

    public string Name => Facts.Name;

    public string Publisher => Facts.Publisher.Length > 0 ? Facts.Publisher : "Éditeur inconnu";

    public string Size => Facts.SizeMb is { } mb ? FormatSize(mb) : "Taille inconnue";

    public bool HasSize => Facts.SizeMb is not null;

    public string Usage => DescribeUsage(Facts.LastUsed, Facts.Unused, DateTimeOffset.UtcNow);

    /// <summary>Lu par un lecteur d'écran avec le bouton de la ligne.</summary>
    public string Description => $"{Publisher} · {Size} · {Usage}";

    public string UninstallName => $"Désinstaller {Name}";

    public string InWindowsName => $"Désinstaller {Name} dans les paramètres de Windows";

    public bool CanUninstall => Facts.CanUninstall;

    /// <summary>Première lettre ou premier chiffre du nom, quand aucune icône n'est lisible.</summary>
    public string Initial { get; } = FirstLetter(facts.Name);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInitial))]
    private IconPixels? _icon;

    /// <summary>L'icône a été cherchée. Avant, la pastille reste vide : l'initiale ne clignote pas pendant la lecture.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInitial))]
    private bool _iconRead;

    public bool ShowInitial => IconRead && Icon is null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Panel), nameof(IsActive), nameof(ShowUninstall), nameof(ShowInWindows), nameof(IsConfirming), nameof(Message), nameof(MessageBrush), nameof(IsWaiting), nameof(IsWithTheUser), nameof(IsMeasured), nameof(Expected), nameof(HasCommands), nameof(CanStopWaiting), nameof(CanRetry), nameof(CanOpenWindows), nameof(CanClose))]
    private UninstallStage _stage;

    /// <summary>Début de l'étape (<see cref="Environment.TickCount64"/>) : l'estimation continue quand la ligne sort de l'écran.</summary>
    [ObservableProperty]
    private long _since;

    /// <summary>La ligne s'efface avant d'être retirée.</summary>
    [ObservableProperty]
    private bool _leaving;

    public string Reason { get; private set; } = "";

    /// <summary>L'utilisateur a lui-même renoncé : simple information, pas une erreur.</summary>
    public bool Declined { get; private set; }

    /// <summary>Durée laissée à la vérification, en secondes ; fournie par la page.</summary>
    public double CheckSeconds { get; set; } = 10;

    /// <summary>Le volet sous la ligne n'est construit que s'il sert.</summary>
    public AppItem? Panel => IsActive ? this : null;

    public bool IsActive => Stage != UninstallStage.None;

    public bool ShowUninstall => !IsActive && CanUninstall;

    public bool ShowInWindows => !IsActive && !CanUninstall;

    public bool IsConfirming => Stage == UninstallStage.Confirm;

    public string Question => $"Désinstaller « {Name} » ?";

    public string Consequence => Facts.ByWinget
        ? "winget, qui a installé cette application, va la retirer sans autre question. SoluPulse vérifie ensuite qu'elle est bien partie."
        : "Son désinstalleur va s'ouvrir et posera ses propres questions. Windows peut aussi demander l'accord d'un administrateur. SoluPulse vérifie ensuite que l'application est bien partie.";

    public string? Message => Stage switch
    {
        UninstallStage.Starting => "Ouverture du désinstalleur. Si Windows demande l'accord d'un administrateur, répondez dans sa fenêtre.",
        UninstallStage.Open => "Le désinstalleur est ouvert, suivez ses étapes. Cette ligne se mettra à jour toute seule.",
        UninstallStage.Elsewhere => "La désinstallation continue dans une autre fenêtre, suivez ses étapes. Cette ligne se mettra à jour toute seule.",
        UninstallStage.Winget => "winget retire l'application…",
        UninstallStage.Checking => "Vérification que l'application est bien partie…",
        UninstallStage.Removed => "Désinstallée.",
        UninstallStage.Kept => Reason,
        UninstallStage.InWindows => "Ce logiciel n'indique pas comment le désinstaller. Cherchez-le dans la fenêtre de Windows qui vient de s'ouvrir : cette ligne se mettra à jour toute seule.",
        _ => null,
    };

    public IBrush MessageBrush => Stage switch
    {
        UninstallStage.Removed => Palette.OkBrush,
        UninstallStage.Kept when !Declined => Palette.AttentionBrush,
        _ => Palette.InformationBrush,
    };

    public bool IsWaiting => IsWithTheUser || IsMeasured;

    /// <summary>L'utilisateur répond au désinstalleur : personne ne sait combien de temps, aucun pourcentage n'est inventé.</summary>
    public bool IsWithTheUser => Stage is UninstallStage.Starting or UninstallStage.Open or UninstallStage.Elsewhere;

    public bool IsMeasured => Stage is UninstallStage.Winget or UninstallStage.Checking;

    public double Expected => Stage == UninstallStage.Checking ? CheckSeconds : 30;

    public bool HasCommands => IsConfirming || CanStopWaiting || CanRetry || CanClose;

    public bool CanStopWaiting => Stage is UninstallStage.Open or UninstallStage.Elsewhere;

    public bool CanRetry => Stage == UninstallStage.Kept;

    public bool CanOpenWindows => Stage is UninstallStage.Kept or UninstallStage.InWindows;

    public bool CanClose => Stage is UninstallStage.Kept or UninstallStage.InWindows;

    public void Enter(UninstallStage stage)
    {
        Since = Environment.TickCount64;
        Stage = stage;
    }

    public void Keep(string reason, bool declined)
    {
        Reason = reason;
        Declined = declined;
        Enter(UninstallStage.Kept);
    }

    internal static string FormatSize(double megabytes) => megabytes >= 1024
        ? string.Create(Format.French, $"{megabytes / 1024:0.#} Go")
        : string.Create(Format.French, $"{Math.Max(1, megabytes):0} Mo");

    /// <summary>Une application récente sans trace de lancement n'est pas dite « jamais lancée » : Windows ne garde pas toutes les traces.</summary>
    internal static string DescribeUsage(DateTimeOffset? lastUsed, bool unused, DateTimeOffset now)
    {
        if (lastUsed is not { } last)
        {
            return unused ? "Jamais lancée" : "Aucun lancement connu";
        }

        var days = (int)(now - last).TotalDays;
        return days switch
        {
            <= 0 => "Utilisée aujourd'hui",
            1 => "Utilisée hier",
            < 60 => $"Utilisée il y a {days} jours",
            < 730 => $"Utilisée il y a {days / 30} mois",
            _ => $"Utilisée il y a {days / 365} ans",
        };
    }

    private static string FirstLetter(string name)
    {
        var elements = StringInfo.GetTextElementEnumerator(name);
        while (elements.MoveNext())
        {
            if (elements.GetTextElement() is var element && char.IsLetterOrDigit(element, 0))
            {
                return element.ToUpper(CultureInfo.InvariantCulture);
            }
        }

        return "?";
    }
}
