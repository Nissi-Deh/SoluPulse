using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace SoluPulse.Desktop.Services;

/// <summary>
/// Couleurs d'état. Chacune garde un contraste d'au moins 4,5:1 avec du texte blanc (ENF-ERG-03),
/// et l'état est toujours aussi donné en texte, jamais par la couleur seule.
/// </summary>
public static class Palette
{
    public static readonly Color Ok = Color.Parse("#1E7A3C");
    public static readonly Color Information = Color.Parse("#1D5FA8");
    public static readonly Color Attention = Color.Parse("#8C4A00");
    public static readonly Color Critique = Color.Parse("#B3261E");
    public static readonly Color Unknown = Color.Parse("#5F6368");

    /// <summary>Pour les messages des pages, liés depuis le XAML.</summary>
    public static IBrush OkBrush { get; } = new SolidColorBrush(Ok).ToImmutable();

    public static IBrush CritiqueBrush { get; } = new SolidColorBrush(Critique).ToImmutable();

    public static IBrush InformationBrush { get; } = new SolidColorBrush(Information).ToImmutable();

    public static Color ForSeverity(string? severity) => severity switch
    {
        "critique" => Critique,
        "attention" => Attention,
        "information" => Information,
        "" or null => Ok,
        _ => Unknown,
    };

    public static Color ForScore(int score) => score switch
    {
        >= 80 => Ok,
        >= 50 => Attention,
        _ => Critique,
    };

    public static string SeverityLabel(string? severity) => severity switch
    {
        "critique" => "Critique",
        "attention" => "Attention",
        "information" => "Information",
        _ => "Tout va bien",
    };

    /// <summary>Mot d'un état, ou <c>null</c> s'il n'en a pas (valeur non évaluée).</summary>
    public static string? StateLabel(Color state) =>
        state == Ok ? "Tout va bien"
        : state == Information ? "Information"
        : state == Attention ? "Attention"
        : state == Critique ? "Critique"
        : null;

    public static bool IsProblem(Color state) => state == Attention || state == Critique;

    public static Color ColorOf(IBrush? brush) => brush is ISolidColorBrush { Color.A: > 0 } solid ? solid.Color : Unknown;

    /// <summary>
    /// Couleur d'un état pour un texte, une icône ou une jauge posés sur une carte. Les couleurs ci-dessus sont
    /// trop sombres sur le thème sombre : chacune y a sa variante claire (au moins 4,5:1 dans les deux thèmes).
    /// </summary>
    public static Color Display(Color state, bool dark) =>
        !dark ? state
        : state == Ok ? Color.Parse("#5BD69A")
        : state == Information ? Color.Parse("#84BDF7")
        : state == Attention ? Color.Parse("#F3B557")
        : state == Critique ? Color.Parse("#FF9A8F")
        : state == Unknown ? Color.Parse("#A7B6BC")
        : state;

    public static IBrush Display(IBrush? state, StyledElement target) =>
        new SolidColorBrush(Display(ColorOf(state), IsDark(target)));

    /// <summary>Fond teinté discret, assorti à <see cref="Display(Color, bool)"/> ; opaque, pour un contraste connu partout.</summary>
    public static Color Soft(Color state, bool dark) =>
        dark ? Mix(Display(state, dark: true), Color.Parse("#16252B"), 0.16) : Mix(state, Colors.White, 0.1);

    public static IBrush Soft(Color state, StyledElement target) => new SolidColorBrush(Soft(state, IsDark(target)));

    private static Color Mix(Color color, Color ground, double share)
    {
        byte Blend(byte a, byte b) => (byte)Math.Round((a * share) + (b * (1 - share)));
        return Color.FromRgb(Blend(color.R, ground.R), Blend(color.G, ground.G), Blend(color.B, ground.B));
    }

    /// <summary>Dégradé du bandeau de santé ; le blanc y garde au moins 4,5:1 partout.</summary>
    public static IBrush Hero(Color state)
    {
        var (from, to) = state == Ok ? ("#0D7680", "#1B3C86")
            : state == Attention ? ("#A6500C", "#641F47")
            : state == Critique ? ("#BC2F22", "#4C1240")
            : ("#4C6470", "#22343F");
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
        };
    }

    private static bool IsDark(StyledElement target) => target.ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>Icône de la zone de notification, colorée selon l'état du PC (EF-IHM-04).</summary>
    public static WindowIcon TrayIcon(Color color)
    {
        const int size = 64;
        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            // Même tracé de pouls que la petite version du logo (Assets/solupulse.ico).
            context.DrawRectangle(new SolidColorBrush(color), null, new RoundedRect(new Rect(0, 0, size, size), 15));
            var pen = new Pen(Brushes.White, 7.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var geometry = new PolylineGeometry(
                [new(5.5, 35), new(21, 35), new(26.5, 18), new(34, 51), new(39.5, 27.5), new(43, 35), new(58.5, 35)],
                isFilled: false);
            context.DrawGeometry(null, pen, geometry);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream);
        stream.Position = 0;
        return new WindowIcon(stream);
    }

    public static WindowIcon AppIcon() => new(AssetLoader.Open(new Uri("avares://SoluPulse.Desktop/Assets/solupulse.ico")));
}
