using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>
/// Lecture brute, sur un fichier ouvert sans cache : Windows y refuse les lectures non alignées, comme sur un volume,
/// et aucun droit d'administrateur n'est nécessaire.
/// </summary>
public sealed class RecoveryVolumeSourceTests
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void AnyPositionAndLengthCanBeRead(int sector)
    {
        using var folder = new TestFolder();
        var data = NtfsImage.Random(3 * 1024 * 1024 + 1536, 1);
        using var volume = Open(folder, data, sector);
        var random = new Random(4);
        var cases = Enumerable.Range(0, 300).Select(i => (Offset: random.Next(data.Length), Length: random.Next(1, i % 10 == 0 ? 2_500_000 : 5000)))
            .Append((0, data.Length)).Append((data.Length - 1, 10)).Append((511, 2)).Append((65_535, 2));

        foreach (var (offset, length) in cases)
        {
            var buffer = new byte[length];
            var read = volume.Read(offset, buffer);

            Assert.Equal(Math.Min(length, data.Length - offset), read);
            Assert.True(data.AsSpan(offset, read).SequenceEqual(buffer.AsSpan(0, read)), $"{offset} + {length}");
        }
    }

    [Fact]
    public void NothingIsReadPastTheEnd()
    {
        using var folder = new TestFolder();
        using var volume = Open(folder, new byte[4096], 512);

        Assert.Equal(0, volume.Read(4096, new byte[10]));
        Assert.Equal(0, volume.Read(long.MaxValue, new byte[10]));
        Assert.Throws<ArgumentOutOfRangeException>(() => volume.Read(-1, new byte[10]));
    }

    [Fact]
    public void AClosedVolumeIsNotRead()
    {
        using var folder = new TestFolder();
        var volume = Open(folder, new byte[4096], 512);
        volume.Dispose();

        Assert.Throws<ObjectDisposedException>(() => volume.Read(0, new byte[10]));
    }

    [Fact]
    public void TheIdentityFollowsTheVolumeSerialAndIgnoresWhatWindowsChanges()
    {
        var data = new byte[8192];
        var before = Identity(data);

        data[0x41] = 1;
        data[0x70] = 50;
        Assert.Equal(before, Identity(data));

        data[0x48] = 1;
        Assert.NotEqual(before, Identity(data));
        Assert.NotEqual(Identity(new byte[8192]), Identity(new byte[4096]));
    }

    [Theory]
    [InlineData("e:")]
    [InlineData("E")]
    [InlineData(@"E:\")]
    [InlineData("PhysicalDrive0")]
    [InlineData(@"..\C:")]
    [InlineData("")]
    public void OnlyADriveLetterIsOpened(string letter)
    {
        Assert.Throws<ArgumentException>(() => VolumeSource.Open(letter));
        Assert.Null(RecoveryVolumes.Find(letter));
    }

    private static string Identity(byte[] data)
    {
        using var folder = new TestFolder();
        using var volume = Open(folder, data, 512);
        return volume.ReadIdentity();
    }

    private static VolumeSource Open(TestFolder folder, byte[] data, int sector)
    {
        var path = folder.At("volume.bin");
        File.WriteAllBytes(path, data);
        return new VolumeSource(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, NoBuffering), data.Length, sector);
    }
}
