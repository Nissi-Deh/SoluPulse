using Microsoft.Extensions.Logging;
using NSubstitute;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Recovery;
using Chance = SoluPulse.Platform.Windows.Recovery.RecoveryChance;
using DeletedFile = SoluPulse.Platform.Windows.Recovery.DeletedFile;

namespace SoluPulse.Agent.Tests;

/// <summary>Fichiers supprimés : résultats réservés au compte qui les a demandés, support vérifié, place toujours rendue.</summary>
public sealed class FileRecoveryServiceTests : IDisposable
{
    private const string SecretName = "secret-de-bob.docx";

    private readonly FakeRecoveryPlatform _platform = new();
    private readonly FakeScanner _quick = new();
    private readonly FakeScanner _content = new();
    private readonly DiskActivity _activity = new();
    private readonly ManualTime _time = new();
    private readonly RecordingLogger _logger = new();
    private readonly List<AuditEntry> _entries = [];
    private readonly IAuditLog _audit = Substitute.For<IAuditLog>();
    private readonly FileRecoveryService _service;

    public FileRecoveryServiceTests()
    {
        _audit.AppendAsync(default!, default).ReturnsForAnyArgs(call =>
        {
            _entries.Add(call.Arg<AuditEntry>());
            return Task.CompletedTask;
        });
        _service = Create();
    }

    public void Dispose() => _service.Dispose();

    private FileRecoveryService Create(int fileLimit = FileRecoveryService.MaxFiles, long memoryLimit = 192L * 1024 * 1024, TimeSpan? pause = null) =>
        new(_audit, _platform, new RecoveryScanners([_quick], _content), _activity, _time, _logger) { FileLimit = fileLimit, MemoryLimit = memoryLimit, BatchPause = pause ?? TimeSpan.FromMilliseconds(50) };

    private static DeletedFile Resident(string name, string folder = "Photos", Chance chance = Chance.Bonne, int size = 3) =>
        new(folder, name, size, null, chance, [], new byte[size]);

    private static RecoveryScanRequest Request(bool deep = false, string fingerprint = "A") =>
        new() { Letter = FakeRecoveryPlatform.Letter, Fingerprint = fingerprint, Deep = deep };

    private Task<RecoveryScanInfo> StartAsync(bool deep = false) => _service.StartAsync(Request(deep), Callers.Admin, default);

    private async Task<RecoveryScanInfo> FinishedAsync(FileRecoveryService? service = null)
    {
        for (var i = 0; i < 250; i++)
        {
            var info = (service ?? _service).Get("", Callers.Admin);
            if (info.State != RecoveryScanState.EnCours)
            {
                return info;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("La recherche est restée en cours.");
    }

    private async Task<RecoveryScanInfo> ScannedAsync(params DeletedFile[] files)
    {
        _quick.Results = files;
        await StartAsync();
        return await FinishedAsync();
    }

    private async Task<(byte[] Content, bool Damaged)> ReadAsync(string id, int index, CancellationToken cancellationToken = default)
    {
        using var content = new MemoryStream();
        var damaged = false;
        await _service.ReadAsync(new DeletedFileRequest { Id = id, Index = index }, Callers.Admin, chunk =>
        {
            Assert.InRange(chunk.Data.Length, 1, FileRecoveryService.ChunkSize);
            chunk.Data.WriteTo(content);
            damaged |= chunk.Damaged;
            return Task.CompletedTask;
        }, cancellationToken);
        return (content.ToArray(), damaged);
    }

    private async Task SweepAsync(int minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            await _service.SweepAsync();
        }
    }

    /// <summary>Une réparation peut commencer : la recherche et la copie ont rendu leur place, tout de suite ou après la courte pause.</summary>
    private void AssertDiskIsFree()
    {
        Assert.True(SpinWait.SpinUntil(_activity.TryBeginRepair, TimeSpan.FromSeconds(5)));
        _activity.EndRepair();
        Assert.All(_platform.Opened, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task FilesAreFoundListedAndGivenBack()
    {
        _platform.Data = new byte[1_000_000];
        new Random(1).NextBytes(_platform.Data);
        var info = await ScannedAsync(Resident("a.jpg"), new DeletedFile("Films", "b.mp4", 700_000, null, Chance.Partielle, [new Extent(100_000, 700_000)]));

        Assert.Equal((RecoveryScanState.Terminee, 2, 100d), (info.State, info.Found, info.Percent));
        var list = _service.Files(new DeletedFilesRequest { Id = info.Id }, Callers.Admin);
        Assert.Equal([(@"E:\Photos", "a.jpg", "photos"), (@"E:\Films", "b.mp4", "videos")], list.Files.Select(f => (f.Folder, f.Name, f.Category)));
        var (content, damaged) = await ReadAsync(info.Id, 1);
        Assert.False(damaged);
        Assert.True(content.AsSpan().SequenceEqual(_platform.Data.AsSpan(100_000, 700_000)));
        AssertDiskIsFree();
    }

    [Fact]
    public async Task AnotherAccountSeesNothingEvenWithTheIdentifier()
    {
        var info = await ScannedAsync(Resident(SecretName));

        Assert.Throws<RecoveryNotFoundException>(() => _service.Get(info.Id, Callers.OtherAdmin));
        Assert.Throws<RecoveryNotFoundException>(() => _service.Get("", Callers.OtherAdmin));
        Assert.Throws<RecoveryNotFoundException>(() => _service.Files(new DeletedFilesRequest { Id = info.Id }, Callers.OtherAdmin));
        await Assert.ThrowsAsync<RecoveryNotFoundException>(() => _service.ReadAsync(new DeletedFileRequest { Id = info.Id }, Callers.OtherAdmin, _ => Task.CompletedTask, default));
        await _service.CloseAsync(info.Id, Callers.OtherAdmin);
        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);
    }

    [Fact]
    public async Task ASecondSearchIsRefusedWhileOneRuns()
    {
        _quick.Gate.Reset();
        await StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync());
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.StartAsync(Request(), Callers.OtherAdmin, default));
        Assert.Contains("autre compte", other.Message, StringComparison.Ordinal);

        _quick.Gate.Set();
        await FinishedAsync();
        Assert.Equal(1, _quick.Scans);
    }

    [Fact]
    public async Task SimultaneousRequestsStartOnlyOneSearch()
    {
        _quick.Gate.Reset();
        var starts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            try
            {
                await StartAsync();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        })));

        Assert.Single(starts, started => started);
        _quick.Gate.Set();
        await FinishedAsync();
        Assert.Equal(1, _quick.MostAtOnce);
    }

    [Fact]
    public async Task AnotherSupportWithTheSameLetterIsRefused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.StartAsync(Request(fingerprint: "B"), Callers.Admin, default));

        Assert.Equal(0, _quick.Scans);
        Assert.Empty(_entries);
        AssertDiskIsFree();
    }

    /// <summary>L'empreinte est comparée après l'ouverture : avant, un échange de support entre les deux passerait inaperçu.</summary>
    [Fact]
    public async Task ASupportSwappedDuringTheOpeningIsRefused()
    {
        _platform.Opening = () => _platform.Fingerprint = "B";

        await Assert.ThrowsAsync<ArgumentException>(() => StartAsync());

        Assert.Equal(0, _quick.Scans);
        AssertDiskIsFree();
    }

    [Fact]
    public async Task ASupportSwappedAfterTheSearchIsNotRead()
    {
        var info = await ScannedAsync(Resident("a.jpg"));
        _platform.Identity = "B";

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(info.Id, 0));

        AssertDiskIsFree();
    }

    [Fact]
    public async Task ALockedOrMissingSupportIsRefused()
    {
        _platform.Locked = true;
        Assert.Contains("BitLocker", (await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync())).Message, StringComparison.Ordinal);

        _platform.Plugged = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync());
        AssertDiskIsFree();
    }

    [Theory]
    [InlineData("")]
    [InlineData("e:")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"E:\Users")]
    public async Task OnlyALetterIsAccepted(string letter)
    {
        _platform.Opening = () => Assert.Fail("Le support ne doit pas être ouvert.");

        await Assert.ThrowsAsync<ArgumentException>(() => _service.StartAsync(new RecoveryScanRequest { Letter = letter, Fingerprint = "A" }, Callers.Admin, default));
    }

    [Fact]
    public async Task ASearchAndARepairNeverRunTogether()
    {
        var info = await ScannedAsync(Resident("a.jpg"));
        Assert.True(_activity.TryBeginRepair());

        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(info.Id, 0));
        _activity.EndRepair();

        // Le refus n'a pas fait perdre les résultats précédents.
        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);

        _quick.Gate.Reset();
        await StartAsync();
        Assert.False(_activity.TryBeginRepair());
        _quick.Gate.Set();
        await FinishedAsync();
        AssertDiskIsFree();
    }

    [Fact]
    public async Task ClosingStopsTheSearchAndForgetsIt()
    {
        _quick.Results = [Resident("a.jpg")];
        _quick.Gate.Reset();
        var info = await StartAsync();

        await _service.CloseAsync(info.Id, Callers.Admin);

        Assert.Throws<RecoveryNotFoundException>(() => _service.Get(info.Id, Callers.Admin));
        AssertDiskIsFree();
        _quick.Gate.Set();
        await StartAsync();
        Assert.Equal(RecoveryScanState.Terminee, (await FinishedAsync()).State);
    }

    [Fact]
    public async Task ResultsAreForgottenAfterHalfAnHourWithoutRequest()
    {
        var info = await ScannedAsync(Resident("a.jpg"));

        await SweepAsync(FileRecoveryService.ExpiryMinutes);
        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);

        // Cette demande a remis le compte à zéro.
        await SweepAsync(FileRecoveryService.ExpiryMinutes);
        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);

        await SweepAsync(FileRecoveryService.ExpiryMinutes + 1);
        Assert.Throws<RecoveryNotFoundException>(() => _service.Get(info.Id, Callers.Admin));
    }

    [Fact]
    public async Task ANightOfSleepDoesNotForgetTheResults()
    {
        var info = await ScannedAsync(Resident("a.jpg"));
        await SweepAsync(5);

        // PC en veille : l'horloge avance, mais la minuterie ne passe qu'une fois au réveil.
        _time.Advance(TimeSpan.FromHours(9));
        await SweepAsync(1);

        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);
    }

    [Fact]
    public async Task ALongSearchIsNotForgottenWhileTheApplicationFollowsIt()
    {
        _quick.Gate.Reset();
        await StartAsync();
        for (var i = 0; i < 3; i++)
        {
            await SweepAsync(FileRecoveryService.ExpiryMinutes);
            Assert.Equal(RecoveryScanState.EnCours, _service.Get("", Callers.Admin).State);
        }

        _quick.Gate.Set();
        Assert.Equal(RecoveryScanState.Terminee, (await FinishedAsync()).State);
    }

    [Fact]
    public async Task ASearchThatNobodyFollowsAnymoreIsStopped()
    {
        _quick.Gate.Reset();
        var info = await StartAsync();

        await SweepAsync(FileRecoveryService.ExpiryMinutes + 1);

        Assert.Throws<RecoveryNotFoundException>(() => _service.Get(info.Id, Callers.Admin));
        AssertDiskIsFree();
    }

    [Fact]
    public async Task TheSupportStaysReservedBetweenTwoFiles()
    {
        using var service = Create(pause: TimeSpan.FromMinutes(5));
        _quick.Results = [Resident("a.jpg"), Resident("b.jpg")];
        await service.StartAsync(Request(), Callers.Admin, default);
        var info = await FinishedAsync(service);

        await service.ReadAsync(new DeletedFileRequest { Id = info.Id }, Callers.Admin, _ => Task.CompletedTask, default);

        Assert.False(_activity.TryBeginRepair());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(Request(), Callers.OtherAdmin, default));
        await service.ReadAsync(new DeletedFileRequest { Id = info.Id, Index = 1 }, Callers.Admin, _ => Task.CompletedTask, default);
        Assert.Equal(["Lancé", "Commencé"], _entries.Select(e => e.Result));

        // Fermer la page rend le support tout de suite, sans attendre la fin de la pause.
        await service.CloseAsync(info.Id, Callers.Admin);
        Assert.True(_activity.TryBeginRepair());
        Assert.StartsWith("2 fichier(s)", _entries[^1].Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSupportIsFreeShortlyAfterTheLastFile()
    {
        var info = await ScannedAsync(Resident("a.jpg"));
        await ReadAsync(info.Id, 0);

        AssertDiskIsFree();
        Assert.Equal(1, _service.Get(info.Id, Callers.Admin).Found);
    }

    [Fact]
    public async Task TwoFilesAtTheSamePlaceAreNeverBothGood()
    {
        _platform.Data = SampleData(100_000);
        DeletedFile At(string name, params Extent[] extents) => new("", name, extents.Sum(e => e.Length), null, Chance.Bonne, extents);
        var info = await ScannedAsync(
            At("seul.jpg", new Extent(0, 1000)),
            At("grand.mp4", new Extent(5000, 20_000)),
            At("dedans.jpg", new Extent(6000, 100)),
            At("bout.jpg", new Extent(40_000, 10), new Extent(24_999, 10)),
            At("voisin.jpg", new Extent(25_009, 100)));

        var files = _service.Files(new DeletedFilesRequest { Id = info.Id }, Callers.Admin).Files;

        Assert.Equal(["seul.jpg", "voisin.jpg"], files.Where(f => f.Chance == Contracts.RecoveryChance.Bonne).Select(f => f.Name));
        Assert.Equal(3, files.Count(f => f.Chance == Contracts.RecoveryChance.Partielle));
    }

    [Fact]
    public async Task AFileWithoutAnyWrittenContentIsLostWhateverTheScannerSays()
    {
        var info = await ScannedAsync(new DeletedFile("", "vide.bin", 5000, null, Chance.Bonne, [new Extent(-1, 5000)]));

        Assert.Equal(0, _service.Files(new DeletedFilesRequest { Id = info.Id }, Callers.Admin).Total);
        await Assert.ThrowsAsync<RecoveryContentException>(() => ReadAsync(info.Id, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASearchThatCannotTellExistingFilesSaysSo(bool mayExist)
    {
        var info = await ScannedAsync(Resident("a.jpg"), Resident("b.jpg") with { MayExist = mayExist });

        Assert.Equal(mayExist, info.MayIncludeExisting);
    }

    [Theory]
    [InlineData("NTFS", 1, 0)]
    [InlineData("", 0, 1)]
    public async Task ASupportThatWindowsCannotReadIsSearchedEntirely(string fileSystem, int normal, int entire)
    {
        var everything = new FakeScanner();
        using var service = new FileRecoveryService(_audit, _platform, new RecoveryScanners([_quick], _content) { UnreadableContent = everything }, _activity, _time, _logger);
        _platform.FileSystem = fileSystem;
        await service.StartAsync(Request(deep: true), Callers.Admin, default);
        await FinishedAsync(service);

        Assert.Equal((normal, entire), (_content.Scans, everything.Scans));
    }

    /// <summary>Deux supports de même taille au premier secteur illisible ne se distinguent que par ce que Windows en dit.</summary>
    [Fact]
    public async Task WithoutAReadableFirstSectorTheSupportIsRecognizedByWindows()
    {
        _platform.Identity = "";
        var info = await ScannedAsync(Resident("a.jpg"));
        Assert.Equal(3, (await ReadAsync(info.Id, 0)).Content.Length);

        _platform.Fingerprint = "B";
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(info.Id, 0));
    }

    [Fact]
    public async Task AFileReplacedSinceTheSearchIsRefusedAndTheOthersAreNot()
    {
        // Le plus petit support FAT12 possible : une table d'un secteur, puis des clusters d'un secteur à partir de 1024.
        var data = new byte[64 * 512];
        ((byte[])[0xEB, 0x3C, 0x90]).CopyTo(data, 0);
        (data[12], data[13], data[14], data[16], data[17], data[19], data[21], data[22]) = (2, 1, 1, 1, 16, 64, 0xF8, 1);
        (data[510], data[511]) = (0x55, 0xAA);
        _platform.Data = data;
        const int clusters = 1024 + 512;
        var info = await ScannedAsync(
            new DeletedFile("", "a.txt", 400, null, Chance.Bonne, [new Extent(clusters, 400)]),
            new DeletedFile("", "b.txt", 400, null, Chance.Bonne, [new Extent(clusters + 512, 400)]));
        await ReadAsync(info.Id, 0);

        // Un nouveau fichier occupe le cluster 2, celui du premier.
        data[512 + 3] = 0xFF;

        Assert.Contains("pris la place", (await Assert.ThrowsAsync<RecoveryContentException>(() => ReadAsync(info.Id, 0))).Message, StringComparison.Ordinal);
        Assert.Equal(400, (await ReadAsync(info.Id, 1)).Content.Length);
    }

    private static byte[] SampleData(int length)
    {
        var data = new byte[length];
        new Random(1).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task StoppingTheServiceStopsTheSearch()
    {
        _quick.Gate.Reset();
        await _service.StartAsync(CancellationToken.None);
        var info = await StartAsync();

        await _service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Throws<RecoveryNotFoundException>(() => _service.Get(info.Id, Callers.Admin));
        AssertDiskIsFree();
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync());
    }

    [Fact]
    public async Task ACancelledReadingStopsWithAnError()
    {
        _platform.Data = new byte[2_000_000];
        var info = await ScannedAsync(new DeletedFile("", "gros.bin", 2_000_000, null, Chance.Bonne, [new Extent(0, 2_000_000)]));
        using var source = new CancellationTokenSource();
        var chunks = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.ReadAsync(new DeletedFileRequest { Id = info.Id }, Callers.Admin, _ =>
        {
            chunks++;
            source.Cancel();
            return Task.CompletedTask;
        }, source.Token));

        Assert.Equal(1, chunks);
        AssertDiskIsFree();
    }

    [Fact]
    public async Task ClosingInterruptsAReadingWithAnError()
    {
        _platform.Data = new byte[2_000_000];
        var info = await ScannedAsync(new DeletedFile("", "gros.bin", 2_000_000, null, Chance.Bonne, [new Extent(0, 2_000_000)]));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ReadAsync(new DeletedFileRequest { Id = info.Id }, Callers.Admin, _ => _service.CloseAsync(info.Id, Callers.Admin), default));

        AssertDiskIsFree();
    }

    [Fact]
    public async Task WithoutATraceInTheAuditLogNothingIsReadNorListed()
    {
        var info = await ScannedAsync(Resident("a.jpg"));
        _audit.AppendAsync(default!, default).ReturnsForAnyArgs(Task.FromException(new IOException("disque plein")));

        await Assert.ThrowsAsync<IOException>(() => ReadAsync(info.Id, 0));
        await Assert.ThrowsAsync<IOException>(() => StartAsync());

        Assert.Equal(1, _quick.Scans);
        Assert.Equal(info.Id, _service.Get("", Callers.Admin).Id);
        AssertDiskIsFree();
    }

    [Fact]
    public async Task TheAuditLogCountsTheFilesAndNeverNamesThem()
    {
        var info = await ScannedAsync(Resident(SecretName), Resident(SecretName, "Dossier-secret"));
        await ReadAsync(info.Id, 0);
        await ReadAsync(info.Id, 1);
        Assert.True(SpinWait.SpinUntil(() => _entries.Count == 3, TimeSpan.FromSeconds(5)));

        Assert.Equal(["Lancé", "Commencé", "Terminé"], _entries.Select(e => e.Result));
        Assert.StartsWith("2 fichier(s)", _entries[^1].Details, StringComparison.Ordinal);
        Assert.All(_entries, e => Assert.Equal(Callers.Admin.UserName, e.ValidatedBy));
        Assert.DoesNotContain(_entries, e => e.ToString().Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ANameInAnErrorNeverReachesTheTechnicalLogs()
    {
        _quick.Results = [Resident(SecretName)];
        _quick.Error = new NotSupportedException(SecretName);
        await StartAsync();

        var info = await FinishedAsync();

        Assert.Equal(RecoveryScanState.Echouee, info.State);
        Assert.DoesNotContain(SecretName, info.Message, StringComparison.Ordinal);
        Assert.NotEmpty(_logger.Lines);
        Assert.DoesNotContain(_logger.Lines, l => l.Contains(SecretName, StringComparison.Ordinal));
        AssertDiskIsFree();
    }

    [Fact]
    public async Task AnUnpluggedSupportIsNamedAsSuch()
    {
        _quick.Error = new VolumeRemovedException();
        await StartAsync();

        Assert.Contains("débranché", (await FinishedAsync()).Message, StringComparison.Ordinal);
        AssertDiskIsFree();
    }

    [Fact]
    public async Task AnUnknownContentAdvisesTheDeepSearch()
    {
        _quick.Known = false;
        await StartAsync();
        var info = await FinishedAsync();
        Assert.Equal(RecoveryScanState.Echouee, info.State);
        Assert.Contains("approfondie", info.Message, StringComparison.Ordinal);

        await StartAsync(deep: true);
        Assert.Equal(RecoveryScanState.Terminee, (await FinishedAsync()).State);
        Assert.Equal((0, 1), (_quick.Scans, _content.Scans));
    }

    [Fact]
    public async Task TheNumberOfFilesIsLimited()
    {
        using var service = Create(fileLimit: 10);
        _quick.Results = Enumerable.Range(0, 1000).Select(i => Resident($"{i}.jpg"));
        await service.StartAsync(Request(), Callers.Admin, default);

        var info = await FinishedAsync(service);

        Assert.Equal((RecoveryScanState.Terminee, 10), (info.State, info.Found));
        Assert.Contains("Limite de 10 fichiers", info.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMemoryIsLimited()
    {
        using var service = Create(memoryLimit: 100_000);
        _quick.Results = Enumerable.Range(0, 1000).Select(i => Resident($"{i}.jpg", size: 1000));
        await service.StartAsync(Request(), Callers.Admin, default);

        var info = await FinishedAsync(service);

        Assert.InRange(info.Found, 1, 100);
        Assert.NotEmpty(info.Message);
    }

    [Fact]
    public async Task TheListIsFilteredAndCutInPages()
    {
        var info = await ScannedAsync(
        [
            Resident("perdu.jpg", chance: Chance.Perdu),
            .. Enumerable.Range(0, 600).Select(i => Resident($"img{i}.jpg")),
            Resident("Mer.PNG", "Vacances"), Resident("lettre.docx", "Vacances"),
        ]);
        DeletedFileList Files(string search = "", string category = "", int offset = 0, int limit = 0, bool lost = false) =>
            _service.Files(new DeletedFilesRequest { Id = info.Id, Search = search, Category = category, Offset = offset, Limit = limit, IncludeLost = lost }, Callers.Admin);

        Assert.Equal((602, 500), (Files().Total, Files(limit: 100_000).Files.Count));
        Assert.Equal(603, Files(lost: true).Total);
        Assert.Equal((602, 102), (Files(offset: 500).Total, Files(offset: 500).Files.Count));
        Assert.Equal(601, Assert.Single(Files("mer", "photos").Files).Index);
        Assert.Equal(2, Files("VACANCES").Total);
        Assert.Equal("lettre.docx", Assert.Single(Files(category: "documents").Files).Name);
        Assert.Equal(600, Files(offset: -5, limit: -5, category: "photos", search: "img").Total);
        Assert.Throws<ArgumentException>(() => Files(category: "inconnue"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task AnUnknownFileIsRefused(int index)
    {
        var info = await ScannedAsync(Resident("a.jpg"));

        await Assert.ThrowsAsync<ArgumentException>(() => ReadAsync(info.Id, index));
    }

    [Fact]
    public async Task AFileWithoutContentIsRefused()
    {
        var info = await ScannedAsync(new DeletedFile("", "chiffré.docx", 5000, null, Chance.Perdu, []));

        await Assert.ThrowsAsync<RecoveryContentException>(() => ReadAsync(info.Id, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheKindOfSearchIsKept(bool deep)
    {
        var info = await _service.StartAsync(new RecoveryScanRequest { Letter = FakeRecoveryPlatform.Letter, Fingerprint = "A", Deep = deep }, Callers.Admin, default);

        Assert.Equal(deep, info.Deep);
        Assert.Equal(deep, _service.Get("", Callers.Admin).Deep);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task OnAnSsdAnErasedFileIsLost(bool ssd, int listed)
    {
        _platform.Ssd = ssd;
        _platform.Data = new byte[100_000];
        var info = await ScannedAsync(new DeletedFile("", "a.jpg", 50_000, null, Chance.Bonne, [new Extent(0, 50_000)]));

        Assert.Equal(listed, _service.Files(new DeletedFilesRequest { Id = info.Id }, Callers.Admin).Total);
    }

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData(@"..\..\Windows\a.dll", ".._.._Windows_a.dll")]
    [InlineData("a.txt:flux", "a.txt_flux")]
    [InlineData("..", "_")]
    [InlineData("rapport.pdf. . ", "rapport.pdf")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("photo\u202Egpj.exe", "photo_gpj.exe")]
    [InlineData("a\0b\n.txt", "a_b_.txt")]
    [InlineData("été 😀.png", "été 😀.png")]
    public void ANameFromTheSupportIsMadeSafe(string name, string expected) => Assert.Equal(expected, RecoveryText.CleanName(name));

    /// <summary>Hors de la liste ci-dessus : un attribut ne peut pas contenir une moitié de caractère.</summary>
    [Fact]
    public void HalfACharacterIsReplaced() => Assert.Equal("vide_.txt", RecoveryText.CleanName("vide\uD800.txt"));

    [Fact]
    public void ALongNameKeepsItsExtension()
    {
        var name = RecoveryText.CleanName(new string('a', 400) + ".jpeg");

        Assert.Equal(RecoveryText.MaxName, name.Length);
        Assert.EndsWith("a.jpeg", name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(@"\", @"E:\")]
    [InlineData(@"Photos\Mer", @"E:\Photos\Mer")]
    [InlineData("/Photos/Mer/", @"E:\Photos\Mer")]
    [InlineData(@"..\..\Windows", @"E:\_\_\Windows")]
    [InlineData(@"C:\Windows", @"E:\C_\Windows")]
    public void AFolderFromTheSupportIsMadeSafe(string folder, string expected) => Assert.Equal(expected, RecoveryText.CleanFolder("E:", folder));

    [Fact]
    public void AVeryLongFolderIsCut() =>
        Assert.Equal(RecoveryText.MaxFolder, RecoveryText.CleanFolder("E:", string.Join('\\', Enumerable.Repeat("dossier", 1000))).Length);

    private sealed class RecordingLogger : ILogger<FileRecoveryService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{formatter(state, exception)} {exception}");
    }
}
