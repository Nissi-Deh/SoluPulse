using SoluPulse.Core.Power;

namespace SoluPulse.Core.Tests;

public sealed class ProcessorModesTests
{
    // Réglages de Windows lus sur un ZBook 15 G6 en « Utilisation normale ».
    private static readonly ProcessorSettings WindowsDefault = new(2, 2, 33, 50);

    [Fact]
    public void BeforeAnyChangeTheModeIsWindowsOriginal()
    {
        Assert.Equal(ProcessorModes.Original, ProcessorModes.Identify(WindowsDefault, null));
    }

    [Fact]
    public void EachModeIsRecognisedOnceApplied()
    {
        foreach (var mode in ProcessorModes.All.Where(m => m.Settings is not null))
        {
            Assert.Equal(mode.Id, ProcessorModes.Identify(mode.Settings!, WindowsDefault));
        }
    }

    [Fact]
    public void ModesAreDistinctAndKeepTurboForGaming()
    {
        var settings = ProcessorModes.All.Where(m => m.Settings is not null).Select(m => m.Settings).ToList();
        Assert.Equal(settings.Count, settings.Distinct().Count());
        Assert.Equal(ProcessorModes.TurboOff, ProcessorModes.Find(ProcessorModes.Cool)!.Settings!.BoostAc);
        Assert.Equal(ProcessorModes.TurboEfficient, ProcessorModes.Find(ProcessorModes.Balanced)!.Settings!.BoostAc);
        Assert.Equal(ProcessorModes.TurboAggressive, ProcessorModes.Find(ProcessorModes.Gaming)!.Settings!.BoostAc);
        Assert.All(settings, s => Assert.InRange(s!.PreferenceAc, 0u, 100u));
    }

    [Fact]
    public void OriginalRestoresTheSavedSettings()
    {
        var current = ProcessorModes.Find(ProcessorModes.Gaming)!.Settings!;
        Assert.Equal(WindowsDefault, ProcessorModes.Target(ProcessorModes.Original, current, WindowsDefault));
        Assert.Equal(current, ProcessorModes.Target(ProcessorModes.Original, current, null));
        Assert.Null(ProcessorModes.Target("inconnu", current, WindowsDefault));
    }

    [Fact]
    public void SettingsChangedOutsideSoluPulseAreCustom()
    {
        Assert.Equal(ProcessorModes.Custom, ProcessorModes.Identify(new ProcessorSettings(1, 1, 80, 80), WindowsDefault));
        Assert.Equal(ProcessorModes.Original, ProcessorModes.Identify(WindowsDefault, WindowsDefault));
    }
}
