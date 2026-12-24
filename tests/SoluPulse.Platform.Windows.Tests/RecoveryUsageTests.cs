using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Fichiers encore présents : ni proposés par la recherche approfondie, ni copiés à la place d'un fichier supprimé.</summary>
public sealed class RecoveryUsageTests
{
    private static readonly byte[] Present = SampleFiles.Jpeg(9000, 1);
    private static readonly byte[] Deleted = SampleFiles.Jpeg(9000, 2);

    /// <summary>Une photo présente au cluster 200, une photo supprimée au cluster 400.</summary>
    private static (byte[] Image, Action<uint> Use, Func<uint, long> Offset) Volume(string kind)
    {
        if (kind == "NTFS")
        {
            var ntfs = new NtfsImage();
            Present.CopyTo(ntfs.Data, 200 * NtfsImage.Cluster);
            ntfs.Use(200, 3);
            Deleted.CopyTo(ntfs.Data, 400 * NtfsImage.Cluster);
            return (ntfs.Data, c => ntfs.Use(c, 1), c => c * (long)NtfsImage.Cluster);
        }

        if (kind == "exFAT")
        {
            var exFat = new ExFatImage();
            exFat.Write(Present, true, Clusters(200, Present, ExFatImage.ClusterSize));
            exFat.Use(Clusters(200, Present, ExFatImage.ClusterSize));
            exFat.Write(Deleted, false, Clusters(400, Deleted, ExFatImage.ClusterSize));
            return (exFat.Bytes, c => exFat.Use(c), c => exFat.Offset(c));
        }

        var (bits, count) = kind switch { "FAT12" => (12, 2000), "FAT16" => (16, 6000), _ => (32, 70_000) };
        var fat = new FatImage(bits, count);
        fat.Write(Present, true, Clusters(200, Present, fat.ClusterSize));
        fat.Write(Deleted, false, Clusters(400, Deleted, fat.ClusterSize));
        return (fat.Bytes, c => fat.Link(c, 0x0FFFFFFF), c => fat.Offset(c));
    }

    private static uint[] Clusters(int first, byte[] content, int size) => [.. Enumerable.Range(first, (content.Length + size - 1) / size).Select(c => (uint)c)];

    [Theory]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    [InlineData("FAT12")]
    [InlineData("FAT16")]
    [InlineData("FAT32")]
    public void TheDeepSearchLeavesOutFilesThatStillExist(string kind)
    {
        var (image, use, offset) = Volume(kind);
        using var volume = new MemoryVolume(image);

        var file = Assert.Single(RecoveryRun.Scan(new SignatureScanner(), volume));

        Assert.Equal((offset(400), RecoveryChance.Bonne, false, false), (file.Extents[0].Offset, file.Chance, file.MayExist, file.Reused));
        Assert.Equal(Deleted, RecoveryRun.Content(file, image));

        // Reprise en partie : elle reste montrée, avec moins de chances.
        use(401);
        Assert.Equal((RecoveryChance.Partielle, true), RecoveryRun.Scan(new SignatureScanner(), volume).Select(f => (f.Chance, f.Reused)).Single());
    }

    [Theory]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    [InlineData("FAT12")]
    [InlineData("FAT16")]
    [InlineData("FAT32")]
    public void EveryClusterHasItsOwnState(string kind)
    {
        var (image, use, offset) = Volume(kind);
        uint[] used = [500, 501, 503, 563, 564, 640];
        Array.ForEach(used, use);
        using var volume = new MemoryVolume(image);
        var usage = VolumeUsage.TryOpen(volume, default)!;

        for (var cluster = 490u; cluster < 700; cluster++)
        {
            Assert.Equal(used.Contains(cluster), usage.RunAt(offset(cluster)).Used);
        }

        var size = offset(501) - offset(500);
        Assert.Equal((true, offset(502)), usage.RunAt(offset(500) + 1));
        Assert.Equal((false, offset(563)), usage.RunAt(offset(504)));
        Assert.Equal(2 * size, usage.CountUsed([new Extent(offset(502), 62 * size), new Extent(-1, 1000)], default));
        Assert.Equal((false, long.MaxValue), usage.RunAt(image.Length));
    }

    /// <summary>Après un formatage rapide, tout l'ancien contenu est en zone libre.</summary>
    [Fact]
    public void AFormattedSupportStillGivesItsOldFiles()
    {
        var image = new ExFatImage();
        image.Write(Present, false, Clusters(200, Present, ExFatImage.ClusterSize));
        image.Write(Deleted, false, Clusters(400, Deleted, ExFatImage.ClusterSize));
        using var volume = new MemoryVolume(image.Bytes);

        var files = RecoveryRun.Scan(new SignatureScanner(), volume);

        Assert.Equal([Present, Deleted], files.Select(f => RecoveryRun.Content(f, image.Bytes)));
        Assert.All(files, f => Assert.False(f.MayExist));
    }

    [Fact]
    public void WithoutAReadableFileSystemEverythingIsShownWithAWarning()
    {
        var (image, _, _) = Volume("exFAT");
        using var healthy = new MemoryVolume(image);
        Assert.Equal(2, RecoveryRun.Scan(new SignatureScanner(showExisting: true), healthy).Count);

        image.AsSpan(0, 512).Clear();
        using var damaged = new MemoryVolume(image);
        var files = RecoveryRun.Scan(new SignatureScanner(), damaged);

        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.True(f.MayExist));
    }

    [Theory]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    [InlineData("FAT32")]
    public void AFileReplacedSinceTheSearchIsNotCopied(string kind)
    {
        var (image, use, offset) = Volume(kind);
        using var volume = new MemoryVolume(image);
        var file = Assert.Single(RecoveryRun.Scan(new SignatureScanner(), volume));
        Assert.False(DeletedFileStream.IsOverwritten(volume, file, default));

        use(401);

        Assert.True(DeletedFileStream.IsOverwritten(volume, file, default));
        // Annoncé comme repris en partie dès la recherche : refusé seulement quand il n'en reste rien.
        var partial = file with { Reused = true };
        Assert.False(DeletedFileStream.IsOverwritten(volume, partial, default));
        for (var at = offset(400); at < offset(400) + file.Size; at += offset(401) - offset(400))
        {
            use((uint)(400 + ((at - offset(400)) / (offset(401) - offset(400)))));
        }

        Assert.True(DeletedFileStream.IsOverwritten(volume, partial, default));
    }

    [Fact]
    public void OverlapsBeyondTheLimitAreCountedAsShared()
    {
        static DeletedFile At(long offset) => new("", "a", 10, null, RecoveryChance.Bonne, [new Extent(offset, 10)]);

        Assert.Equal([false, true, true, false], RecoveryOverlaps.Find([At(0), At(100), At(105), At(10)]));
        Assert.Equal([false, false, true], RecoveryOverlaps.Find([At(0), At(100), At(200)], maxExtents: 2));
    }
}
