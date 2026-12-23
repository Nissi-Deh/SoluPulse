using SoluPulse.Desktop.Controls;

namespace SoluPulse.Desktop.Tests;

/// <summary>Le pourcentage affiché : exact quand l'outil le donne, sinon estimé et annoncé comme tel.</summary>
public sealed class WorkProgressTests
{
    [Theory]
    [InlineData(0, true, "0 %")]
    [InlineData(62.7, true, "62 %")]
    [InlineData(40.9, false, "environ 40 %")]
    public void AnEstimateIsAnnouncedAsSuch(double percent, bool measured, string expected) =>
        Assert.Equal(expected, WorkProgress.Describe(percent, measured));

    [Theory]
    [InlineData(62.3, 62.3)]
    [InlineData(-5, 0)]
    [InlineData(100, 99)] // Jamais 100 avant la fin.
    [InlineData(150, 99)]
    public void AMeasuredValueIsShownRatherThanTheEstimate(double value, double expected) =>
        Assert.Equal(expected, WorkProgress.Next(shown: 0, value, elapsed: 15, expected: 30));

    [Fact]
    public void AnUnknownValueIsEstimated() =>
        Assert.Equal(45, WorkProgress.Next(shown: 0, double.NaN, elapsed: 15, expected: 30), precision: 6);

    [Fact]
    public void ThePercentageNeverGoesBack()
    {
        // 62 % mesurés, puis l'étape suivante ne donne rien (estimation : 3 %), puis repart de zéro.
        Assert.Equal(62, WorkProgress.Next(shown: 62, double.NaN, elapsed: 1, expected: 30));
        Assert.Equal(62, WorkProgress.Next(shown: 62, value: 5, elapsed: 1, expected: 30));

        // Il reprend dès que l'avancement dépasse ce qui est affiché.
        Assert.Equal(70, WorkProgress.Next(shown: 62, value: 70, elapsed: 1, expected: 30));
        Assert.Equal(90, WorkProgress.Next(shown: 62, double.NaN, elapsed: 30, expected: 30), precision: 6);
    }

    [Fact]
    public void TheEstimateAlwaysGrowsAndNeverReachesTheEnd()
    {
        var previous = WorkProgress.Estimate(0, 60);
        Assert.Equal(0, previous);
        for (var elapsed = 1; elapsed <= 3600; elapsed++)
        {
            var estimate = WorkProgress.Estimate(elapsed, 60);
            Assert.True(estimate > previous && estimate < 100, $"{estimate} après {previous}, à {elapsed} s");
            previous = estimate;
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(7200)]
    public void TheEstimateIsNinetyAtTheExpectedDuration(double expected) =>
        Assert.Equal(90, WorkProgress.Estimate(expected, expected), precision: 6);

    [Fact]
    public void AnExpectedDurationOfZeroIsAccepted()
    {
        Assert.Equal(0, WorkProgress.Estimate(0, 0));
        Assert.InRange(WorkProgress.Estimate(10, 0), 90, 99);
    }
}
