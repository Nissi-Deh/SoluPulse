using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace SoluPulse.Desktop.Views;

/// <summary>Ligne à puce. La puce est dessinée à part du texte, qui reste ainsi traduisible tel quel.</summary>
public sealed class BulletLine : Grid
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<BulletLine, string?>(nameof(Text));

    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap };

    public BulletLine()
    {
        ColumnDefinitions = new ColumnDefinitions("18,*");
        Margin = new Thickness(0, 3);
        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(2, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        dot.Bind(Shape.FillProperty, dot.GetResourceObservable("Accent"));
        SetColumn(_text, 1);
        Children.Add(dot);
        Children.Add(_text);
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
