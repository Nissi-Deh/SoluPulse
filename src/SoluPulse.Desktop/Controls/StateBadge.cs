using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.Views;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Étiquette d'état : icône, mot et couleur. Le fond est teinté, sauf « Critique » qui est plein,
/// pour que l'œil trouve d'abord ce qui presse.
/// </summary>
public sealed class StateBadge : Border
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<StateBadge, string?>(nameof(Text));

    public static readonly StyledProperty<IBrush?> StateProperty =
        AvaloniaProperty.Register<StateBadge, IBrush?>(nameof(State));

    private readonly IconView _icon = new() { Width = 14, Height = 14, StrokeThickness = 2.2, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _label = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    public StateBadge()
    {
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(8, 4, 10, 4);
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _icon, _label } };
        ActualThemeVariantChanged += (_, _) => Update();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public IBrush? State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _label.Text = Text;
        }
        else if (change.Property == StateProperty)
        {
            Update();
        }
    }

    private void Update()
    {
        var color = Palette.ColorOf(State);
        var solid = color == Palette.Critique;
        var ink = solid ? Brushes.White : Palette.Display(State, this);
        Background = solid ? new SolidColorBrush(color) : Palette.Soft(color, this);
        _icon.Data = Icons.ForState(color);
        _icon.Foreground = ink;
        _label.Foreground = ink;
    }
}
