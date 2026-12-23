using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.VisualTree;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Onglet de la navigation : une languette de la couleur de la page, soudée à elle par deux angles rentrants,
/// qui glisse jusqu'à l'élément choisi. Placée derrière la liste, sans effet sur la souris ni le clavier.
/// </summary>
public sealed class SlidingIndicator : Control
{
    public static readonly StyledProperty<SelectingItemsControl?> TargetProperty =
        AvaloniaProperty.Register<SlidingIndicator, SelectingItemsControl?>(nameof(Target));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<SlidingIndicator, IBrush?>(nameof(Fill));

    private const double Corner = 14;
    private const double Weld = 16;

    private int _index = -1;
    private double _top = double.NaN;

    static SlidingIndicator()
    {
        AffectsRender<SlidingIndicator>(FillProperty);
    }

    public SlidingIndicator()
    {
        IsHitTestVisible = false;
        IsVisible = false;
    }

    public SelectingItemsControl? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TargetProperty)
        {
            if (change.OldValue is SelectingItemsControl old)
            {
                old.LayoutUpdated -= OnMoved;
                old.SelectionChanged -= OnMoved;
            }

            if (change.NewValue is SelectingItemsControl target)
            {
                target.LayoutUpdated += OnMoved;
                target.SelectionChanged += OnMoved;
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        var (width, height) = (Bounds.Width, Bounds.Height);
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            var corner = new Size(Corner, Corner);
            var weld = new Size(Weld, Weld);
            path.BeginFigure(new Point(width + 1, -Weld), isFilled: true);
            path.LineTo(new Point(width, -Weld));
            path.ArcTo(new Point(width - Weld, 0), weld, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(Corner, 0));
            path.ArcTo(new Point(0, Corner), corner, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(0, height - Corner));
            path.ArcTo(new Point(Corner, height), corner, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(width - Weld, height));
            path.ArcTo(new Point(width, height + Weld), weld, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(width + 1, height + Weld));
            path.EndFigure(isClosed: true);
        }

        context.DrawGeometry(Fill, null, shape);
    }

    /// <summary>La ligne elle-même, sans le nom de famille affiché au-dessus.</summary>
    private static Visual Row(Control container) =>
        container.GetVisualDescendants().FirstOrDefault(v => v.Name == "Body") ?? container;

    private void OnMoved(object? sender, EventArgs e)
    {
        if (Target is not { } target || Parent is not Visual parent)
        {
            return;
        }

        if (target.ContainerFromIndex(target.SelectedIndex) is not { } container
            || Row(container) is not { Bounds.Height: > 0 } row
            || row.TranslatePoint(default, parent) is not { } origin)
        {
            IsVisible = false;
            _index = -1;
            return;
        }

        if (_index == target.SelectedIndex && Math.Abs(origin.Y - _top) < 0.5 && Math.Abs(row.Bounds.Height - Height) < 0.5)
        {
            return;
        }

        // Le glissement ne sert qu'au changement de page ; au défilement de la liste, l'onglet suit sans retard.
        var slide = _index >= 0 && _index != target.SelectedIndex;
        _index = target.SelectedIndex;
        _top = origin.Y;
        if (!slide)
        {
            Transitions = [];
        }

        Height = row.Bounds.Height;
        RenderTransform = TransformOperations.Parse(FormattableString.Invariant($"translateY({origin.Y}px)"));
        IsVisible = true;
        if (!slide)
        {
            ClearValue(TransitionsProperty);
        }
    }
}
