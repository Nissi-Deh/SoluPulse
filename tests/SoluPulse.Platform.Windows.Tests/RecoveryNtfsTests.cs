using System.Buffers.Binary;
using System.Text;
using SoluPulse.Platform.Windows.Recovery;
using static SoluPulse.Platform.Windows.Tests.NtfsImage;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Fichiers supprimés d'un volume NTFS, sur des images fabriquées en mémoire, saines ou piégées.</summary>
public sealed class RecoveryNtfsTests
{
    private const int Photos = 30;
    private const int Target = 40;

    private static readonly ulong Root = Reference(RootIndex, 5);
    private static readonly ulong PhotosReference = Reference(Photos, 1);

    private readonly NtfsImage _image = new();

    public RecoveryNtfsTests() => _image.Folder(Photos, "Photos", Root, sequence: 1);

    [Fact]
    public void ASmallFileKeptInTheTableIsRecovered()
    {
        var content = NtfsImage.Random(300, 1);
        _image.Deleted(Target, "note.txt", PhotosReference, Content(content));

        var file = Assert.Single(Scan());

        Assert.Equal(("note.txt", "Photos", 300L, RecoveryChance.Bonne), (file.Name, file.Folder, file.Size, file.Chance));
        Assert.Equal(Modified, file.ModifiedAt);
        Assert.Equal(content, Recover(file));
    }

    [Fact]
    public void AFileInSeveralPiecesIsPutBackInOrder()
    {
        var first = _image.Fill(700, 2 * Cluster, 1);
        var second = _image.Fill(300, Cluster, 2);
        var third = _image.Fill(900, 3 * Cluster, 3);
        var size = (6 * Cluster) - 1000;
        _image.Deleted(Target, "film.mp4", Root, Content([(700, 2), (300, 1), (900, 3)], size));

        var file = Assert.Single(Scan());

        Assert.Equal((NtfsFolders.Root, RecoveryChance.Bonne, 3), (file.Folder, file.Chance, file.Extents.Count));
        Assert.Equal([.. first, .. second, .. third[..^1000]], Recover(file));
    }

    [Fact]
    public void TheLongNameIsPreferredToTheShortOne()
    {
        _image.Put(Target, 2, inUse: false, directory: false,
            FileName(Root, "VACANC~1.JPG", space: 2), FileName(Root, "Vacances à la mer.jpeg"), FileName(Root, "VACANC~2.JPG", space: 2), Content([1, 2, 3]));

        Assert.Equal("Vacances à la mer.jpeg", Assert.Single(Scan()).Name);
    }

    [Fact]
    public void PresentFilesAndFoldersAreNotListed()
    {
        _image.Put(Target, 2, inUse: true, directory: false, FileName(Root, "présent.txt"), Content([1]));
        _image.Folder(Target + 1, "Ancien dossier", Root, sequence: 3, inUse: false);

        Assert.Empty(Scan());
    }

    [Fact]
    public void ADeletedParentFolderIsStillNamed()
    {
        // Le numéro de séquence a augmenté à la suppression du dossier.
        _image.Folder(31, "Vacances", PhotosReference, sequence: 8, inUse: false);
        _image.Deleted(Target, "mer.jpg", Reference(31, 7), Content([1]));

        Assert.Equal(@"Photos\Vacances", Assert.Single(Scan()).Folder);
    }

    [Theory]
    [InlineData(8, true)] // La place du dossier a été reprise par un autre dossier.
    [InlineData(9, false)] // Reprise, puis libérée de nouveau.
    public void AFolderThatReplacedTheOriginalOneIsNotShown(ushort sequence, bool inUse)
    {
        _image.Folder(31, "Autre dossier", PhotosReference, sequence, inUse);
        _image.Deleted(Target, "mer.jpg", Reference(31, 7), Content([1]));

        Assert.Equal("", Assert.Single(Scan()).Folder);
    }

    [Fact]
    public void TheKnownEndOfAPathIsKept()
    {
        _image.Folder(31, "Vacances", Reference(99, 1), sequence: 1);
        _image.Deleted(Target, "mer.jpg", Reference(31, 1), Content([1]));

        Assert.Equal(@"…\Vacances", Assert.Single(Scan()).Folder);
    }

    [Fact]
    public void FoldersThatContainEachOtherDoNotLoop()
    {
        _image.Folder(31, "A", Reference(32, 1), sequence: 1);
        _image.Folder(32, "B", Reference(31, 1), sequence: 1);
        _image.Folder(33, "C", Reference(33, 1), sequence: 1);
        _image.Deleted(Target, "1.jpg", Reference(31, 1), Content([1]));
        _image.Deleted(Target + 1, "2.jpg", Reference(33, 1), Content([1]));

        Assert.All(Scan(), f => Assert.Equal("", f.Folder));
    }

    [Theory]
    [InlineData(0, RecoveryChance.Bonne)]
    [InlineData(1, RecoveryChance.Partielle)]
    [InlineData(4, RecoveryChance.Perdu)]
    public void TheChanceComesFromTheClustersReusedSince(int reused, RecoveryChance expected)
    {
        _image.Fill(700, 4 * Cluster, 1);
        _image.Deleted(Target, "a.jpg", Root, Content([(700, 4)], 4 * Cluster));
        _image.Use(700, reused);

        Assert.Equal(expected, Assert.Single(Scan()).Chance);
    }

    [Theory]
    [InlineData(0x0001)] // Compressé par NTFS.
    [InlineData(0x4000)] // Chiffré par EFS.
    public void ACompressedOrEncryptedFileIsNeverGivenBackWrong(ushort flags)
    {
        _image.Fill(700, Cluster, 1);
        _image.Deleted(Target, "a.docx", Root, Content([(700, 1)], Cluster, flags: flags));

        AssertLost(Assert.Single(Scan()));
    }

    [Fact]
    public void AFileCompressedByCompactOsIsNeverGivenBackAsZeros()
    {
        _image.Fill(700, Cluster, 1);
        _image.Deleted(Target, "a.exe", Root, Content([(-1, 4)], 4 * Cluster), Content([(700, 1)], Cluster, name: "WofCompressedData"));

        AssertLost(Assert.Single(Scan()));
    }

    [Fact]
    public void OtherStreamsAreIgnored()
    {
        _image.Deleted(Target, "a.txt", Root, Content([9, 9, 9, 9], "Zone.Identifier"), Content([1, 2]));

        Assert.Equal([1, 2], Recover(Assert.Single(Scan())));
    }

    [Fact]
    public void HolesAndTheUnwrittenEndAreZeros()
    {
        var content = _image.Fill(700, 2 * Cluster, 1);
        _image.Deleted(Target, "a.bin", Root, Content([(700, 1), (-1, 2), (701, 1)], 4 * Cluster, written: (3 * Cluster) + 100));

        var recovered = Recover(Assert.Single(Scan()));

        Assert.Equal([.. content[..Cluster], .. new byte[2 * Cluster], .. content[Cluster..(Cluster + 100)], .. new byte[Cluster - 100]], recovered);
    }

    [Fact]
    public void AnAttributeListLeadsToTheOtherPieces()
    {
        var first = _image.Fill(700, Cluster, 1);
        var second = _image.Fill(300, Cluster, 2);
        var owner = Reference(Target, 1);
        _image.PutExtension(50, 4, inUse: false, directory: false, owner, Content([(300, 1)], 0, firstVcn: 1));
        _image.Deleted(Target, "grand.zip", Root,
            Resident(0x20, [.. ListEntry(0x80, 0, owner), .. ListEntry(0x80, 1, Reference(50, 3))]), Content([(700, 1)], 2 * Cluster));

        var file = Assert.Single(Scan());

        Assert.Equal(RecoveryChance.Bonne, file.Chance);
        Assert.Equal([.. first, .. second], Recover(file));
    }

    [Fact]
    public void AMissingPieceIsAnnounced()
    {
        _image.Fill(700, Cluster, 1);
        _image.Deleted(Target, "grand.zip", Root, Resident(0x20, ListEntry(0x80, 1, Reference(50, 3))), Content([(700, 1)], 2 * Cluster));

        var file = Assert.Single(Scan());

        Assert.Equal((RecoveryChance.Partielle, 2L * Cluster), (file.Chance, file.Size));
    }

    [Fact]
    public void AFileEmptiedFromTheRecycleBinGetsItsNameBack()
    {
        _image.Folder(31, "$Recycle.Bin", Root, sequence: 1);
        _image.Folder(32, "S-1-5-21-1", Reference(31, 1), sequence: 1);
        _image.Folder(33, "$RDOSSIE", Reference(32, 1), sequence: 2, inUse: false);
        _image.Deleted(Target, "$RABC123.jpg", Reference(32, 1), Content([1]));
        _image.Deleted(Target + 1, "$IABC123.jpg", Reference(32, 1), Content(Origin(@"C:\Users\Alice\Photos\mer.jpg")));
        _image.Deleted(Target + 2, "plan.pdf", Reference(33, 1), Content([2]));
        _image.Deleted(Target + 3, "$IDOSSIE", Reference(32, 1), Content(Origin(@"C:\Travaux")));
        _image.Deleted(Target + 4, "$RSEUL00.txt", Reference(32, 1), Content([3]));

        var files = Scan().Select(f => (f.Folder, f.Name)).ToList();

        Assert.Equal([(@"Users\Alice\Photos", "mer.jpg"), ("Travaux", "plan.pdf"), (@"$Recycle.Bin\S-1-5-21-1", "$RSEUL00.txt")], files);
    }

    [Fact]
    public void ARecordWithAWrongCheckMarkIsSkipped()
    {
        _image.Deleted(Target, "faux.txt", Root, Content([1]));
        _image.Deleted(Target + 1, "vrai.txt", Root, Content([1]));
        _image.Data[Offset(Target) + 510] ^= 0xFF;

        Assert.Equal("vrai.txt", Assert.Single(Scan()).Name);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(8u)]
    [InlineData(0x7FFFFFF8u)]
    [InlineData(0xFFFFFFF8u)]
    public void AnAttributeThatLiesAboutItsLengthStopsTheRecordOnly(uint length)
    {
        var liar = Content([1]);
        BinaryPrimitives.WriteUInt32LittleEndian(liar.AsSpan(4), length);
        _image.Deleted(Target, "faux.txt", Root, liar);
        _image.Deleted(Target + 1, "vrai.txt", Root, Content([1]));

        Assert.Equal("vrai.txt", Assert.Single(Scan()).Name);
    }

    [Theory]
    [InlineData(0x10, uint.MaxValue)] // Longueur du contenu.
    [InlineData(0x10, 1000u)]
    [InlineData(0x14, 0xFFFFu)] // Place du contenu.
    public void AContentLargerThanItsAttributeIsNotRead(int position, uint value)
    {
        var liar = Content([1, 2, 3]);
        BinaryPrimitives.WriteUInt32LittleEndian(liar.AsSpan(position), value);
        _image.Deleted(Target, "faux.txt", Root, liar);

        Assert.Empty(Scan());
    }

    [Theory]
    [InlineData(Clusters - 1, 2)] // Dépasse la fin du volume.
    [InlineData(1_000_000, 1)]
    public void AnImpossibleLocationIsShownAsLost(long cluster, long count)
    {
        _image.Deleted(Target, "faux.bin", Root, Content([(cluster, count)], count * Cluster));

        AssertLost(Assert.Single(Scan()));
    }

    [Fact]
    public void AnImpossibleSizeIsShownAsLostWithoutAllocating()
    {
        _image.Deleted(Target, "faux.bin", Root, Content([(700, 1)], long.MaxValue));

        AssertLost(Assert.Single(Scan()));
    }

    [Fact]
    public void AnUnreadableSectorLosesOnlyItsRecord()
    {
        _image.Deleted(Target, "perdu.txt", Root, Content([1]));
        _image.Deleted(Target + 1, "vrai.txt", Root, Content([1]));
        var volume = new NtfsTestVolume(_image.Data) { BadSectors = { Offset(Target) / NtfsTestVolume.Sector } };

        Assert.Equal("vrai.txt", Assert.Single(Scan(volume)).Name);
    }

    [Fact]
    public void ADamagedStartUsesTheCopies()
    {
        _image.Deleted(Target, "vrai.txt", Root, Content([1]));
        var data = _image.WithBackupBoot();
        data.AsSpan(0, 512).Clear();
        data.AsSpan((int)Offset(0), RecordSize).Clear();

        Assert.Equal("vrai.txt", Assert.Single(Scan(new NtfsTestVolume(data))).Name);
    }

    [Fact]
    public void AVolumeFormattedSinceIsNotReadAsNtfs()
    {
        var data = _image.WithBackupBoot();
        "MSDOS5.0"u8.CopyTo(data.AsSpan(3));

        Assert.False(new NtfsScanner().Recognizes(new NtfsTestVolume(data), default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(511)]
    [InlineData(100_000)]
    public void AnythingElseIsNotRecognized(int length)
    {
        Assert.False(new NtfsScanner().Recognizes(new NtfsTestVolume(new byte[length]), default));
        Assert.False(new NtfsScanner().Recognizes(new NtfsTestVolume(NtfsImage.Random(length, 5)), default));
    }

    [Fact]
    public void TheScanStopsWhenTheLimitIsReached()
    {
        _image.Deleted(Target, "1.txt", Root, Content([1]));
        _image.Deleted(Target + 1, "2.txt", Root, Content([1]));
        var count = 0;

        new NtfsScanner().Scan(new NtfsTestVolume(_image.Data), _ => ++count < 1, new Progress(), default);

        Assert.Equal(1, count);
    }

    [Fact]
    public void TheRecycleBinComesFirstSoThatTheLimitNeverHidesIt()
    {
        _image.Folder(31, "$Recycle.Bin", Root, sequence: 1);
        _image.Folder(32, "S-1-5-21-1", Reference(31, 1), sequence: 1);
        for (var i = 0; i < 20; i++)
        {
            _image.Deleted(Target + i, $"cache{i}.tmp", Root, Content([1]));
        }

        _image.Deleted(100, "$RABC123.jpg", Reference(32, 1), Content([1]));
        var files = new List<string>();

        new NtfsScanner().Scan(new NtfsTestVolume(_image.Data), f =>
        {
            files.Add(f.Name);
            return files.Count < 5;
        }, new Progress(), default);

        Assert.Equal(["$RABC123.jpg", "cache0.tmp", "cache1.tmp", "cache2.tmp", "cache3.tmp"], files);
    }

    [Fact]
    public void TheScanStopsWhenCancelled()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => new NtfsScanner().Scan(new NtfsTestVolume(_image.Data), _ => true, new Progress(), source.Token));
    }

    /// <summary>Chaque fichier cite la même longue liste : sans budget, le travail serait multiplié par le nombre de fichiers.</summary>
    [Fact]
    public void ManyFilesCitingTheSameRecordsDoNotMultiplyTheWork()
    {
        var entries = Enumerable.Range(0, 20).SelectMany(i => ListEntry(0x80, 1, Reference(200 + i, 1))).ToArray();
        for (var i = 60; i < 200; i++)
        {
            _image.Deleted(i, "a", Root, Resident(0x20, entries), Content([1]));
        }

        var volume = new NtfsTestVolume(_image.Data);
        Scan(volume);

        Assert.InRange(volume.BytesRead, 0, 2_000_000);
    }

    /// <summary>Chaque fichier cite la même longue liste, rangée hors de la table : 256 Ko relus par fichier.</summary>
    [Fact]
    public void ManyFilesCitingAHugeListDoNotMultiplyTheWork()
    {
        const int size = 256 * 1024;
        for (var i = 0; i < size; i += 0x20)
        {
            ListEntry(0x10, 0, 0).CopyTo(_image.Data, (1000 * Cluster) + i);
        }

        for (var i = 40; i < 256; i++)
        {
            _image.Deleted(i, "a", Root, Content([(1000, size / Cluster)], size, type: 0x20), Content([1]));
        }

        var volume = new NtfsTestVolume(_image.Data);

        Assert.Equal(216, Scan(volume).Count);
        Assert.InRange(volume.BytesRead, 0, 20_000_000);
    }

    /// <summary>La table des fichiers décrit ses morceaux dans des enregistrements qui se citent en chaîne : leur lecture s'arrête sur demande.</summary>
    [Fact]
    public void OpeningStopsWhenCancelled()
    {
        _image.Put(0, 1, inUse: true, directory: false, Resident(0x20, ListEntry(0x80, 64, Reference(50, 1))), Content([(4, 32), (120, 32)], 256 * RecordSize));
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => new NtfsScanner().Recognizes(new NtfsTestVolume(_image.Data), source.Token));
    }

    [Fact]
    public void TheFragmentsOfTheTableAreLimited()
    {
        // Cette table est en deux morceaux.
        Assert.NotNull(NtfsVolume.TryOpen(new NtfsTestVolume(_image.Data), default, maxMftFragments: 2));
        Assert.Null(NtfsVolume.TryOpen(new NtfsTestVolume(_image.Data), default, maxMftFragments: 1));
    }

    /// <summary>
    /// Des milliers de supports abîmés au hasard, toujours les mêmes : jamais d'autre erreur que « illisible », jamais
    /// de morceau hors du support, et le contenu annoncé se lit jusqu'au bout.
    /// </summary>
    [Fact]
    public void ACorruptedVolumeNeverBreaksTheScan()
    {
        FillWithEverything();
        var random = new Random(20261223);
        var metadata = Enumerable.Range(0, 80).Select(i => (Start: (int)Offset(i), Length: RecordSize)).Append((0, 512)).ToArray();
        for (var round = 0; round < 4000; round++)
        {
            var data = _image.Data;
            var changes = new Stack<(int Position, byte Value)>();
            for (var i = random.Next(1, 12); i > 0; i--)
            {
                var (start, length) = metadata[random.Next(metadata.Length)];
                var position = start + random.Next(length);
                changes.Push((position, data[position]));
                data[position] = random.Next(4) switch { 0 => 0, 1 => 0xFF, 2 => 0x7F, _ => (byte)random.Next(256) };
            }

            var volume = new NtfsTestVolume(data);
            if (new NtfsScanner().Recognizes(volume, default))
            {
                Scan(volume).ForEach(f => AssertReadable(volume, f));
            }

            foreach (var (position, value) in changes)
            {
                data[position] = value;
            }
        }
    }

    [Fact]
    public void BitsAreCountedLikeOneByOne()
    {
        var bits = NtfsImage.Random(256, 3);
        bool IsSet(int i) => (bits[i / 8] >> (i % 8) & 1) != 0;

        foreach (var (start, count) in new[] { (0, 2048), (3, 5), (7, 200), (64, 64), (63, 66), (100, 0), (1, 2047) })
        {
            Assert.Equal(Enumerable.Range(start, count).Count(IsSet), NtfsVolume.CountBits(bits, start, count));
        }
    }

    private void FillWithEverything()
    {
        _image.Folder(31, "Vacances", PhotosReference, sequence: 8, inUse: false);
        _image.Folder(32, "$Recycle.Bin", Root, sequence: 1);
        _image.Folder(33, "S-1-5-21-1", Reference(32, 1), sequence: 1);
        _image.Deleted(40, "a.txt", Reference(31, 7), Content([1, 2, 3]));
        _image.Deleted(41, "b.mp4", Root, Content([(700, 2), (300, 1), (900, 3)], 6 * Cluster));
        _image.Deleted(42, "c.bin", Root, Content([(700, 1), (-1, 2), (701, 1)], 4 * Cluster, written: 9000));
        _image.PutExtension(50, 4, inUse: false, directory: false, Reference(43, 1), Content([(300, 1)], 0, firstVcn: 1));
        _image.Deleted(43, "d.zip", Root, Resident(0x20, [.. ListEntry(0x80, 0, Reference(43, 1)), .. ListEntry(0x80, 1, Reference(50, 3))]), Content([(700, 1)], 2 * Cluster));
        _image.Deleted(44, "$RABC123.jpg", Reference(33, 1), Content([1]));
        _image.Deleted(45, "$IABC123.jpg", Reference(33, 1), Content(Origin(@"C:\Photos\mer.jpg")));
        ListEntry(0x80, 0, Reference(46, 1)).CopyTo(_image.Data, 1000 * Cluster);
        _image.Deleted(46, "e.zip", Root, Content([(1000, 1)], 0x20, type: 0x20), Content([(710, 1)], Cluster));
    }

    private static byte[] Origin(string path)
    {
        var content = new byte[28 + ((path.Length + 1) * 2)];
        content[0] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(24), path.Length + 1);
        Encoding.Unicode.GetBytes(path).CopyTo(content, 28);
        return content;
    }

    private static void AssertReadable(NtfsTestVolume volume, DeletedFile file)
    {
        Assert.InRange(file.Size, 0, long.MaxValue);
        Assert.All(file.Extents, e => Assert.True(e.Length > 0 && (e.Offset == -1 || (e.Offset >= 0 && e.Offset + e.Length <= volume.Length))));
        if (DeletedFileStream.HasContent(file))
        {
            Assert.InRange(file.Size, 0, volume.Length);
            using var stream = new DeletedFileStream(volume, file);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            Assert.Equal(file.Size, content.Length);
        }
    }

    private static void AssertLost(DeletedFile file)
    {
        Assert.Equal(RecoveryChance.Perdu, file.Chance);
        Assert.False(DeletedFileStream.HasContent(file));
    }

    private List<DeletedFile> Scan() => Scan(new NtfsTestVolume(_image.Data));

    private static List<DeletedFile> Scan(IVolumeSource volume)
    {
        var files = new List<DeletedFile>();
        new NtfsScanner().Scan(volume, f =>
        {
            files.Add(f);
            return true;
        }, new Progress(), default);
        return files;
    }

    private byte[] Recover(DeletedFile file)
    {
        using var stream = new DeletedFileStream(new NtfsTestVolume(_image.Data), file);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        Assert.False(stream.TakeDamaged());
        return content.ToArray();
    }

    private sealed class Progress : IProgress<double>
    {
        private double _last;

        public void Report(double value)
        {
            Assert.InRange(value, _last, 1);
            _last = value;
        }
    }
}
