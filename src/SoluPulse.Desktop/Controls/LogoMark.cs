using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SoluPulse.Desktop.Controls;

/// <summary>Le logo « Le S en marche », qui se dessine au fil de <see cref="Time"/>. À la fin, il est identique à l'icône.</summary>
public sealed class LogoMark : Control
{
    /// <summary>Durée du dessin, en millisecondes.</summary>
    public const double Length = 1500;

    public static readonly StyledProperty<double> TimeProperty = AvaloniaProperty.Register<LogoMark, double>(nameof(Time), Length);

    private static readonly IBrush Disc = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#1A0F6B"), 0.15), new GradientStop(Color.Parse("#0E0942"), 1) },
    };

    private static readonly IBrush Sky = new SolidColorBrush(Color.Parse("#26ABE2"));
    private static readonly IBrush Sun = new SolidColorBrush(Color.Parse("#FFB400"));

    static LogoMark() => AffectsRender<LogoMark>(TimeProperty);

    public double Time
    {
        get => GetValue(TimeProperty);
        set => SetValue(TimeProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var scale = Math.Min(Bounds.Width, Bounds.Height) / 64;
        var disc = Out(Part(0, 380));
        if (scale <= 0 || disc <= 0)
        {
            return;
        }

        // Un battement, une fois le logo complet.
        var beat = 1 + (0.05 * Math.Sin(Math.PI * Part(1220, 1500)));
        var center = new Point(32, 34);
        using var place = context.PushTransform(
            Matrix.CreateTranslation(-32, -32) * Matrix.CreateScale(scale * beat, scale * beat) * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2));

        using (context.PushTransform(Matrix.CreateTranslation(-center.X, -center.Y) * Matrix.CreateScale(disc, disc) * Matrix.CreateTranslation(center.X, center.Y)))
        {
            context.DrawGeometry(Disc, null, new CombinedGeometry(
                GeometryCombineMode.Exclude,
                new EllipseGeometry { Center = center, RadiusX = 26, RadiusY = 26 },
                new EllipseGeometry { Center = new Point(32, 8.2), RadiusX = 9.4, RadiusY = 9.4 }));
        }

        Draw(context, Ring(InOut(Part(200, 850))), Sky, 5);
        Draw(context, Letter(InOut(Part(450, 1050))), Brushes.White, 6.2);

        // La tête tombe et rebondit à sa place.
        var fall = Part(880, 1220);
        if (fall > 0)
        {
            using var fade = context.PushOpacity(Math.Min(1, fall * 4));
            context.DrawEllipse(Sun, null, new Point(32, 8.2 - (16 * (1 - Bounce(fall)))), 6, 6);
        }
    }

    /// <summary>L'anneau ouvert en haut, du bord gauche au bord droit en passant par le bas.</summary>
    internal static List<Point> Ring(double share) => Arc([], new Point(32, 34), 25.3, 25.3, 236.9, -293.8 * share, share);

    /// <summary>Le S : deux boucles de trois quarts de tour, l'une après l'autre.</summary>
    internal static List<Point> Letter(double share)
    {
        var points = Arc([], new Point(32, 28), 7.4, 7.2, 0, -270 * Math.Min(1, share * 2), share);
        return share <= 0.5 ? points : Arc(points, new Point(32, 42.4), 7.4, 7.2, -90, 270 * ((share * 2) - 1), share);
    }

    private static List<Point> Arc(List<Point> points, Point center, double radiusX, double radiusY, double start, double sweep, double share)
    {
        if (share <= 0)
        {
            return points;
        }

        var steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / 4));
        for (var i = 0; i <= steps; i++)
        {
            var angle = (start + (sweep * i / steps)) * Math.PI / 180;
            points.Add(new Point(center.X + (radiusX * Math.Cos(angle)), center.Y + (radiusY * Math.Sin(angle))));
        }

        return points;
    }

    private static void Draw(DrawingContext context, List<Point> points, IBrush brush, double thickness)
    {
        if (points.Count > 1)
        {
            context.DrawGeometry(null, new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), new PolylineGeometry(points, isFilled: false));
        }
    }

    private double Part(double from, double to) => Math.Clamp((Time - from) / (to - from), 0, 1);

    private static double Out(double t) => 1 - Math.Pow(1 - t, 3);

    private static double InOut(double t) => t < 0.5 ? 4 * t * t * t : 1 - (Math.Pow((-2 * t) + 2, 3) / 2);

    private static double Bounce(double t) => t < 0.55 ? Math.Pow(t / 0.55, 2)
        : t < 0.85 ? 1 - (0.14 * Math.Sin(Math.PI * (t - 0.55) / 0.3))
        : 1 - (0.03 * Math.Sin(Math.PI * (t - 0.85) / 0.15));
}
