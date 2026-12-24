using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Controls;

/// <summary>Ambiance du bandeau de santé : les couleurs du logo quand tout va bien, plus chaudes quand le score baisse.</summary>
public sealed class HeroBrushConverter : IValueConverter
{
    public static HeroBrushConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Palette.Hero(Palette.ColorOf(value as IBrush));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
