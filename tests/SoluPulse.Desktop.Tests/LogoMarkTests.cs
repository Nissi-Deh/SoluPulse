using Avalonia;
using SoluPulse.Desktop.Controls;

namespace SoluPulse.Desktop.Tests;

/// <summary>Une fois l'animation finie, le logo est exactement celui de l'icône (mêmes points que le dessin d'origine).</summary>
public class LogoMarkTests
{
    [Fact]
    public void TheRingEndsWhereTheLogoSays()
    {
        var ring = LogoMark.Ring(1);

        Near(new Point(18.2, 12.8), ring[0]);
        Near(new Point(45.8, 12.8), ring[^1]);
        Assert.Contains(ring, p => p.Y > 59); // L'ouverture est en haut : l'anneau passe par le bas.
    }

    [Fact]
    public void TheLetterFollowsTheLogo()
    {
        var letter = LogoMark.Letter(1);

        Near(new Point(39.4, 28), letter[0]);
        Near(new Point(24.6, 42.4), letter[^1]);
        Near(new Point(32, 35.2), LogoMark.Letter(0.5)[^1]);
        Assert.Contains(letter, p => p.X < 25 && p.Y < 30); // Boucle du haut ouverte à droite,
        Assert.Contains(letter, p => p.X > 39 && p.Y > 41); // boucle du bas ouverte à gauche.
    }

    [Fact]
    public void NothingIsDrawnBeforeTheStart()
    {
        Assert.Empty(LogoMark.Ring(0));
        Assert.Empty(LogoMark.Letter(0));
    }

    private static void Near(Point expected, Point actual) =>
        Assert.True(Math.Abs(expected.X - actual.X) < 0.1 && Math.Abs(expected.Y - actual.Y) < 0.1, $"{expected} attendu, {actual} obtenu");
}
