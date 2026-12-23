using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Controls;

/// <summary>Niveau de 0 à 100 en petites graduations, comme sur un appareil de mesure. La valeur est toujours écrite à côté.</summary>
public sealed class LevelBar : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<LevelBar, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> StateProperty =
        AvaloniaProperty.Register<LevelBar, IBrush?>(nameof(State));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<LevelBar, IBrush?>(nameof(Track));

    private const double TickWidth = 3;
    private const double Pitch = 6;

    static LevelBar()
    {
        AffectsRender<LevelBar>(ValueProperty, StateProperty, TrackProperty);
        AutomationProperties.AccessibilityViewProperty.OverrideDefaultValue<LevelBar>(AccessibilityView.Raw);
    }

    public LevelBar()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush? State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var count = (int)((Bounds.Width + Pitch - TickWidth) / Pitch);
        if (count <= 0)
        {
            return;
        }

        var filled = Value <= 0 ? 0 : Math.Max(1, (int)Math.Round(count * Math.Min(100, Value) / 100));
        var brush = Palette.Display(State, this);
        for (var i = 0; i < count; i++)
        {
            var tick = new Rect(i * Pitch, 0, TickWidth, Bounds.Height);
            context.DrawRectangle(i < filled ? brush : Track, null, new RoundedRect(tick, TickWidth / 2));
        }
    }
}
