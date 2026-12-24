using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class RecoveryExFatTests
{
    private static readonly byte[] Data = SampleFiles.Noise(3500, 2);

    private static List<DeletedFile> Scan(ExFatImage image, params long[] badSectors)
    {
        using var volume = new MemoryVolume(image.Bytes, badSectors);
        Assert.True(new ExFatScanner().Recognizes(volume, default));
        Assert.False(new FatScanner().Recognizes(volume, default));
        return RecoveryRun.Scan(new ExFatScanner(), volume);
    }

    [Fact]
    public void ADeletedFileWithoutChainIsReadInOnePiece()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Add(ExFatImage.Root, "Été à la plage, album.jpg", 100, (ulong)Data.Length, true, true);
        image.Use(50);
        image.Add(ExFatImage.Root, "présent.txt", 50, 10, false, true);

        var file = Assert.Single(Scan(image));

        Assert.Equal("Été à la plage, album.jpg", file.Name);
        Assert.Equal(RecoveryChance.Bonne, file.Chance);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 14, 30, 11, TimeSpan.FromHours(1)), file.ModifiedAt);
        Assert.Equal(Data, RecoveryRun.Content(file, image.Bytes));
    }

    [Fact]
    public void AFragmentedFileFollowsTheChainLeftInTheTable()
    {
        var image = new ExFatImage();
        image.Write(Data, true, 100, 105, 90, 91);
        image.Add(ExFatImage.Root, "film.mp4", 100, (ulong)Data.Length, true, false);

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Bonne, file.Chance);
        Assert.Equal(3, file.Extents.Count);
        Assert.Equal(Data, RecoveryRun.Content(file, image.Bytes));
    }

    [Theory]
    [InlineData(100u)]
    [InlineData(0u)]
    [InlineData(4_000_000_000u)]
    public void ABrokenOrLoopingChainIsReplacedByAGuess(uint after)
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Link(100, 101);
        image.Link(101, after);
        image.Add(ExFatImage.Root, "film.mp4", 100, (ulong)Data.Length, true, false);

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Partielle, file.Chance);
        Assert.Equal(Data, RecoveryRun.Content(file, image.Bytes));
    }

    [Fact]
    public void ReusedClustersLowerTheChance()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Write(Data, false, 200, 201, 202, 203);
        image.Use(102, 200);
        image.Add(ExFatImage.Root, "milieu.bin", 100, (ulong)Data.Length, true, true);
        image.Add(ExFatImage.Root, "début.bin", 200, (ulong)Data.Length, true, true);

        var files = Scan(image);

        Assert.Equal(RecoveryChance.Partielle, files[0].Chance);
        Assert.Equal(RecoveryChance.Perdu, files[1].Chance);
    }

    [Fact]
    public void ADeletedFolderIsExplored()
    {
        var image = new ExFatImage();
        image.Add(ExFatImage.Root, "DCIM", 60, 2048, true, true, isDirectory: true);
        for (var i = 0; i < 13; i++)
        {
            image.Add(60, $"P{i}.jpg", 100, (ulong)Data.Length, i % 2 == 0, true);
        }

        image.Write(Data, false, 100, 101, 102, 103);

        var files = Scan(image);

        Assert.Equal(13, files.Count);
        Assert.All(files, f => Assert.Equal("DCIM", f.Folder));
    }

    [Fact]
    public void TheUnwrittenEndIsAHole()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Add(ExFatImage.Root, "réservé.bin", 100, (ulong)Data.Length, true, true, valid: 1500);

        var file = Assert.Single(Scan(image));

        Assert.Equal([new Extent(image.Offset(100), 1500), new Extent(-1, 2000)], file.Extents);
    }

    [Fact]
    public void ASpaceReservedButNeverWrittenIsLost()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Add(ExFatImage.Root, "réservé.bin", 100, (ulong)Data.Length, true, true, valid: 0);

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Perdu, file.Chance);
        Assert.Empty(file.Extents);
    }

    [Fact]
    public void WrongChecksumsAndFalseSizesAreIgnored()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Add(ExFatImage.Root, "abîmé.txt", 100, 500, true, true, wrongChecksum: true);
        image.Add(ExFatImage.Root, "énorme.txt", 100, ulong.MaxValue, true, false);
        image.Add(ExFatImage.Root, "menteur.txt", 100, 500, true, true, valid: 5000);
        image.Add(ExFatImage.Root, "ailleurs.txt", 4_000_000_000, 500, true, true);
        image.Add(ExFatImage.Root, "déborde.txt", 1990, 100 * 1024, true, true);

        var files = Scan(image);

        Assert.Equal(["ailleurs.txt", "déborde.txt"], files.Select(f => f.Name).Order());
        Assert.All(files, f => Assert.Equal(RecoveryChance.Perdu, f.Chance));
    }

    [Fact]
    public void AnUnreadableOccupancyTableOnlyLowersTheChance()
    {
        var image = new ExFatImage();
        image.Write(Data, false, 100, 101, 102, 103);
        image.Add(ExFatImage.Root, "photo.jpg", 100, (ulong)Data.Length, true, true);

        Assert.Equal(RecoveryChance.Partielle, Assert.Single(Scan(image, image.Offset(2) / 512)).Chance);
    }
}
