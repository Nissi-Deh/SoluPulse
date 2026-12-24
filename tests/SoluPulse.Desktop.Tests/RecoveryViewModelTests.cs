using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Tests;

/// <summary>Le parcours de la page, sans écran, face à un faux service.</summary>
public sealed class RecoveryViewModelTests
{
    private readonly FakeService _service = new();
    private int _updates;

    /// <summary>Un support branché à part : « E: » n'existe pas sur tous les PC, et peut y être le disque des essais.</summary>
    private static RecoveryDestination Source(string letter) => new(@"\Device\SupportDEssai", 0, false, "", 0);

    private Func<string, RecoveryDestination> _readSource = Source;

    private RecoveryViewModel Page() => new(_service, () => _updates++) { ReadSource = _readSource };

    private async Task<RecoveryViewModel> ResultsAsync()
    {
        var page = Page();
        await page.RefreshAsync();
        await page.QuickScanCommand.ExecuteAsync(null);
        Assert.Equal(RecoveryStage.Pick, page.Stage);
        return page;
    }

    [Fact]
    public async Task TheOnlyExternalDriveIsChosenAndTheWindowsDiskComesLast()
    {
        var page = Page();
        await page.RefreshAsync();

        Assert.Equal("E:", page.SelectedSource?.Letter);
        Assert.Equal("C:", page.Sources[^1].Letter);
        Assert.Contains("rarement possible", page.Sources[^1].Warning, StringComparison.Ordinal);
        Assert.Equal("", page.SelectedSource!.Warning);
    }

    [Fact]
    public async Task ALockedDriveCannotBeSearched()
    {
        _service.Volumes[1].Locked = true;
        var page = Page();
        await page.RefreshAsync();

        Assert.True(page.SelectedSource!.Locked);
        Assert.False(page.QuickScanCommand.CanExecute(null));
        Assert.False(page.DeepScanCommand.CanExecute(null));
    }

    [Fact]
    public async Task TheDisksPageOpensOnItsDrive()
    {
        var page = Page();
        page.Open("C:");
        await page.RefreshAsync();
        Assert.Equal("C:", page.SelectedSource?.Letter);

        page.Open("Z:");
        await page.RefreshAsync();
        Assert.Null(page.SelectedSource);
        Assert.Contains("Z:", page.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TicksSurviveAFilter()
    {
        var page = await ResultsAsync();
        page.Toggle(page.Rows![0]);
        page.Toggle(page.Rows[700]);

        page.Category = page.Categories.Single(c => c.Id == "videos");
        Assert.Equal(400, page.Rows.Count);
        Assert.False(page.Rows[0].Ticked);
        page.Category = page.Categories[0];

        Assert.True(page.Rows[0].Ticked);
        Assert.True(page.Rows[700].Ticked);
        Assert.False(page.Rows[1].Ticked);
        Assert.Equal("2 fichiers cochés · 2 Ko", page.TicksText);
    }

    [Fact]
    public async Task TickAllCoversEveryPageOfTheFilterAndOnlyThem()
    {
        var page = await ResultsAsync();
        page.Category = page.Categories.Single(c => c.Id == "photos");
        await page.TickAllCommand.ExecuteAsync(null);

        Assert.StartsWith("800 fichiers cochés", page.TicksText, StringComparison.Ordinal);
        Assert.All(_service.Limits, limit => Assert.InRange(limit, 1, 500));

        page.UntickAllCommand.Execute(null);
        Assert.False(page.HasTicks);
        Assert.False(page.Rows![0].Ticked);
        Assert.False(page.CopyCommand.CanExecute(null));
    }

    [Fact]
    public async Task ALostFileCannotBeTicked()
    {
        _service.Lost = true;
        var page = await ResultsAsync();
        page.Toggle(page.Rows![0]);
        await page.TickAllCommand.ExecuteAsync(null);

        Assert.Equal("Perdu", page.Rows[0].Chance);
        Assert.False(page.HasTicks);
    }

    [Fact]
    public async Task OnlyAFewPagesStayInMemory()
    {
        _service.Total = 200_000;
        var page = await ResultsAsync();
        Assert.Single(_service.Limits);

        for (var i = 0; i < 200_000; i += 10_000)
        {
            Assert.True(page.Rows![i].IsLoaded);
            Assert.Equal(i, page.Rows.IndexOf(page.Rows[i]));
        }

        Assert.InRange(_service.Limits.Count, 15, 21);
    }

    [Fact]
    public async Task LeavingThePageClosesTheSearchAndSaysSo()
    {
        var page = await ResultsAsync();
        page.Toggle(page.Rows![0]);
        page.Leave();

        Assert.Equal(["s1"], _service.Closed);
        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.False(page.HasTicks);
        await page.RefreshAsync();
        Assert.Contains("vous avez changé de page", page.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeavingStopsARunningSearch()
    {
        _service.State = RecoveryScanState.EnCours;
        var page = Page();
        await page.RefreshAsync();
        var scan = page.QuickScanCommand.ExecuteAsync(null);
        Assert.Equal(RecoveryStage.Searching, page.Stage);

        page.Leave();
        await scan;

        Assert.Equal(["s1"], _service.Closed);
        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.Contains("a été arrêtée", page.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyGoesOnWhenThePageIsLeftAndClosesTheSearchAtItsEnd(bool comesBack)
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-depart-");
        try
        {
            var page = await ResultsAsync();
            page.Toggle(page.Rows![0]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            _service.Hold = new TaskCompletionSource();
            var copy = page.CopyCommand.ExecuteAsync(null);
            await _service.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

            page.Leave();
            Assert.Empty(_service.Closed);
            if (comesBack)
            {
                await page.RefreshAsync();
            }

            _service.Hold.SetResult();
            await copy;

            Assert.Equal(RecoveryStage.Done, page.Stage);
            Assert.Equal("Copie terminée", page.DoneTitle);
            Assert.Equal(comesBack, page.CanPickMore);
            Assert.Equal(comesBack ? [] : ["s1"], _service.Closed);
            Assert.Single(folder.EnumerateFiles("fichier 0", SearchOption.AllDirectories));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ASearchKeptByTheServiceIsResumed()
    {
        _service.Kept = new RecoveryScanInfo { Id = "garde", Letter = "C:", State = RecoveryScanState.Terminee, Found = 1200 };
        var page = Page();
        await page.RefreshAsync();

        Assert.Equal(RecoveryStage.Pick, page.Stage);
        Assert.Equal(1200, page.Rows!.Count);
        Assert.Equal("C:", page.SelectedSource?.Letter);
        Assert.Contains("dernière recherche sur C:", page.Message, StringComparison.Ordinal);
        page.Leave();
        Assert.Equal(["garde"], _service.Closed);
    }

    [Theory]
    [InlineData(true, "Recherche approfondie sur E:")]
    [InlineData(false, "Recherche rapide sur E:")]
    public async Task AResumedSearchKeepsItsName(bool deep, string title)
    {
        _service.Kept = new RecoveryScanInfo { Id = "garde", Letter = "E:", State = RecoveryScanState.Terminee, Found = 1200, Deep = deep };
        var page = Page();
        await page.RefreshAsync();

        Assert.Equal(title, page.ScanTitle);
        Assert.Equal(deep, page.Deep);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedResultsAreKeptUntilThePageOrTheApplicationIsLeft(bool shutdown)
    {
        var page = new RecoveryViewModel(_service, () => { }) { ReadSource = Source, KeepEvery = TimeSpan.FromMilliseconds(20) };
        await page.RefreshAsync();
        await page.QuickScanCommand.ExecuteAsync(null);
        await WaitAsync(() => _service.Kepts >= 3);

        if (shutdown)
        {
            page.Shutdown();
        }
        else
        {
            page.Leave();
        }

        await Task.Delay(100); // Une demande déjà partie peut encore être comptée.
        var kept = _service.Kepts;
        await Task.Delay(300);
        Assert.Equal(kept, _service.Kepts);
        Assert.Equal(["s1"], _service.Closed);
    }

    [Fact]
    public async Task ResultsLostByTheServiceAreAnnounced()
    {
        var page = new RecoveryViewModel(_service, () => { }) { ReadSource = Source, KeepEvery = TimeSpan.FromMilliseconds(20) };
        await page.RefreshAsync();
        await page.QuickScanCommand.ExecuteAsync(null);

        _service.KeepFailure = StatusCode.Unavailable; // Passager : rien ne change.
        var kept = _service.Kepts;
        await WaitAsync(() => _service.Kepts >= kept + 3);
        Assert.Equal(RecoveryStage.Pick, page.Stage);

        _service.KeepFailure = StatusCode.NotFound;
        await WaitAsync(() => page.Error is not null);
        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.Contains("Relancez la recherche", page.Error, StringComparison.Ordinal);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }

    [Fact]
    public async Task AFileWithoutContentDoesNotStopTheCopy()
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-perte-");
        try
        {
            var page = await ResultsAsync();
            page.Toggle(page.Rows![0]);
            page.Toggle(page.Rows[1]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            _service.LostIndex = 0;
            await page.CopyCommand.ExecuteAsync(null);

            Assert.Equal(RecoveryStage.Done, page.Stage);
            Assert.Equal("Le contenu de ce fichier n'est plus récupérable.", Assert.Single(page.Problems).Reason);
            Assert.Single(folder.EnumerateFiles("fichier 1", SearchOption.AllDirectories));
            Assert.Empty(folder.EnumerateFiles("fichier 0*", SearchOption.AllDirectories));
            Assert.True(page.HasTicks); // Le raté reste coché.
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AFailedSearchKeptByTheServiceIsForgotten()
    {
        _service.Kept = new RecoveryScanInfo { Id = "garde", Letter = "E:", State = RecoveryScanState.Echouee };
        var page = Page();
        await page.RefreshAsync();

        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.Null(page.Error);
        Assert.Equal(["garde"], _service.Closed);
    }

    [Fact]
    public async Task ATruncatedListIsAnnounced()
    {
        _service.ScanMessage = "Limite de 200 000 fichiers atteinte : les suivants ne sont pas montrés.";
        var page = await ResultsAsync();
        Assert.Equal(_service.ScanMessage, page.Message);
    }

    [Fact]
    public async Task ClosingTheApplicationClosesTheSearch()
    {
        var page = await ResultsAsync();
        page.Shutdown();
        Assert.Equal(["s1"], _service.Closed);
    }

    [Fact]
    public async Task AnEmptyResultSuggestsWhatToDoNext()
    {
        _service.Total = 0;
        var page = await ResultsAsync();
        Assert.True(page.CanRetryDeep);
        Assert.False(page.HasRows);

        await page.RetryDeepCommand.ExecuteAsync(null);
        Assert.False(page.CanRetryDeep);
        Assert.Contains("professionnel", page.EmptyText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(StatusCode.Unimplemented, true)]
    [InlineData(StatusCode.PermissionDenied, false)]
    public async Task AnOldServiceOrAMissingRightIsExplained(StatusCode code, bool update)
    {
        _service.Failure = code;
        var page = Page();
        await page.RefreshAsync();

        Assert.False(page.IsUsable);
        Assert.Equal(update, page.NeedsUpdate);
        Assert.Null(page.Error);

        _service.Failure = null;
        await page.RefreshAsync();
        Assert.True(page.IsUsable);
    }

    [Fact]
    public async Task AFailedSearchGoesBackToTheFirstStepWithItsReason()
    {
        _service.State = RecoveryScanState.Echouee;
        _service.ScanMessage = "Le support a été débranché.";
        var page = Page();
        await page.RefreshAsync();
        await page.QuickScanCommand.ExecuteAsync(null);

        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.Equal("Le support a été débranché.", page.Error);
        Assert.Equal(["s1"], _service.Closed);
    }

    [Fact]
    public async Task AForgottenSearchMustBeStartedAgain()
    {
        var page = await ResultsAsync();
        _service.ListFailure = StatusCode.NotFound;
        page.Category = page.Categories[1];

        Assert.Equal(RecoveryStage.Choose, page.Stage);
        Assert.Contains("Relancez la recherche", page.Error, StringComparison.Ordinal);
        Assert.False(page.HasTicks);
    }

    [Fact]
    public async Task CopyingToTheSameVolumeIsRefusedAndWritesNothing()
    {
        // Le support examiné porte la lettre du disque des fichiers temporaires, et Windows dit où il est vraiment.
        _readSource = RecoveryDestination.ReadSource;
        var folder = Directory.CreateTempSubdirectory("solupulse-refus-");
        try
        {
            _service.Volumes[1].Letter = Path.GetPathRoot(folder.FullName)![..2];
            var page = await ResultsAsync();
            page.Toggle(page.Rows![0]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            await page.CopyCommand.ExecuteAsync(null);

            Assert.Equal(RecoveryStage.Pick, page.Stage);
            Assert.Contains("y écrire les effacerait", page.Error, StringComparison.Ordinal);
            Assert.Empty(folder.EnumerateFileSystemInfos());
            Assert.True(page.HasTicks);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AShareThatCannotBeLocatedMustBeConfirmed()
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-partage-");
        try
        {
            var page = new RecoveryViewModel(_service, () => { }) { ReadSource = Source, ReadDestination = _ => new RecoveryDestination(@"\Device\Mup", 0, true, "NTFS", long.MaxValue) };
            _service.Volumes[1].Letter = Path.GetPathRoot(folder.FullName)![..2];
            await page.RefreshAsync();
            await page.QuickScanCommand.ExecuteAsync(null);
            page.Toggle(page.Rows![0]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            await page.CopyCommand.ExecuteAsync(null);

            Assert.True(page.HasShareQuestion);
            Assert.Equal(RecoveryStage.Pick, page.Stage);
            Assert.Empty(folder.EnumerateFileSystemInfos());

            await page.AcceptShareCommand.ExecuteAsync(null);
            Assert.False(page.HasShareQuestion);
            Assert.Equal("Copie terminée", page.DoneTitle);
            Assert.Single(folder.EnumerateFiles("*", SearchOption.AllDirectories));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AnUnpluggedDriveCanBeRetried()
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-debranche-");
        try
        {
            var page = await ResultsAsync();
            page.Toggle(page.Rows![0]);
            page.Toggle(page.Rows[2]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            _service.UnpluggedAt = 2;
            await page.CopyCommand.ExecuteAsync(null);

            Assert.Equal("Copie interrompue", page.DoneTitle);
            Assert.StartsWith("Le support a été débranché", page.DoneText, StringComparison.Ordinal);
            Assert.True(page.CanRetry);

            _service.UnpluggedAt = null; // Rebranché.
            await page.RetryCopyCommand.ExecuteAsync(null);
            Assert.Equal("Copie terminée", page.DoneTitle);
            Assert.False(page.CanRetry);
            Assert.False(page.HasTicks);
            Assert.Equal(["fichier 0", "fichier 2"], folder.EnumerateFiles("*", SearchOption.AllDirectories).Select(f => f.Name).Order(StringComparer.Ordinal));

            _service.UnpluggedAt = 3;
            page.PickMoreCommand.Execute(null);
            page.Toggle(page.Rows[3]);
            await page.CopyCommand.ExecuteAsync(null);
            Assert.True(page.CanRetry);
            page.Leave();
            Assert.False(page.CanRetry);
            Assert.Contains("relancez la recherche", page.DoneText, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task APartialFileStaysInDoubtUntilTheReport()
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-partielle-");
        try
        {
            _service.Partial = true;
            var page = await ResultsAsync();
            page.Toggle(page.Rows![0]);
            page.PickFolder = () => Task.FromResult<string?>(folder.FullName);
            await page.CopyCommand.ExecuteAsync(null);

            Assert.Equal("Copie terminée, avec des fichiers à vérifier", page.DoneTitle);
            Assert.Equal(Palette.AttentionBrush, page.DoneBrush);
            Assert.Equal(["Copiés 0", "À vérifier 1", "Abîmés 0", "Échoués 0"], page.Counts.Select(c => $"{c.Label} {c.Count}"));
            Assert.Equal("fichier 0", Assert.Single(page.Problems).Name);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilesStillPresentAreAnnounced(bool possible)
    {
        _service.MayIncludeExisting = possible;
        var page = await ResultsAsync();
        Assert.Equal(possible, page.ExistingText.Contains("encore présents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheWindowsDiskIsNeverSaidToBeUntouched()
    {
        var page = Page();
        await page.RefreshAsync();
        Assert.Contains("n'y écrit rien", page.ScanFacts, StringComparison.Ordinal);

        page.SelectedSource = page.Sources.Single(s => s.IsWindows);
        Assert.Contains("Windows continue d'écrire", page.ScanFacts, StringComparison.Ordinal);
        _service.State = RecoveryScanState.EnCours;
        var scan = page.QuickScanCommand.ExecuteAsync(null);
        page.Leave();
        await scan;
        Assert.Contains("Windows continue d'écrire", page.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingTheFolderWindowChangesNothing()
    {
        var page = await ResultsAsync();
        page.Toggle(page.Rows![0]);
        page.PickFolder = () => Task.FromResult<string?>(null);
        await page.CopyCommand.ExecuteAsync(null);

        Assert.Equal(RecoveryStage.Pick, page.Stage);
        Assert.Null(page.Error);
    }

    private sealed class FakeService : AgentService.AgentServiceClient
    {
        private int _scans;

        public List<RecoveryVolume> Volumes { get; } =
        [
            new() { Letter = "C:", Label = "Windows", FileSystem = "NTFS", Size = 500_000_000_000, Ssd = true, System = true, Fingerprint = "c" },
            new() { Letter = "E:", Label = "PHOTOS", FileSystem = "exFAT", Size = 64_000_000_000, External = true, Fingerprint = "e" },
        ];

        public int Total { get; set; } = 1200;

        public bool Lost { get; set; }

        public bool Partial { get; set; }

        public bool MayIncludeExisting { get; set; }

        /// <summary>Fichier à la lecture duquel le support est débranché.</summary>
        public int? UnpluggedAt { get; set; }

        public StatusCode? Failure { get; set; }

        public StatusCode? ListFailure { get; set; }

        public RecoveryScanState State { get; set; } = RecoveryScanState.Terminee;

        public string ScanMessage { get; set; } = "";

        /// <summary>Recherche que le service a gardée d'une application précédente.</summary>
        public RecoveryScanInfo? Kept { get; set; }

        /// <summary>Retient la lecture d'un fichier jusqu'à ce que l'essai la libère.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource Reading { get; } = new();

        public List<string> Closed { get; } = [];

        /// <summary>Demandes de l'état d'une recherche connue.</summary>
        public int Kepts { get; private set; }

        public StatusCode? KeepFailure { get; set; }

        /// <summary>Fichier dont le contenu est perdu.</summary>
        public int? LostIndex { get; set; }

        public List<int> Limits { get; } = [];

        public override AsyncUnaryCall<RecoveryVolumeList> ListRecoveryVolumesAsync(Empty request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            Reply(new RecoveryVolumeList { Volumes = { Volumes } }, Failure);

        public override AsyncUnaryCall<RecoveryScanInfo> StartRecoveryScanAsync(RecoveryScanRequest request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            Reply(new RecoveryScanInfo { Id = $"s{++_scans}", Letter = request.Letter, State = State, Percent = 100, Found = Total, Message = ScanMessage, MayIncludeExisting = MayIncludeExisting });

        public override AsyncUnaryCall<RecoveryScanInfo> GetRecoveryScanAsync(RecoveryScanId request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            if (request.Id.Length == 0)
            {
                return Reply(Kept ?? new RecoveryScanInfo(), Kept is null ? StatusCode.NotFound : null);
            }

            Kepts++;
            return Reply(new RecoveryScanInfo { Id = request.Id, State = State, Found = Total }, KeepFailure);
        }

        public override AsyncServerStreamingCall<DeletedFileChunk> ReadDeletedFile(DeletedFileRequest request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            new(new Content(this, request.Index == LostIndex, request.Index == UnpluggedAt), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

        public override AsyncUnaryCall<Empty> CloseRecoveryScanAsync(RecoveryScanId request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Closed.Add(request.Id);
            return Reply(new Empty());
        }

        /// <summary>Un fichier sur trois est une vidéo, les autres sont des photos.</summary>
        public override AsyncUnaryCall<DeletedFileList> ListDeletedFilesAsync(DeletedFilesRequest request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Limits.Add(request.Limit);
            var found = Enumerable.Range(0, Total)
                .Where(i => request.Category.Length == 0 || request.Category == Category(i))
                .ToList();
            var list = new DeletedFileList { Total = found.Count };
            list.Files.AddRange(found.Skip(request.Offset).Take(request.Limit).Select(i => new DeletedFileInfo
            {
                Index = i,
                Name = $"fichier {i}",
                Size = 1000,
                Category = Category(i),
                Chance = Lost ? RecoveryChance.Perdu : Partial ? RecoveryChance.Partielle : RecoveryChance.Bonne,
            }));
            return Reply(list, ListFailure);
        }

        private sealed class Content(FakeService service, bool lost, bool unplugged) : IAsyncStreamReader<DeletedFileChunk>
        {
            private bool _sent;

            public DeletedFileChunk Current { get; } = new() { Data = ByteString.CopyFrom(new byte[1000]) };

            public async Task<bool> MoveNext(CancellationToken cancellationToken)
            {
                service.Reading.TrySetResult();
                if (unplugged)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "Le support a été débranché pendant la lecture."));
                }

                if (lost)
                {
                    throw new RpcException(new Status(StatusCode.DataLoss, "Le contenu de ce fichier n'est plus récupérable."));
                }

                if (service.Hold is { } hold)
                {
                    await hold.Task;
                }

                (var first, _sent) = (!_sent, true);
                return first;
            }
        }

        private static string Category(int index) => index % 3 == 1 ? "videos" : "photos";

        private static AsyncUnaryCall<T> Reply<T>(T value, StatusCode? failure = null) => new(
            failure is { } code ? Task.FromException<T>(new RpcException(new Status(code, ""))) : Task.FromResult(value),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => [],
            () => { });
    }
}
