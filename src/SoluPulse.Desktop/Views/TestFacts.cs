using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Views;

/// <summary>Sous un test : sa durée et ce qu'il touche, pour savoir à quoi s'attendre avant de cliquer.</summary>
public sealed class TestFacts : Grid
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<TestFacts, string?>(nameof(Text));

    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };

    public TestFacts()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*");
        var icon = new IconView { Data = Icons.Duration, Width = 16, Height = 16, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        SetColumn(_text, 1);
        Children.Add(icon);
        Children.Add(_text);
        _text.Classes.Add("muted");
        icon.Classes.Add("muted");
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _text.Text = Text;
        }
    }
}
