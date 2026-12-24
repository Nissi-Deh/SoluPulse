using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Le contenu d'un support n'est pas de confiance : aucune image abîmée ne doit lever d'exception ni bloquer.</summary>
public sealed class RecoveryFuzzTests
{
    private const int ImagesPerSeed = 500;

    private static readonly IDeletedFileScanner[] Scanners = [new NtfsScanner(), new FatScanner(), new ExFatScanner(), new SignatureScanner()];

    [Fact]
    public void ThousandsOfCorruptedImagesNeverThrow()
    {
#pragma warning disable CA5394 // Hasard reproductible : la graine est fixe.
        var random = new Random(20261223);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        int recognized = 0, files = 0;
        foreach (var (original, hot) in Originals())
        {
            for (var i = 0; i < ImagesPerSeed; i++)
            {
                var image = random.Next(8) == 0 ? original[..random.Next(original.Length)] : (byte[])original.Clone();
                for (var change = random.Next(1, 40); change > 0 && image.Length > 0; change--)
                {
                    // Surtout là où sont les structures : amorce, tables, dossiers, en-têtes.
                    // La première zone est l'amorce : rarement touchée, sinon le volume n'est plus reconnu et rien n'est essayé.
                    var (from, length) = hot[random.Next(20) == 0 ? 0 : random.Next(1, hot.Length)];
                    var at = Math.Min(image.Length - 1, random.Next(10) == 0 ? random.Next(image.Length) : from + random.Next(length));
                    image[at] = random.Next(4) switch { 0 => 0, 1 => 0xFF, 2 => (byte)(image[at] ^ (1 << random.Next(8))), _ => (byte)random.Next(256) };
                }

                var bad = random.Next(4) == 0 ? new long[] { random.Next((image.Length / 512) + 1), random.Next((image.Length / 512) + 1) } : [];
                using var volume = new MemoryVolume(image, bad);
                foreach (var scanner in Scanners)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    var known = scanner.Recognizes(volume, limit.Token);
                    recognized += scanner is not SignatureScanner && known ? 1 : 0;
                    if (!known && scanner is NtfsScanner)
                    {
                        continue;
                    }

                    var found = RecoveryRun.Scan(scanner, volume);
                    files += found.Count;
                    found.ForEach(f => DeletedFileStream.IsOverwritten(volume, f, limit.Token));
                }
            }
        }
#pragma warning restore CA5394

        // Les images restent assez saines pour que les analyseurs aient vraiment travaillé.
        Assert.True(recognized > ImagesPerSeed * 2, $"{recognized} volumes reconnus");
        Assert.True(files > ImagesPerSeed * 4, $"{files} fichiers");
    }

    private static IEnumerable<(byte[] Image, (int From, int Length)[] Hot)> Originals()
    {
        foreach (var (bits, clusters) in new[] { (12, 300), (16, 4200), (32, 300) })
        {
            var fat = new FatImage(bits, clusters);
            fat.MakeDirectory(40, fat.Root, true);
            fat.MakeDirectory(50, fat.Root, false);
            fat.Add(fat.Root, "DOSSIER    ", 40, 0, false, "Dossier", 0x10);
            fat.Add(fat.Root, "ANCIEN     ", 50, 0, true, "Ancien dossier", 0x10);
            fat.Add(40, "PHOTO   JPG", 60, 3000, true, "photo de l'été.jpg");
            fat.Add(50, "NOTES   TXT", 70, 900, true, "notes.txt");
            fat.Write(SampleFiles.Noise(3000, 1), false, 60, 61, 62, 63, 64, 65);
            fat.Write(SampleFiles.Noise(900, 2), false, 70, 71);
            yield return (fat.Bytes, [(11, 40), (FatImage.TableOffset, 300), (fat.Offset(fat.Root), 256), (fat.Offset(40), 256), (fat.Offset(50), 256)]);
        }

        var exFat = new ExFatImage(300);
        exFat.Use(40);
        exFat.Link(40, uint.MaxValue);
        exFat.Add(ExFatImage.Root, "Dossier", 40, 1024, false, false, isDirectory: true);
        exFat.Add(ExFatImage.Root, "Ancien", 50, 2048, true, true, isDirectory: true);
        exFat.Add(40, "photo.jpg", 60, 3000, true, false);
        exFat.Add(50, "film.mp4", 70, 3000, true, true);
        exFat.Write(SampleFiles.Noise(3000, 1), true, 60, 65, 62);
        exFat.Write(SampleFiles.Noise(3000, 2), false, 70, 71, 72);
        yield return (exFat.Bytes, [(80, 32), (128 * 512, 300), (exFat.Offset(2), 40), (exFat.Offset(3), 300), (exFat.Offset(40), 100), (exFat.Offset(50), 100)]);

        var ntfs = new NtfsImage();
        var root = NtfsImage.Reference(NtfsImage.RootIndex, 5);
        ntfs.Folder(30, "Photos", root, sequence: 1);
        ntfs.Deleted(40, "note.txt", NtfsImage.Reference(30, 1), NtfsImage.Content(SampleFiles.Noise(300, 1)));
        ntfs.Deleted(41, "film.mp4", root, NtfsImage.Content([(700, 2), (300, 1), (900, 3)], 6 * NtfsImage.Cluster));
        ntfs.Fill(700, 2 * NtfsImage.Cluster, 1);
        SampleFiles.Jpeg(20_000, 6).CopyTo(ntfs.Data, 1000 * NtfsImage.Cluster);
        yield return (ntfs.Data, [(0, 0x48), ((int)NtfsImage.Offset(0), 400), ((int)NtfsImage.Offset(6), 400), ((int)NtfsImage.Offset(30), 300), ((int)NtfsImage.Offset(40), 400), ((int)NtfsImage.Offset(41), 400), (100 * NtfsImage.Cluster, 256)]);

        var samples = RecoverySignatureTests.Formats().Select(row => (byte[])row[1])
            .Append(SampleFiles.Jpeg(20_000, 1)).Append(SampleFiles.Pdf(20_000, 2)).Append(SampleFiles.Docx(3, true)).ToList();
        foreach (var half in samples.Chunk(10))
        {
            var image = SampleFiles.Noise(400_000, 5);
            var hot = new List<(int, int)>();
            var at = 512;
            foreach (var sample in half)
            {
                sample.CopyTo(image, at);
                hot.Add((at, Math.Min(600, sample.Length)));
                hot.Add((at + Math.Max(0, sample.Length - 300), 300));
                at = (at + sample.Length + 1023) / 512 * 512;
            }

            yield return (image, [.. hot]);
        }
    }
}
