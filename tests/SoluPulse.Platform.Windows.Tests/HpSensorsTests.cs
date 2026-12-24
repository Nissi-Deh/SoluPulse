using SoluPulse.Platform.Windows.Collectors;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class HpSensorsTests
{
    [Theory]
    [InlineData(19, 0, 3072u, true, 3072)]
    [InlineData(19, 0, 0u, true, 0)] // Ventilateur à l'arrêt : une vraie mesure.
    [InlineData(2, 0, 58u, false, 58)]
    [InlineData(2, -1, 585u, false, 58.5)]
    [InlineData(3, 0, 140u, false, 60)]
    public void ReadingsAreConverted(ushort unit, int modifier, uint raw, bool fan, double expected) =>
        Assert.Equal(new HpSensors.Reading("CPU Fan", fan, expected), HpSensors.Parse(" CPU Fan ", unit, modifier, raw));

    [Theory]
    [InlineData("CPU Fan", 19, null)] // Valeur absente : ce n'est pas un ventilateur à l'arrêt.
    [InlineData("CPU Fan", 19, 65535u)]
    [InlineData("CPU Temperature", 2, 0u)]
    [InlineData("CPU Temperature", 2, 255u)]
    [InlineData("Tension", 5, 12u)]
    [InlineData("", 19, 3000u)]
    [InlineData(null, 19, 3000u)]
    public void ImpossibleOrUnknownReadingsAreIgnored(string? name, ushort unit, uint? raw) =>
        Assert.Null(HpSensors.Parse(name, unit, 0, raw));

    /// <summary>La règle « processeur chaud et ventilateur lent » suit ventilateur.*.tours_min.</summary>
    [Fact]
    public void OnlyTheProcessorFanFeedsTheOverheatingRule()
    {
        Assert.StartsWith("ventilateur.", HpSensors.FanMetric("CPU Fan"), StringComparison.Ordinal);
        Assert.StartsWith("ventilateur_gpu.", HpSensors.FanMetric("GPU Fan"), StringComparison.Ordinal);
        Assert.StartsWith("ventilateur_boitier.", HpSensors.FanMetric("Rear Chassis Fan"), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingNeverThrows() => Assert.NotNull(HpSensors.Read());
}
