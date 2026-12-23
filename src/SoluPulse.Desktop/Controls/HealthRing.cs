using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// L'anneau du logo, ouvert vers le bas, qui se remplit selon le score et se termine par un point.
/// Quand <see cref="Value"/> est animée, <see cref="DisplayText"/> compte avec elle.
/// </summary>
public sealed class HealthRing : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<HealthRing, double>(nameof(Value));

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<HealthRing, string?>(nameof(Text));

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<HealthRing, double>(nameof(Thickness), 12);

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<HealthRing, IBrush?>(nameof(Track));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<HealthRing, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> StateProperty =
        AvaloniaProperty.Register<HealthRing, IBrush?>(nameof(State));

    public static readonly StyledProperty<IBrush?> DotProperty =
        AvaloniaProperty.Register<HealthRing, IBrush?>(nameof(Dot));

    public static readonly DirectProperty<HealthRing, string> DisplayTextProperty =
        AvaloniaProperty.RegisterDirect<HealthRing, string>(nameof(DisplayText), r => r.DisplayText);

    private const double Start = 125;
    private const double Sweep = 290;

    private string _displayText = "…";

    static HealthRing()
    {
        AffectsRender<HealthRing>(ValueProperty, ThicknessProperty, TrackProperty, StrokeProperty, StateProperty, DotProperty);
        AutomationProperties.AccessibilityViewProperty.OverrideDefaultValue<HealthRing>(AccessibilityView.Raw);
    }

    public HealthRing()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Le score en texte, tel que fourni par la page (« … » tant qu'il est inconnu).</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    /// <summary>Couleur fixe de l'anneau ; sinon, celle de <see cref="State"/> adaptée au thème.</summary>
    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public IBrush? Dot
    {
        get => GetValue(DotProperty);
        set => SetValue(DotProperty, value);
    }

    public string DisplayText
    {
        get => _displayText;
        private set => SetAndRaise(DisplayTextProperty, ref _displayText, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == TextProperty)
        {
            DisplayText = int.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                ? Math.Round(Value).ToString(CultureInfo.InvariantCulture)
                : Text ?? "";
        }
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var radius = (size - (Thickness * 1.5)) / 2;
        if (radius <= 0)
        {
            return;
        }

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        DrawArc(context, center, radius, Sweep, Track);
        var value = Math.Clamp(Value, 0, 100);
        if (value <= 0)
        {
            return;
        }

        var stroke = Stroke ?? Palette.Display(State, this);
        DrawArc(context, center, radius, Sweep * value / 100, stroke);
        if (Dot is not null)
        {
            context.DrawEllipse(Dot, null, At(center, radius, Start + (Sweep * value / 100)), Thickness * 0.72, Thickness * 0.72);
        }
    }

    private void DrawArc(DrawingContext context, Point center, double radius, double sweep, IBrush? brush)
    {
        if (brush is null)
        {
            return;
        }

        var geometry = new StreamGeometry();
        using (var builder = geometry.Open())
        {
            builder.BeginFigure(At(center, radius, Start), isFilled: false);
            builder.ArcTo(At(center, radius, Start + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise);
            builder.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(brush, Thickness, lineCap: PenLineCap.Round), geometry);
    }

    private static Point At(Point center, double radius, double degrees)
    {
        var angle = degrees * Math.PI / 180;
        return new Point(center.X + (radius * Math.Cos(angle)), center.Y + (radius * Math.Sin(angle)));
    }
}
