using SoluPulse.Contracts;
using SoluPulse.Core.Rules;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Tests;

public sealed class AlertToolsTests
{
    [Fact]
    public void EveryShortcutOfTheRulesOpensSomething()
    {
        Assert.Equal(RuleShortcuts.InSoluPulse.Concat(RuleShortcuts.InWindows).Order(), AlertShortcuts.Keys.Order());
        Assert.All(RuleShortcuts.InWindows, key => Assert.NotNull(AlertShortcuts.WindowsTarget(key)));
        Assert.All(RuleShortcuts.InSoluPulse, key => Assert.Null(AlertShortcuts.WindowsTarget(key)));
        Assert.Null(AlertShortcuts.WindowsTarget("cmd.exe"));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, "Rien ne fait baisser le score.")]
    [InlineData(2, 0, 2, 0, "2 points à surveiller, rien d'urgent.")]
    [InlineData(3, 1, 2, 0, "1 problème critique fait baisser le score : à régler en premier.")]
    [InlineData(4, 0, 0, 1, "4 conseils, sans effet sur le score.\n1 alerte mise de côté ne compte pas.")]
    public void TheHomePageExplainsTheScore(int active, int critical, int attention, int aside, string expected) =>
        Assert.Equal(expected, DashboardViewModel.Explain(new StatusReply { ActiveAlerts = active, CriticalAlerts = critical, AttentionAlerts = attention, SetAsideAlerts = aside }));

    [Fact]
    public void CopiesOfAProgramAreAddedUp()
    {
        ProgramUsage.Sample At(int id, string name, double cpu, bool window = false) => new(id, name, TimeSpan.FromSeconds(cpu), 100, window, name == "jeu" ? "Mon jeu" : "");

        var programs = ProgramUsage.Combine(
            [At(1, "jeu", 10), At(2, "jeu", 5), At(3, "autre", 500)],
            [At(1, "jeu", 11, true), At(2, "jeu", 6), At(3, "nouveau", 900), At(4, "explorer", 1, true)],
            TimeSpan.FromSeconds(1), 4).ToDictionary(p => p.Process);

        Assert.Equal(("Mon jeu", 50.0, 200.0, true), (programs["jeu"].Name, programs["jeu"].CpuPercent, programs["jeu"].MemoryMb, programs["jeu"].CanClose));
        Assert.Equal(0, programs["nouveau"].CpuPercent); // Numéro repris par un autre programme.
        Assert.False(programs["explorer"].CanClose);
    }

    [Fact]
    public void SoluPulseAndTheDesktopAreNeverClosed()
    {
        Assert.False(ProgramUsage.MayClose("explorer"));
        Assert.False(ProgramUsage.MayClose("SoluPulse.Desktop"));
        Assert.True(ProgramUsage.MayClose("chrome"));
    }

    [Fact]
    public void TonightIsOfferedOnlyWhileItIsStillAhead()
    {
        Assert.Equal(TimeSpan.FromHours(4), Restart.UntilEvening(new DateTime(2026, 12, 23, 18, 0, 0)));
        Assert.Null(Restart.UntilEvening(new DateTime(2026, 12, 23, 21, 50, 0)));
        Assert.Null(Restart.UntilEvening(new DateTime(2026, 12, 23, 23, 0, 0)));
    }
}
