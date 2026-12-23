using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.Views;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Icône d'un état : la forme change avec la gravité (coche, « i », triangle, octogone), pour qu'elle se lise
/// sans la couleur. L'infobulle et les lecteurs d'écran donnent aussi le mot.
/// </summary>
public sealed class StateGlyph : Decorator
{
    public static readonly StyledProperty<IBrush?> StateProperty =
        AvaloniaProperty.Register<StateGlyph, IBrush?>(nameof(State));

    /// <summary>N'afficher l'icône que pour « Attention » et « Critique ».</summary>
    public static readonly StyledProperty<bool> OnlyProblemsProperty =
        AvaloniaProperty.Register<StateGlyph, bool>(nameof(OnlyProblems));

    private readonly IconView _icon = new() { StrokeThickness = 2 };

    public StateGlyph()
    {
        Child = _icon;
        Width = 16;
        Height = 16;
        ActualThemeVariantChanged += (_, _) => Update();
    }

    public IBrush? State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool OnlyProblems
    {
        get => GetValue(OnlyProblemsProperty);
        set => SetValue(OnlyProblemsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StateProperty || change.Property == OnlyProblemsProperty)
        {
            Update();
        }
    }

    private void Update()
    {
        var color = Palette.ColorOf(State);
        _icon.Data = Icons.ForState(color);
        _icon.Foreground = Palette.Display(State, this);
        Opacity = OnlyProblems && !Palette.IsProblem(color) ? 0 : 1;
        if (Palette.StateLabel(color) is { } label)
        {
            var text = Loc.T(label);
            ToolTip.SetTip(this, text);
            AutomationProperties.SetName(this, text);
        }
    }
}
