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

    public static IBrush AttentionBrush { get; } = new SolidColorBrush(Attention).ToImmutable();

    public static IBrush CritiqueBrush { get; } = new SolidColorBrush(Critique).ToImmutable();

    public static IBrush InformationBrush { get; } = new SolidColorBrush(Information).ToImmutable();

    public static IBrush UnknownBrush { get; } = new SolidColorBrush(Unknown).ToImmutable();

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
        : state == Unknown ? Color.Parse("#B3B0D0")
        : state;

    public static IBrush Display(IBrush? state, StyledElement target) =>
        new SolidColorBrush(Display(ColorOf(state), IsDark(target)));

    /// <summary>Fond teinté discret, assorti à <see cref="Display(Color, bool)"/> ; opaque, pour un contraste connu partout.</summary>
    public static Color Soft(Color state, bool dark) =>
        dark ? Mix(Display(state, dark: true), Color.Parse("#16124A"), 0.16) : Mix(state, Colors.White, 0.1);

    public static IBrush Soft(Color state, StyledElement target) => new SolidColorBrush(Soft(state, IsDark(target)));

    private static Color Mix(Color color, Color ground, double share)
    {
        byte Blend(byte a, byte b) => (byte)Math.Round((a * share) + (b * (1 - share)));
        return Color.FromRgb(Blend(color.R, ground.R), Blend(color.G, ground.G), Blend(color.B, ground.B));
    }

    /// <summary>Dégradé du bandeau de santé ; le blanc y garde au moins 4,5:1 partout.</summary>
    public static IBrush Hero(Color state)
    {
        var (from, to) = state == Ok ? ("#17679F", "#1A0F6B")
            : state == Attention ? ("#A6500C", "#641F47")
            : state == Critique ? ("#BC2F22", "#4C1240")
            : ("#56547A", "#232046");
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
        };
    }

    private static bool IsDark(StyledElement target) => target.ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>
    /// Icône de la zone de notification (EF-IHM-04) : la petite version du logo, dans la couleur de l'état. Le
    /// signe change aussi (S, « ! » ou croix), pour se lire sans distinguer les couleurs.
    /// </summary>
    public static WindowIcon TrayIcon(Color color)
    {
        // Dessinée sur une grille de 16 : chaque unité tombe sur un pixel entier à la taille affichée par Windows.
        const int grid = 16;
        const int scale = 4;
        using var bitmap = new RenderTargetBitmap(new PixelSize(grid * scale, grid * scale), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            var fill = new SolidColorBrush(color);
            var opening = new EllipseGeometry(new Rect(5.1, -0.9, 5.8, 5.8));
            using (context.PushGeometryClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, grid, grid)), opening)))
            {
                context.DrawEllipse(fill, new Pen(Brushes.White, 1.1), new Point(8, 8.8), 6.6, 6.6);
            }

            context.DrawEllipse(fill, null, new Point(8, 1.9), 1.9, 1.9);
            if (color == Critique)
            {
                var pen = new Pen(Brushes.White, 2, lineCap: PenLineCap.Round);
                context.DrawLine(pen, new Point(5.6, 6.6), new Point(10.4, 11.4));
                context.DrawLine(pen, new Point(10.4, 6.6), new Point(5.6, 11.4));
            }
            else
            {
                foreach (var block in color == Attention ? ExclamationMark : LetterS)
                {
                    context.FillRectangle(Brushes.White, block);
                }
            }
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream);
        stream.Position = 0;
        return new WindowIcon(stream);
    }

    private static readonly Rect[] ExclamationMark = [new(7, 5, 2, 5), new(7, 11, 2, 2)];

    private static readonly Rect[] LetterS =
        [new(6, 5, 5, 2), new(5, 6, 2, 2), new(6, 7, 1, 3), new(7, 8, 1, 2), new(8, 8, 2, 2), new(9, 9, 2, 3), new(5, 11, 5, 2)];

    public static WindowIcon AppIcon() => new(AssetLoader.Open(new Uri("avares://SoluPulse.Desktop/Assets/solupulse.ico")));
}
