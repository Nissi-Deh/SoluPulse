using Avalonia;
using SoluPulse.Desktop.ViewModels;
using SoluPulse.Desktop.Views;

namespace SoluPulse.Desktop.Tests;

public sealed class TourTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"solupulse-visite-{Guid.NewGuid():N}");
    private int _homes;
    private int _diagnoses;

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private TourViewModel Tour() => new(() => _homes++, () => { _diagnoses++; return Task.CompletedTask; }, Path.Combine(_folder, "visite.txt"));

    [Fact]
    public void TheTourStartsOnceThenOnlyOnRequest()
    {
        var first = Tour();
        first.StartIfFirstTime();
        Assert.True(first.Running);
        Assert.Equal(1, _homes);
        first.FinishCommand.Execute(null);
        Assert.False(first.Running);

        var second = Tour();
        second.StartIfFirstTime();
        Assert.False(second.Running);
        second.StartCommand.Execute(null);
        Assert.True(second.Running);
    }

    [Fact]
    public void OpeningAnAlertPostponesTheTourWithoutLosingIt()
    {
        var interrupted = Tour();
        interrupted.Postpone();
        interrupted.StartIfFirstTime();
        Assert.False(interrupted.Running);

        var next = Tour();
        next.StartIfFirstTime();
        Assert.True(next.Running);
    }

    [Fact]
    public async Task TheStepsFollowEachOtherAndEndWithADiagnosis()
    {
        var tour = Tour();
        tour.Start();
        tour.PreviousCommand.Execute(null);
        Assert.True(tour.IsWelcome);
        for (var i = 0; i < 20; i++)
        {
            tour.NextCommand.Execute(null);
        }

        Assert.True(tour.IsLast);
        Assert.Equal("Étape 6 sur 6", tour.Progress);
        await tour.DiagnoseCommand.ExecuteAsync(null);
        Assert.Equal(1, _diagnoses);
        Assert.False(tour.Running);
    }

    /// <summary>La carte reste entière dans la fenêtre et, quand la place existe, à côté de ce qu'elle explique.</summary>
    [Theory]
    [InlineData(10, 100, 240, 40, false)]
    [InlineData(300, 150, 840, 240, false)]
    [InlineData(700, 500, 400, 100, false)]
    [InlineData(10, 80, 240, 560, false)]
    [InlineData(10, 10, 1160, 740, true)]
    public void TheCardStaysInTheWindow(double x, double y, double width, double height, bool overlaps)
    {
        var (stage, card, lit) = (new Size(1180, 760), new Size(380, 230), new Rect(x, y, width, height));

        var placed = new Rect(TourView.CardPosition(stage, lit, card), card);

        Assert.True(new Rect(stage).Contains(placed));
        Assert.Equal(overlaps, placed.Intersects(lit));
    }

    [Fact]
    public void InASmallWindowTheCardLeavesTheScoreReadable()
    {
        var placed = TourView.CardPosition(new Size(860, 580), new Rect(290, 120, 550, 290), new Size(380, 230));

        Assert.Equal(580 - 230 - 18, placed.Y); // Dessous, là où il reste le plus de place.
    }
}
