using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class RecoveryStreamTests
{
    private readonly byte[] _data = NtfsImage.Random(256 * 1024, 1);

    private static DeletedFile File(long size, params Extent[] extents) => new("", "a", size, null, RecoveryChance.Bonne, extents);

    [Fact]
    public void AnUnreadableSectorIsReplacedAndAnnounced()
    {
        var volume = new NtfsTestVolume(_data) { BadSectors = { 20 } };
        using var stream = new DeletedFileStream(volume, File(32 * 1024, new Extent(4096, 32 * 1024)));
        var content = new byte[32 * 1024];

        Assert.Equal(content.Length, stream.Read(content));

        // Secteur 20 : octet 10 240 du support, dans la deuxième zone de 4 Ko du fichier.
        Assert.True(stream.TakeDamaged());
        Assert.False(stream.TakeDamaged());
        Assert.True(content.AsSpan(0, 4096).SequenceEqual(_data.AsSpan(4096, 4096)));
        Assert.False(content.AsSpan(4096, 4096).ContainsAnyExcept((byte)0));
        Assert.True(content.AsSpan(8192).SequenceEqual(_data.AsSpan(12_288, 24 * 1024)));
    }

    [Fact]
    public void TheContentStopsAtTheSizeOfTheFile()
    {
        using var stream = new DeletedFileStream(new NtfsTestVolume(_data), File(10, new Extent(0, 4096)));

        Assert.Equal(10, stream.Read(new byte[100]));
        Assert.Equal(0, stream.Read(new byte[100]));
    }

    [Theory]
    [InlineData(long.MaxValue - 10, 4096)]
    [InlineData(255 * 1024, 4096)]
    public void AnExtentOutsideTheVolumeGivesZerosAndIsAnnounced(long offset, long length)
    {
        using var stream = new DeletedFileStream(new NtfsTestVolume(_data), File(length, new Extent(offset, length)));
        var content = new byte[length];

        Assert.Equal(content.Length, stream.Read(content));
        Assert.True(stream.TakeDamaged());
    }

    [Fact]
    public void AMissingEndIsAnnounced()
    {
        using var stream = new DeletedFileStream(new NtfsTestVolume(_data), File(8192, new Extent(0, 4096)));

        Assert.Equal(8192, stream.Read(new byte[8192]));
        Assert.True(stream.TakeDamaged());
    }

    [Fact]
    public void TheReadStopsWhenCancelled()
    {
        using var source = new CancellationTokenSource();
        using var stream = new DeletedFileStream(new NtfsTestVolume(_data), File(8192, new Extent(0, 8192)), source.Token);
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => stream.Read(new byte[8192]));
    }

    [Fact]
    public void AFileErasedByTheSsdIsRecognized()
    {
        _data.AsSpan(64 * 1024, 64 * 1024).Clear();
        var volume = new NtfsTestVolume(_data);

        Assert.True(DeletedFileStream.LooksErased(volume, File(64 * 1024, new Extent(64 * 1024, 64 * 1024))));

        // Un fichier peut commencer par des zéros sans être effacé.
        Assert.False(DeletedFileStream.LooksErased(volume, File(128 * 1024, new Extent(64 * 1024, 128 * 1024))));
        Assert.False(DeletedFileStream.LooksErased(volume, File(3, []) with { Resident = new byte[3] }));
        Assert.False(DeletedFileStream.LooksErased(volume, File(4096, new Extent(long.MaxValue - 10, 4096))));
    }
}
