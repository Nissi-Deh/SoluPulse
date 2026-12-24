using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

public sealed class RecoveryDestinationTests
{
    private static RecoveryDestination Volume(string device, uint serial = 0, bool remote = false, string fileSystem = "NTFS", long free = 1_000_000) =>
        new(device, serial, remote, fileSystem, free);

    private static readonly RecoveryDestination Source = Volume(@"\Device\HarddiskVolume5", 0xCAFE);

    [Theory]
    [InlineData(@"\Device\HarddiskVolume5", 1u, false, true)]
    [InlineData(@"\device\harddiskvolume5", 1u, false, true)]
    [InlineData(@"\Device\HarddiskVolume55", 1u, false, false)]
    [InlineData(@"\Device\HarddiskVolume6", 0xCAFEu, false, false)] // Disque cloné : même numéro de série, autre volume.
    [InlineData(@"\Device\Mup", 0xCAFEu, true, true)] // \\localhost\partage : le support lui-même.
    [InlineData(@"\Device\Mup", 0xBEEFu, true, false)]
    [InlineData(@"\Device\Mup", 0u, true, false)]
    public void TheRealVolumeIsCompared(string device, uint serial, bool remote, bool refused)
    {
        var refusal = Volume(device, serial, remote).Refusal([Source], 10);

        Assert.Equal(refused, refusal is not null);
        if (refused)
        {
            Assert.Contains("sur le support", refusal, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AVolumeThatWasTheSourceWhenTheSearchStartedIsRefusedToo() =>
        Assert.NotNull(Volume(@"\Device\HarddiskVolume5").Refusal([Volume(@"\Device\HarddiskVolume9"), Source], 10));

    /// <summary>Un partage sans numéro de série peut être le support lui-même : l'utilisateur doit confirmer.</summary>
    [Theory]
    [InlineData(true, 0u, true)]
    [InlineData(true, 0xBEEFu, false)]
    [InlineData(false, 0u, false)]
    public void AShareWithoutSerialNumberIsUnknown(bool remote, uint serial, bool unknown) =>
        Assert.Equal(unknown, Volume(@"\Device\Mup", serial, remote).IsUnknownShare);

    [Fact]
    public void WhenInDoubtTheAnswerIsNo()
    {
        Assert.NotNull(Volume("").Refusal([Source], 10));
        Assert.NotNull(Volume(@"\Device\HarddiskVolume6").Refusal([Volume("")], 10));
        Assert.NotNull(Volume(@"\Device\HarddiskVolume6").Refusal([], 10));
    }

    [Fact]
    public void FreeSpaceIsChecked()
    {
        var destination = Volume(@"\Device\HarddiskVolume6", free: 5_000_000);

        Assert.Null(destination.Refusal([Source], 5_000_000));
        Assert.Equal("Il n'y a pas assez de place ici : il faut 7 Mo, il reste 5 Mo. Choisissez un autre disque ou cochez moins de fichiers.", destination.Refusal([Source], 7_000_000));
    }

    [Theory]
    [InlineData("FAT32", 4_294_967_295, true)]
    [InlineData("FAT32", 4_294_967_296, false)]
    [InlineData("exFAT", 4_294_967_296, true)]
    [InlineData("NTFS", 4_294_967_296, true)]
    public void Fat32StopsAtFourGigabytes(string fileSystem, long size, bool accepted) => Assert.Equal(accepted, Volume("x", fileSystem: fileSystem).Accepts(size));

    [Theory]
    [InlineData(@"\Device\HarddiskVolume5\Photos\2024", @"\Device\HarddiskVolume5", false)]
    [InlineData(@"\Device\HarddiskVolume5", @"\Device\HarddiskVolume5", false)]
    [InlineData(@"\Device\Mup\serveur\partage", @"\Device\Mup", true)]
    [InlineData(@"C:\Photos", "", false)]
    [InlineData("", "", false)]
    public void TheVolumeIsReadFromTheDevicePath(string path, string device, bool remote) => Assert.Equal((device, remote), RecoveryDestination.Split(path));

    /// <summary>Sur ce PC : une jonction posée ailleurs est suivie jusqu'au vrai volume, et la lettre donne le même.</summary>
    [Fact]
    public void AFolderAndItsDriveLetterGiveTheSameVolume()
    {
        var folder = Path.GetTempPath();
        var letter = Path.GetPathRoot(Path.GetFullPath(folder))![..2];

        var destination = RecoveryDestination.Read(folder);

        Assert.StartsWith(@"\Device\", destination.Device, StringComparison.Ordinal);
        Assert.True(destination.Free > 0);
        Assert.NotEmpty(destination.FileSystem);
        Assert.NotNull(destination.Refusal([RecoveryDestination.ReadSource(letter)], 1));
    }

    [Fact]
    public void AMissingFolderOrDriveIsReported()
    {
        Assert.Throws<IOException>(() => RecoveryDestination.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        Assert.Equal("", RecoveryDestination.ReadSource("?:").Device);
    }

    [Theory]
    [InlineData(0, "0 octets")]
    [InlineData(1, "1 octet")]
    [InlineData(999, "999 octets")]
    [InlineData(34_000, "34 Ko")]
    [InlineData(3_240_000, "3,2 Mo")]
    [InlineData(64_000_000_000, "64 Go")]
    [InlineData(2_000_000_000_000, "2 To")]
    public void SizesAreReadable(long bytes, string expected) => Assert.Equal(expected, Bytes.Text(bytes));
}
