using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class RecoveryFatTests
{
    private static readonly byte[] Text = SampleFiles.Noise(1300, 1);

    private static List<DeletedFile> Scan(FatImage image, params long[] badSectors)
    {
        using var volume = new MemoryVolume(image.Bytes, badSectors);
        Assert.True(new FatScanner().Recognizes(volume, default));
        return RecoveryRun.Scan(new FatScanner(), volume);
    }

    [Theory]
    [InlineData(12, 2000)]
    [InlineData(16, 6000)]
    [InlineData(32, 3000)]
    public void ADeletedFileKeepsItsLongAccentedName(int bits, int clusters)
    {
        var image = new FatImage(bits, clusters);
        image.Write(Text, true, 10, 11, 12);
        image.Add(image.Root, "PRESENTETXT", 10, Text.Length, false, "présent.txt");
        image.Write(Text, false, 20, 21, 22);
        image.Add(image.Root, "\u0090T\u0090AL~1 TXT", 20, Text.Length, true, "Été à la plage, album complet.txt");

        var file = Assert.Single(Scan(image));

        Assert.Equal("Été à la plage, album complet.txt", file.Name);
        Assert.Equal("", file.Folder);
        // Plusieurs clusters et rien dans un texte ne dit qu'ils se suivent.
        Assert.Equal(RecoveryChance.Partielle, file.Chance);
        Assert.Equal(new DateTime(2026, 12, 23, 14, 30, 10), file.ModifiedAt!.Value.DateTime);
        Assert.Equal(Text, RecoveryRun.Content(file, image.Bytes));
    }

    [Fact]
    public void TheFirstLetterComesFromTheLongNameOnlyWhenItBelongsToTheFile()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 21, 22);
        image.Add(0, "RAPPORT PDF", 20, Text.Length, true);
        // Le nom long d'un autre fichier, dont l'entrée courte a été réécrite.
        image.Add(0, "VACANCESTXT", 30, Text.Length, true, "vacances.txt");
        var entry = image.Offset(0) + (2 * 32);
        "\u00E5OTES   "u8[1..].CopyTo(image.Bytes.AsSpan(entry));
        image.Bytes[entry] = 0xE5;

        var names = Scan(image).Select(f => f.Name).ToList();

        Assert.Equal("_APPORT.PDF", names[0]);
        Assert.StartsWith("_", names[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ADeletedFolderIsExploredWhileItsClustersAreFree()
    {
        var image = new FatImage(32, 3000);
        image.MakeDirectory(40, 2, false);
        image.Add(2, "PHOTOS     ", 40, 0, true, "Photos", 0x10);
        for (var i = 0; i < 14; i++)
        {
            image.Add(40, $"IMG{i:00000}JPG", (uint)(100 + i), 400, true);
            image.Write(SampleFiles.Noise(400, i), false, (uint)(100 + i));
        }

        // Suite du dossier dans le cluster libre suivant ; le 41 est occupé.
        image.Link(41, 0x0FFFFFFF);
        image.MakeDirectory(50, 40, false);
        image.Add(42, "VIDEOS     ", 50, 0, true, "Vidéos", 0x10);
        image.Add(50, "FILM    TXT", 60, 300, true, "film.txt");
        image.Write(SampleFiles.Noise(300, 60), false, 60);

        var files = Scan(image);

        Assert.Equal(15, files.Count);
        Assert.Equal(14, files.Count(f => f.Folder == "Photos"));
        var film = Assert.Single(files, f => f.Folder == @"Photos\Vidéos");
        Assert.Equal("film.txt", film.Name);
        Assert.Equal(SampleFiles.Noise(300, 60), RecoveryRun.Content(film, image.Bytes));
    }

    [Fact]
    public void AReusedFolderIsNotExplored()
    {
        var image = new FatImage(32, 3000);
        image.MakeDirectory(40, 2, true);
        image.Add(2, "PHOTOS     ", 40, 0, true, "Photos", 0x10);
        image.Add(40, "IMG     JPG", 100, 400, true);

        Assert.Empty(Scan(image));
    }

    [Fact]
    public void AFragmentedFileSkipsUsedClustersAndIsOnlyPartial()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 22, 23);
        image.Link(21, 0xFFFF);
        image.Add(0, "NOTES   TXT", 20, Text.Length, true, "notes.txt");

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Partielle, file.Chance);
        Assert.Equal(2, file.Extents.Count);
        Assert.Equal(Text, RecoveryRun.Content(file, image.Bytes));
    }

    /// <summary>Au-delà du premier cluster, l'emplacement est supposé : seuls un début et une fin conformes au format le confirment.</summary>
    [Fact]
    public void AFileOfSeveralClustersIsOnlyGoodWhenItsContentProvesIt()
    {
        var image = new FatImage(16, 6000);
        var photo = SampleFiles.Jpeg(3000, 5);
        var count = (photo.Length + 511) / 512;
        uint[] From(int first) => [.. Enumerable.Range(first, count).Select(c => (uint)c)];
        image.Write(photo, false, From(100));
        image.Add(0, "ENTIERE JPG", 100, photo.Length, true, "entière.jpg");
        // Le dernier cluster était ailleurs : la fin attendue n'y est pas.
        image.Write(photo[..((count - 1) * 512)], false, From(200)[..^1]);
        image.Write(SampleFiles.Noise(512, 3), false, (uint)(200 + count - 1));
        image.Add(0, "COUPEE  JPG", 200, photo.Length, true, "coupée.jpg");
        image.Write(SampleFiles.Noise(400, 4), false, 300);
        image.Add(0, "PETIT   TXT", 300, 400, true, "petit.txt");

        Assert.Equal(
            [("entière.jpg", RecoveryChance.Bonne), ("coupée.jpg", RecoveryChance.Partielle), ("petit.txt", RecoveryChance.Bonne)],
            Scan(image).Select(f => (f.Name, f.Chance)));
    }

    [Theory]
    [InlineData(4, 200)]
    [InlineData(63, 255)]
    public void AVeryLongPathKeepsItsLastFolders(int depth, int letters)
    {
        var folder = CardFolder.Root;
        for (var i = 0; i < depth; i++)
        {
            folder = folder.Child($"{i:00}".PadRight(letters, 'x'));
        }

        var path = folder.Child("Vacances").Compose();

        Assert.InRange(path.Length, 1, CardFolder.MaxPath);
        Assert.EndsWith(@"x\Vacances", path, StringComparison.Ordinal);
        Assert.Equal(depth == 63, path.StartsWith("…\\", StringComparison.Ordinal));
    }

    [Fact]
    public void AReusedFirstClusterMeansTheFileIsLost()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 21, 22);
        image.Link(20, 0xFFFF);
        image.Add(0, "NOTES   TXT", 20, Text.Length, true, "notes.txt");

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Perdu, file.Chance);
        Assert.Empty(file.Extents);
    }

    [Fact]
    public void AnErasedFileIsLost()
    {
        var image = new FatImage(16, 6000);
        image.Add(0, "NOTES   TXT", 20, Text.Length, true, "notes.txt");

        Assert.Equal(RecoveryChance.Perdu, Assert.Single(Scan(image)).Chance);
    }

    /// <summary>Windows efface les 16 bits hauts du premier cluster : le contenu ou l'entrée « . » disent où il était.</summary>
    [Fact]
    public void ATruncatedFirstClusterIsFoundByItsContentAndNeverInvented()
    {
        var image = new FatImage(32, 140_000);
        var photo = SampleFiles.Jpeg(3000, 5);
        uint[] clusters = [.. Enumerable.Range(65536 + 700, (photo.Length + 511) / 512).Select(c => (uint)c)];
        image.Write(photo, false, clusters);
        image.Add(2, "PHOTO   JPG", clusters[0], photo.Length, true, "photo.jpg", highLost: true);
        image.MakeDirectory(65536 + 900, 2, false);
        image.Add(2, "DOSSIER    ", 65536 + 900, 0, true, "Dossier", 0x10, highLost: true);
        image.Write(Text, false, 65536 + 901, 65536 + 902, 65536 + 903);
        image.Add(65536 + 900, "NOTES   TXT", 65536 + 901, Text.Length, true, "notes.txt");
        image.Write(Text, false, 800, 801, 802);
        image.Add(2, "DOUTE   TXT", 800, Text.Length, true, "doute.txt");
        image.Add(2, "ABSENT  JPG", 65536 + 5000, 900, true, "absent.jpg", highLost: true);

        var files = Scan(image);

        var found = Assert.Single(files, f => f.Name == "photo.jpg");
        Assert.Equal(RecoveryChance.Partielle, found.Chance);
        Assert.Equal(photo, RecoveryRun.Content(found, image.Bytes));
        var inside = Assert.Single(files, f => f.Folder == "Dossier");
        Assert.Equal(RecoveryChance.Partielle, inside.Chance);
        Assert.Equal(Text, RecoveryRun.Content(inside, image.Bytes));
        Assert.Equal(RecoveryChance.Partielle, Assert.Single(files, f => f.Name == "doute.txt").Chance);
        Assert.Equal(RecoveryChance.Perdu, Assert.Single(files, f => f.Name == "absent.jpg").Chance);
    }

    [Fact]
    public void LoopsAndFalseSizesAreHarmless()
    {
        var image = new FatImage(32, 3000);
        // Racine en boucle, dossier qui se contient lui-même.
        image.Link(2, 30);
        image.Link(30, 2);
        image.MakeDirectory(40, 2, true);
        image.Link(40, 40);
        image.Add(2, "BOUCLE     ", 40, 0, false, null, 0x10);
        image.Add(40, "ENCORE     ", 40, 0, false, null, 0x10);
        image.Add(40, "ENORME  BIN", 60, -1, true);
        image.Add(40, "TROP    BIN", 60, 2990 * 512, true);
        image.Add(40, "AILLEURSBIN", 0x0FFFFFF0, 100, true);
        image.Add(40, "VIDE    BIN", 0, 0, true);

        // Pleins à ras bord : aucun des deux dossiers en boucle n'a de fin.
        foreach (var cluster in (uint[])[2, 40])
        {
            for (var i = 0; i < 16; i++)
            {
                var entry = image.Bytes.AsSpan(image.Offset(cluster) + (i * 32), 32);
                if (entry[0] == 0)
                {
                    "PLEIN   TXT "u8.CopyTo(entry);
                }
            }
        }

        var files = Scan(image);

        Assert.Equal(["_ILLEURS.BIN", "_ROP.BIN"], files.Select(f => f.Name).Order());
        Assert.All(files, f => Assert.Equal(RecoveryChance.Perdu, f.Chance));
    }

    [Fact]
    public void DangerousNamesAreNeutralised()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 21, 22);
        image.Add(0, "A       TXT", 20, 100, true, @"a\..\..\evil.txt");
        image.Add(0, "AUX     TXT", 21, 100, true, "aux.txt");
        image.Add(0, "B       TXT", 22, 100, true, "b\u202Etxt.exe");

        Assert.Equal(["a_.._.._evil.txt", "_aux.txt", "b_txt.exe"], Scan(image).Select(f => f.Name));
    }

    [Fact]
    public void AnUnreadableSectorDoesNotStopTheSearch()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 21, 22);
        for (var i = 0; i < 32; i++)
        {
            image.Add(0, $"F{i:0000000}TXT", 20, 100, true);
        }

        var root = image.Offset(0) / 512;

        // Un secteur de la racine, puis un secteur de la table dont la seconde copie prend le relais.
        Assert.Equal(16, Scan(image, root).Count);
        Assert.All(Scan(image, FatImage.TableOffset / 512), f => Assert.Equal(RecoveryChance.Bonne, f.Chance));
    }

    [Fact]
    public void TheSearchStopsWhenAsked()
    {
        var image = new FatImage(16, 6000);
        image.Write(Text, false, 20, 21, 22);
        for (var i = 0; i < 10; i++)
        {
            image.Add(0, $"F{i:0000000}TXT", 20, 100, true);
        }

        using var volume = new MemoryVolume(image.Bytes);
        var count = 0;
        new FatScanner().Scan(volume, _ => ++count < 3, new ProgressLog(), CancellationToken.None);
        Assert.Equal(3, count);

        using var cancelled = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            new FatScanner().Scan(volume, _ => { cancelled.Cancel(); return true; }, new ProgressLog(), cancelled.Token));
    }
}
