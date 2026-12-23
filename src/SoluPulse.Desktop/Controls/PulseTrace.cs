using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Le tracé de pouls du logo. Au repos, il dessine un rythme qui dépend du score (régulier, puis irrégulier) ;
/// en activité (<see cref="Running"/>), un point lumineux parcourt le tracé et remplace la barre d'attente.
/// Le mouvement s'arrête dès que le contrôle n'est plus visible, que la fenêtre est cachée ou réduite,
/// ou que Windows demande de réduire les animations : il ne consomme alors plus rien.
/// </summary>
public sealed class PulseTrace : Control
{
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<PulseTrace, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> HeadProperty =
        AvaloniaProperty.Register<PulseTrace, IBrush?>(nameof(Head));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<PulseTrace, double>(nameof(StrokeThickness), 2);

    public static readonly StyledProperty<double> PeriodProperty =
        AvaloniaProperty.Register<PulseTrace, double>(nameof(Period), 120);

    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<PulseTrace, double>(nameof(Level), 100);

    public static readonly StyledProperty<bool> FlatProperty =
        AvaloniaProperty.Register<PulseTrace, bool>(nameof(Flat));

    public static readonly StyledProperty<bool> RunningProperty =
        AvaloniaProperty.Register<PulseTrace, bool>(nameof(Running));

    private const double SweepSeconds = 1.5;

    // Battement du logo : position dans la période, puis hauteur (1 = toute l'amplitude).
    private static readonly (double X, double Y)[] Beat = [(0.30, 0), (0.40, -1), (0.54, 0.94), (0.64, -0.44), (0.70, 0)];
    private static readonly double[] Steady = [1];
    private static readonly double[] Uneven = [1, 0.55, 0.85];
    private static readonly double[] Erratic = [1, 0.35, 0.7, 0.2, 0.95];

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Visual> _ancestors = [];
    private StreamGeometry? _geometry;
    private Size _geometrySize;
    private double _head;
    private long _last;

    static PulseTrace()
    {
        AffectsRender<PulseTrace>(StrokeProperty, HeadProperty, StrokeThicknessProperty, RunningProperty);
    }

    public PulseTrace()
    {
        IsHitTestVisible = false;
        _timer.Tick += (_, _) => Step();
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>Couleur du point qui parcourt le tracé ; celle du trait par défaut.</summary>
    public IBrush? Head
    {
        get => GetValue(HeadProperty);
        set => SetValue(HeadProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>Largeur d'un battement, en pixels.</summary>
    public double Period
    {
        get => GetValue(PeriodProperty);
        set => SetValue(PeriodProperty, value);
    }

    /// <summary>Score de 0 à 100 : plus il baisse, plus le rythme devient irrégulier.</summary>
    public double Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    /// <summary>Simple ligne sans battement, pour les petits espaces (bas d'un bouton).</summary>
    public bool Flat
    {
        get => GetValue(FlatProperty);
        set => SetValue(FlatProperty, value);
    }

    public bool Running
    {
        get => GetValue(RunningProperty);
        set => SetValue(RunningProperty, value);
    }

    /// <summary>Vrai seulement quand le tracé est réellement en train de bouger.</summary>
    internal bool IsMoving => _timer.IsEnabled;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        foreach (var visual in this.GetSelfAndVisualAncestors())
        {
            visual.PropertyChanged += OnAncestorChanged;
            _ancestors.Add(visual);
        }

        Motion.Changed += OnMotionChanged;
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var visual in _ancestors)
        {
            visual.PropertyChanged -= OnAncestorChanged;
        }

        _ancestors.Clear();
        Motion.Changed -= OnMotionChanged;
        _timer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LevelProperty || change.Property == PeriodProperty || change.Property == FlatProperty)
        {
            _geometry = null;
            InvalidateVisual();
        }
        else if (change.Property == RunningProperty)
        {
            _head = 0;
            UpdateTimer();
        }
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width < 4 || size.Height < 1 || Stroke is not { } stroke)
        {
            return;
        }

        if (_geometry is null || _geometrySize != size)
        {
            _geometry = Build(size);
            _geometrySize = size;
        }

        var color = stroke is ISolidColorBrush solid ? solid.Color : Colors.White;
        if (!Running)
        {
            context.DrawGeometry(null, PenFor(Fade(color, size.Width)), _geometry);
            return;
        }

        if (!Motion.Enabled)
        {
            context.DrawGeometry(null, PenFor(stroke), _geometry);
            return;
        }

        context.DrawGeometry(null, PenFor(new SolidColorBrush(color, 0.28)), _geometry);
        var tail = Math.Max(24, size.Width * 0.35);
        var x = _head * (size.Width + tail);
        var comet = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(x - tail, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(x, 0, RelativeUnit.Absolute),
        };
        comet.GradientStops.Add(new GradientStop(Transparent(color), 0));
        comet.GradientStops.Add(new GradientStop(color, 1));
        using (context.PushClip(new Rect(Math.Max(0, x - tail), -4, Math.Max(0, Math.Min(size.Width, x) - Math.Max(0, x - tail)), size.Height + 8)))
        {
            context.DrawGeometry(null, PenFor(comet), _geometry);
        }

        if (!Flat && x <= size.Width)
        {
            context.DrawEllipse(Head ?? stroke, null, new Point(x, HeightAt(x, size)), StrokeThickness * 1.7, StrokeThickness * 1.7);
        }
    }

    private Pen PenFor(IBrush brush) => new(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static Color Transparent(Color color) => Color.FromArgb(0, color.R, color.G, color.B);

    /// <summary>Le tracé s'efface à ses deux bouts au lieu de se couper net.</summary>
    private static LinearGradientBrush Fade(Color color, double width)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(width, 0, RelativeUnit.Absolute),
        };
        brush.GradientStops.Add(new GradientStop(Transparent(color), 0));
        brush.GradientStops.Add(new GradientStop(color, 0.18));
        brush.GradientStops.Add(new GradientStop(color, 0.72));
        brush.GradientStops.Add(new GradientStop(Transparent(color), 1));
        return brush;
    }

    private IEnumerable<Point> Points(Size size)
    {
        var middle = size.Height / 2;
        var amplitude = Math.Max(0, middle - StrokeThickness);
        yield return new Point(0, middle);
        if (!Flat)
        {
            var rhythm = Level >= 80 ? Steady : Level >= 50 ? Uneven : Erratic;
            var count = Math.Max(1, (int)Math.Round(size.Width / Math.Max(16, Period)));
            var period = size.Width / count;
            for (var beat = 0; beat < count; beat++)
            {
                var force = rhythm[beat % rhythm.Length] * amplitude;
                foreach (var (x, y) in Beat)
                {
                    yield return new Point((beat + x) * period, middle + (y * force));
                }
            }
        }

        yield return new Point(size.Width, middle);
    }

    private StreamGeometry Build(Size size)
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        var first = true;
        foreach (var point in Points(size))
        {
            if (first)
            {
                context.BeginFigure(point, isFilled: false);
                first = false;
            }
            else
            {
                context.LineTo(point);
            }
        }

        context.EndFigure(isClosed: false);
        return geometry;
    }

    private double HeightAt(double x, Size size)
    {
        var previous = new Point(0, size.Height / 2);
        foreach (var point in Points(size))
        {
            if (point.X >= x)
            {
                var span = point.X - previous.X;
                return span <= 0 ? point.Y : previous.Y + ((point.Y - previous.Y) * (x - previous.X) / span);
            }

            previous = point;
        }

        return previous.Y;
    }

    private void OnMotionChanged(object? sender, EventArgs e)
    {
        UpdateTimer();
        InvalidateVisual();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        var minimized = TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized };
        var moving = Running && Motion.Enabled && !minimized && _ancestors.Count > 0 && _ancestors.TrueForAll(v => v.IsVisible);
        if (moving && !_timer.IsEnabled)
        {
            _last = Environment.TickCount64;
            _timer.Start();
        }
        else if (!moving)
        {
            _timer.Stop();
        }
    }

    private void Step()
    {
        var now = Environment.TickCount64;
        _head = (_head + ((now - _last) / 1000d / SweepSeconds)) % 1;
        _last = now;
        InvalidateVisual();
    }
}
