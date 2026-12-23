using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.Views;

namespace SoluPulse.Desktop.Controls;

/// <summary>Message encadré avec son icône : une erreur par défaut, ou un état. Il disparaît quand le texte est vide.</summary>
public sealed class Notice : Border
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<Notice, string?>(nameof(Text));

    public static readonly StyledProperty<IBrush?> StateProperty =
        AvaloniaProperty.Register<Notice, IBrush?>(nameof(State), new SolidColorBrush(Palette.Critique));

    private readonly IconView _icon = new() { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

    public Notice()
    {
        IsVisible = false;
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(14, 12);
        Grid.SetColumn(_text, 1);
        Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { _icon, _text } };
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        ActualThemeVariantChanged += (_, _) => Update();
        Update();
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
            _text.Text = Text;
            IsVisible = !string.IsNullOrEmpty(Text);
        }
        else if (change.Property == StateProperty)
        {
            Update();
        }
    }

    private void Update()
    {
        var color = Palette.ColorOf(State);
        Background = Palette.Soft(color, this);
        _icon.Data = Icons.ForState(color);
        _icon.Foreground = Palette.Display(State, this);
        _text.Foreground = _icon.Foreground;
    }
}
