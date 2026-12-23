using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avalonia.Media;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

/// <summary>Chaque texte reste lisible sur son fond, dans les deux thèmes (WCAG : 4,5:1 ; 3:1 pour un contour).</summary>
public class ColorTests
{
    private static readonly (string Front, string Back, double Least)[] Pairs =
    [
        ("Ink", "PageBackground", 4.5), ("Ink", "IntroBackground", 4.5), ("Ink", "CardBackground", 4.5), ("Ink", "TileBackground", 4.5), ("Ink", "AccentSoft", 4.5),
        ("MutedText", "PageBackground", 4.5), ("MutedText", "CardBackground", 4.5), ("MutedText", "TileBackground", 4.5), ("MutedText", "AccentSoft", 4.5),
        ("Accent", "PageBackground", 4.5), ("Accent", "CardBackground", 4.5), ("Accent", "TileBackground", 4.5), ("Accent", "AccentSoft", 4.5),
        ("AccentForeground", "AccentGradient", 4.5), ("Ink", "ActionBackground", 4.5), ("BannerText", "BannerBackground", 4.5),
        ("SidebarText", "SidebarBackground", 4.5), ("SidebarHelp", "SidebarBackground", 4.5), ("SidebarGroup", "SidebarBackground", 4.5),
        ("SidebarSelectedText", "SidebarSelected", 4.5), ("SidebarSelectedHelp", "SidebarSelected", 4.5), ("HighlightText", "Highlight", 4.5),
        ("TextControlPlaceholderForeground", "TextControlBackground", 4.5), ("ToolTipForeground", "ToolTipBackground", 4.5),
        ("ComboBoxItemForegroundSelected", "ComboBoxItemBackgroundSelected", 4.5), ("ComboBoxItemForegroundSelectedPointerOver", "ComboBoxItemBackgroundSelectedPointerOver", 4.5),
        ("FocusRing", "PageBackground", 3), ("FocusRing", "CardBackground", 3), ("SidebarFocus", "SidebarBackground", 3),
        ("TextControlBorderBrush", "TextControlBackground", 3), ("ScrollThumbFill", "PageBackground", 3),
    ];

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void EveryTextIsReadableOnItsBackground(string theme)
    {
        var tokens = Tokens(theme);
        var weak = from pair in Pairs
                   from front in tokens[pair.Front]
                   from back in tokens[pair.Back]
                   let contrast = Contrast(front, back)
                   where contrast < pair.Least
                   select $"{pair.Front} sur {pair.Back} : {contrast:0.0} au lieu de {pair.Least}";

        Assert.Empty(weak);
    }

    [Theory]
    [InlineData("Light", false)]
    [InlineData("Dark", true)]
    public void EveryStateIsReadableOnItsCard(string theme, bool dark)
    {
        var tokens = Tokens(theme);
        var weak = from state in new[] { Palette.Ok, Palette.Information, Palette.Attention, Palette.Critique, Palette.Unknown }
                   from back in new[] { tokens["CardBackground"][0], tokens["TileBackground"][0], tokens["PageBackground"][0], Palette.Soft(state, dark) }
                   let contrast = Contrast(Palette.Display(state, dark), back)
                   where contrast < 4.5
                   select $"{state} sur {back} : {contrast:0.0}";

        Assert.Empty(weak);
    }

    [Fact]
    public void WhiteIsReadableOnTheHealthBanner()
    {
        var weak = from state in new[] { Palette.Ok, Palette.Attention, Palette.Critique, Palette.Unknown }
                   from stop in ((LinearGradientBrush)Palette.Hero(state)).GradientStops
                   where Contrast(Colors.White, stop.Color) < 4.5
                   select $"{state} : {stop.Color}";

        Assert.Empty(weak);
    }

    private static Dictionary<string, Color[]> Tokens(string theme, [CallerFilePath] string here = "")
    {
        var file = Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "SoluPulse.Desktop", "Styles", "Jetons.axaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(file).Descendants()
            .First(e => e.Name.LocalName == "ResourceDictionary" && (string?)e.Attribute(x + "Key") == theme)
            .Elements().Where(e => e.Name.LocalName.EndsWith("Brush", StringComparison.Ordinal))
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => e.DescendantsAndSelf().Attributes("Color").Select(a => Color.Parse(a.Value)).ToArray());
    }

    private static double Contrast(Color a, Color b)
    {
        var (light, dark) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (light + 0.05) / (dark + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte value) => value / 255.0 is var v && v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return (0.2126 * Linear(color.R)) + (0.7152 * Linear(color.G)) + (0.0722 * Linear(color.B));
    }
}
