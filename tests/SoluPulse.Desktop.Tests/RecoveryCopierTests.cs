using System.Runtime.CompilerServices;
using Google.Protobuf;
using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Tests;

/// <summary>De vraies copies dans un dossier temporaire, avec un faux support.</summary>
public sealed class RecoveryCopierTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("solupulse-copie-").FullName;
    private readonly Dictionary<int, Func<IEnumerable<DeletedFileChunk>>> _contents = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static DeletedFileChunk Chunk(int size, bool damaged = false) => new() { Data = ByteString.CopyFrom(new byte[size]), Damaged = damaged };

    private async IAsyncEnumerable<DeletedFileChunk> Read(int index, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        foreach (var chunk in _contents.TryGetValue(index, out var content) ? content() : [Chunk(10)])
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return chunk;
        }
    }

    private RecoveryCopier Copier(Func<long, bool>? accepts = null) => new(Read, accepts ?? (_ => true));

    private static RecoveryItem Item(int index, string name, string folder = "", long size = 10, DateTimeOffset? date = null) => new(index, name, folder, size, date);

    private string[] Files() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f)).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task FilesAreWrittenInTheirOriginalFoldersWithTheirDate()
    {
        var date = new DateTimeOffset(2024, 7, 14, 9, 30, 0, TimeSpan.Zero);

        var report = await Copier().RunAsync([Item(0, "a.jpg", @"DCIM\100CANON", date: date), Item(1, "b.txt")], _root, CancellationToken.None);

        Assert.Equal([@"b.txt", @"DCIM\100CANON\a.jpg"], Files().Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(date.UtcDateTime, File.GetLastWriteTimeUtc(Path.Combine(_root, "DCIM", "100CANON", "a.jpg")));
        Assert.True(report.IsComplete);
        Assert.Equal("Copie terminée", report.Title);
    }

    [Fact]
    public async Task SameNamesNeverOverwriteEachOther()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "photo.jpg"), "déjà là");

        var report = await Copier().RunAsync([Item(0, "photo.jpg"), Item(1, "PHOTO.JPG"), Item(2, "photo.jpg")], _root, CancellationToken.None);

        Assert.Equal(3, report.Copied);
        Assert.Equal(["PHOTO (3).JPG", "photo (2).jpg", "photo (4).jpg", "photo.jpg"], Files());
        Assert.Equal("déjà là", await File.ReadAllTextAsync(Path.Combine(_root, "photo.jpg")));
    }

    [Fact]
    public async Task AFileAndAFolderWithTheSameNameLiveSideBySide()
    {
        var report = await Copier().RunAsync([Item(0, "archives"), Item(1, "a.txt", "archives"), Item(2, "b.txt", "archives"), Item(3, "archives (2)")], _root, CancellationToken.None);

        Assert.Equal(4, report.Copied);
        Assert.Equal(["archives", "archives (2) (2)", @"archives (2)\a.txt", @"archives (2)\b.txt"], Files());
    }

    [Fact]
    public async Task HostileNamesStayInTheFolder()
    {
        var report = await Copier().RunAsync([Item(0, @"..\..\evil.exe", @"..\..\..\Windows"), Item(1, "NUL", @"C:\"), Item(2, "a:b")], _root, CancellationToken.None);

        Assert.Equal(3, report.Copied);
        Assert.Equal([@"Windows\.._.._evil.exe", "_NUL", "a_b"], Files());
    }

    [Fact]
    public async Task AnIncompleteFileIsRemovedAndReported()
    {
        _contents[0] = () => [Chunk(4)];
        _contents[1] = () => [Chunk(10), Chunk(10)];
        _contents[2] = () => [];

        var report = await Copier().RunAsync([Item(0, "court"), Item(1, "long"), Item(2, "vide", size: 0), Item(3, "bon")], _root, CancellationToken.None);

        Assert.Equal(["bon", "vide"], Files());
        Assert.Equal((2, 2), (report.Copied, report.Failed));
        Assert.Equal("Copie terminée, mais des fichiers manquent", report.Title);
        Assert.False(report.IsComplete);
    }

    [Fact]
    public async Task UnreadableSectorsAreReportedAsDamaged()
    {
        _contents[0] = () => [Chunk(5), Chunk(3, damaged: true), Chunk(2)];

        var report = await Copier().RunAsync([Item(0, "abîmé.jpg")], _root, CancellationToken.None);

        Assert.Equal((0, 1), (report.Copied, report.Damaged));
        Assert.Equal("Copie terminée, avec des fichiers abîmés", report.Title);
        Assert.False(report.IsComplete);
        Assert.Single(Files());
    }

    [Fact]
    public async Task StoppingRemovesTheCurrentFileAndCopiesNothingMore()
    {
        using var stop = new CancellationTokenSource();
        _contents[1] = () => [Chunk(5), Stop(), Chunk(5)];
        DeletedFileChunk Stop()
        {
            stop.Cancel();
            return Chunk(0);
        }

        var report = await Copier().RunAsync([Item(0, "a"), Item(1, "b"), Item(2, "c")], _root, stop.Token);

        Assert.Equal(["a"], Files());
        Assert.True(report.Stopped);
        Assert.Equal((1, 2, 0), (report.Copied, report.NotCopied, report.Failed));
        Assert.Equal("Copie arrêtée avant la fin", report.Title);
    }

    [Fact]
    public async Task ARemovedDriveInterruptsTheCopy()
    {
        _contents[1] = () => Broken(StatusCode.FailedPrecondition, "Le support a été débranché pendant la lecture.");

        var report = await Copier().RunAsync([Item(0, "a"), Item(1, "b"), Item(2, "c")], _root, CancellationToken.None);

        Assert.Equal(["a"], Files());
        Assert.Equal("Copie interrompue", report.Title);
        Assert.Equal("Le support a été débranché pendant la lecture.", report.Interruption);
        Assert.Equal((1, 2), (report.Copied, report.NotCopied));
        var text = RecoveryViewModel.Describe(report, resultsKept: true);
        Assert.StartsWith("Le support a été débranché", text, StringComparison.Ordinal);
        Assert.Contains("cliquez sur « Réessayer »", text, StringComparison.Ordinal);
        Assert.Contains("relancez la recherche", RecoveryViewModel.Describe(report, resultsKept: false), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AForgottenSearchCannotBeRetried()
    {
        _contents[0] = () => Broken(StatusCode.NotFound, "Cette recherche n'est plus disponible. Relancez-la.");

        var report = await Copier().RunAsync([Item(0, "a"), Item(1, "b")], _root, CancellationToken.None);

        Assert.True(report.ResultsLost);
        Assert.DoesNotContain("Réessayer", RecoveryViewModel.Describe(report, resultsKept: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APartialFileIsNeverCountedAsGood()
    {
        _contents[2] = () => [Chunk(10, damaged: true)];

        var report = await Copier().RunAsync([Item(0, "bonne"), Item(1, "partielle") with { Partial = true }], _root, CancellationToken.None);
        Assert.Equal((1, 1, 0), (report.Copied, report.ToCheck, report.Damaged));
        Assert.Equal("Copie terminée, avec des fichiers à vérifier", report.Title);
        Assert.False(report.IsComplete);
        Assert.Contains("remplacée", report.Outcomes[1].Reason, StringComparison.Ordinal);
        Assert.Contains("À vérifier", RecoveryViewModel.Describe(report, resultsKept: true), StringComparison.Ordinal);

        // Des parties illisibles : c'est pire, et c'est ce qui est dit.
        report = await Copier().RunAsync([Item(2, "abîmé") with { Partial = true }], _root, CancellationToken.None);
        Assert.Equal((0, 1), (report.ToCheck, report.Damaged));
    }

    [Theory]
    [InlineData(0x80070070, false)]
    [InlineData(0x80070027, false)]
    [InlineData(0x80070070, true)]
    public async Task AFullDiskInterruptsTheCopyAndLeavesNoPartialFile(uint code, bool whenClosing)
    {
        var copier = new RecoveryCopier(Read, _ => true)
        {
            Create = path => path.EndsWith("b.partiel", StringComparison.Ordinal)
                ? new FullDisk(path, unchecked((int)code), whenClosing)
                : new FileStream(path, FileMode.CreateNew, FileAccess.Write),
        };

        var report = await copier.RunAsync([Item(0, "a"), Item(1, "b"), Item(2, "c")], _root, CancellationToken.None);

        Assert.Equal(["a"], Files());
        Assert.Equal("Le disque de destination est plein.", report.Interruption);
        Assert.Equal("Copie interrompue", report.Title);
        Assert.Equal((1, 0, 2), (report.Copied, report.Failed, report.NotCopied));
    }

    /// <summary>Un autre programme remplace un sous-dossier de la copie par une jonction pendant qu'elle tourne.</summary>
    [Fact]
    public async Task ASubfolderReplacedByAJunctionIsRefused()
    {
        var outside = Directory.CreateTempSubdirectory("solupulse-ailleurs-");
        try
        {
            _contents[1] = () => Swap();
            IEnumerable<DeletedFileChunk> Swap()
            {
                Directory.Delete(Path.Combine(_root, "photos"), recursive: true);
                Junction(Path.Combine(_root, "photos"), outside.FullName);
                yield return Chunk(10);
            }

            var report = await Copier().RunAsync([Item(0, "a", "photos"), Item(1, "b"), Item(2, "c", "photos"), Item(3, "d", @"photos\2024")], _root, CancellationToken.None);

            Assert.Empty(outside.EnumerateFileSystemInfos());
            Assert.Equal([CopyResult.Copied, CopyResult.Copied, CopyResult.Failed, CopyResult.Failed], report.Outcomes.Select(o => o.Result));
            Assert.All(report.Outcomes.Skip(2), o => Assert.Contains("raccourci", o.Reason, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(Path.Combine(_root, "photos"));
            outside.Delete(recursive: true);
        }
    }

    /// <summary>Même quand le raccourci arrive après la vérification du dossier : c'est le fichier ouvert qui dit où il est.</summary>
    [Fact]
    public async Task AFileOpenedElsewhereIsRemoved()
    {
        var outside = Directory.CreateTempSubdirectory("solupulse-ailleurs-");
        try
        {
            var copier = new RecoveryCopier(Read, _ => true)
            {
                Create = path =>
                {
                    var folder = Path.GetDirectoryName(path)!;
                    Directory.Delete(folder);
                    Junction(folder, outside.FullName);
                    return new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                },
            };

            var report = await copier.RunAsync([Item(0, "a", "photos")], _root, CancellationToken.None);

            Assert.Equal(CopyResult.Failed, report.Outcomes[0].Result);
            Assert.Empty(outside.EnumerateFileSystemInfos());
        }
        finally
        {
            Directory.Delete(Path.Combine(_root, "photos"));
            outside.Delete(recursive: true);
        }
    }

    /// <summary>Une jonction se crée sans droits d'administrateur, contrairement à un lien symbolique.</summary>
    private static void Junction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Disque plein pendant l'écriture, ou seulement quand Windows vide son tampon à la fermeture.</summary>
    private sealed class FullDisk(string path, int code, bool whenClosing) : FileStream(path, FileMode.CreateNew, FileAccess.Write)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            whenClosing ? base.WriteAsync(buffer, cancellationToken) : throw new IOException("Espace insuffisant.", code);

        public override Task FlushAsync(CancellationToken cancellationToken) => throw new IOException("Espace insuffisant.", code);
    }

    [Fact]
    public async Task AnUnreadableFileDoesNotStopTheOthers()
    {
        _contents[0] = () => Broken(StatusCode.DataLoss, "Secteurs illisibles.");

        var report = await Copier().RunAsync([Item(0, "a"), Item(1, "b")], _root, CancellationToken.None);

        Assert.Equal(["b"], Files());
        Assert.Equal((CopyResult.Failed, "Secteurs illisibles."), (report.Outcomes[0].Result, report.Outcomes[0].Reason));
        Assert.Equal(1, report.Copied);
    }

    [Fact]
    public async Task AFileTooLargeForTheDiskIsNotEvenStarted()
    {
        var report = await Copier(size => size < 100).RunAsync([Item(0, "film.mkv", size: 100)], _root, CancellationToken.None);

        Assert.Empty(Files());
        Assert.Contains("FAT32", report.Outcomes[0].Reason, StringComparison.Ordinal);
        Assert.Equal("Aucun fichier n'a pu être copié", report.Title);
    }

    [Fact]
    public async Task ProgressCountsBytes()
    {
        var seen = new List<double>();
        RecoveryCopier? copier = null;
        _contents[1] = Look;
        IEnumerable<DeletedFileChunk> Look()
        {
            for (var i = 0; i < 2; i++)
            {
                seen.Add(copier!.Progress.Percent);
                yield return Chunk(150);
            }
        }

        copier = Copier();
        await copier.RunAsync([Item(0, "a", size: 10), Item(1, "b.mp4", size: 300), Item(2, "c", size: 90)], _root, CancellationToken.None);

        Assert.Equal([2.5, 40], seen);
        Assert.Equal(100, copier.Progress.Percent);
    }

    [Fact]
    public void ThePercentageSurvivesEmptyFiles()
    {
        Assert.Equal(0, new CopyProgress("", 0, 0, 0, 0).Percent);
        Assert.Equal(50, new CopyProgress("a", 1, 2, 0, 0).Percent);
        Assert.Equal(100, new CopyProgress("a", 1, 2, 30, 20).Percent);
    }

    [Fact]
    public void TheDatedFolderIsAlwaysNew()
    {
        var now = new DateTime(2026, 12, 23, 14, 5, 0);

        var first = RecoveryCopier.CreateFolder(_root, "Fichiers récupérés", now);
        var second = RecoveryCopier.CreateFolder(_root, "Fichiers récupérés", now);

        Assert.Equal("Fichiers récupérés 2026-12-23 14h05", Path.GetFileName(first));
        Assert.Equal("Fichiers récupérés 2026-12-23 14h05 (2)", Path.GetFileName(second));
    }

    private static IEnumerable<DeletedFileChunk> Broken(StatusCode code, string detail)
    {
        yield return Chunk(5);
        throw new RpcException(new Status(code, detail));
    }
}
