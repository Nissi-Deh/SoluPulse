using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Avalonia;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using SoluPulse.Desktop.Controls;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Views;

public sealed partial class HistoryView : UserControl
{
    private readonly Axis _values = new();
    private INotifyPropertyChanged? _source;

    public HistoryView()
    {
        AvaloniaXamlLoader.Load(this);
        this.GetControl<CartesianChart>("Chart").YAxes = [_values];
        ActualThemeVariantChanged += (_, _) => Paint();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Listen(DataContext as INotifyPropertyChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Listen(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>La page est recréée à chaque visite, son modèle non : on se désabonne en partant.</summary>
    private void Listen(INotifyPropertyChanged? source)
    {
        _source?.PropertyChanged -= OnChanged;
        _source = source;
        _source?.PropertyChanged += OnChanged;
        Paint();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.Series) or nameof(HistoryViewModel.XAxes))
        {
            Paint();
        }
    }

    /// <summary>Donne au graphique les couleurs du thème affiché : courbe d'accent, lignes de repère discrètes, chiffres lisibles.</summary>
    private void Paint()
    {
        if (DataContext is not HistoryViewModel model || this.FindControl<CartesianChart>("Chart") is not { } chart)
        {
            return;
        }

        chart.AnimationsSpeed = Motion.Enabled ? TimeSpan.FromMilliseconds(250) : TimeSpan.Zero;
        var accent = Color("Accent");
        foreach (var line in model.Series.OfType<LineSeries<DateTimePoint>>())
        {
            line.Stroke = new SolidColorPaint(accent, 2.5f);
            line.Fill = new SolidColorPaint(accent.WithAlpha(28));
            line.GeometryStroke = null;
            line.GeometryFill = null;
        }

        foreach (var axis in model.XAxes.Append(_values))
        {
            axis.LabelsPaint = new SolidColorPaint(Color("MutedText"));
            axis.TextSize = 12;
        }

        _values.SeparatorsPaint = new SolidColorPaint(Color("CardBorder"), 1);
        foreach (var axis in model.XAxes)
        {
            axis.SeparatorsPaint = null;
        }

        chart.TooltipBackgroundPaint = new SolidColorPaint(Color("ToolTipBackground"));
        chart.TooltipTextPaint = new SolidColorPaint(Color("ToolTipForeground"));
    }

    private SKColor Color(string token) =>
        this.TryFindResource(token, ActualThemeVariant, out var found) && found is ISolidColorBrush { Color: var c }
            ? new SKColor(c.R, c.G, c.B, c.A)
            : SKColors.Gray;
}
