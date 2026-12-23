using SoluPulse.Platform.Windows.Collectors;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Les noms de mesure sont gardés 2 ans : ils ne doivent rien contenir qui identifie un matériel précis.</summary>
public sealed class StorageMetricTests
{
    [Fact]
    public void AnUnknownDiskNeverPublishesItsWindowsIdentifier()
    {
        var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"SCSI\DISK&VEN_A\1"] = "Disque A", [@"SCSI\DISK&VEN_B\2"] = "" };
        var unknown = new List<string>();

        var known = StorageHealthCollector.SmartMetric(@"SCSI\DISK&VEN_A\1_0", models, unknown);
        var first = StorageHealthCollector.SmartMetric(@"SCSI\DISK&VEN_B\2_0", models, unknown);
        var second = StorageHealthCollector.SmartMetric(@"USBSTOR\DISK\SERIE123_0", models, unknown);

        Assert.DoesNotContain("inconnu", known, StringComparison.Ordinal);
        Assert.Contains("inconnu", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.DoesNotContain("serie123", second, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(second, StorageHealthCollector.SmartMetric(@"usbstor\disk\serie123_0", models, unknown));
    }
}
