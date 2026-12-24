using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

public enum RecoveryStage
{
    /// <summary>Choix du support et du genre de recherche.</summary>
    Choose,
    Searching,

    /// <summary>Résultats : cocher les fichiers à copier.</summary>
    Pick,
    Copying,

    /// <summary>Bilan de la copie.</summary>
    Done,
}

/// <summary>
/// Page « Fichiers supprimés » : le service lit le support et trouve ce qui a été effacé ; l'application écrit les
/// copies, avec les droits de l'utilisateur, sur un autre volume.
/// </summary>
/// <param name="openUpdates">Ouvre la page des mises à jour, quand le service est trop ancien.</param>
public sealed partial class RecoveryViewModel(AgentService.AgentServiceClient api, Action openUpdates) : PageViewModel
{
    private const int ProblemsShown = 100;
    private static readonly string[] StepLabels = ["Choisir le support", "Chercher", "Cocher et copier"];
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    /// <summary>Le service peut redémarrer ou tarder : la recherche n'est abandonnée qu'après autant d'échecs de suite.</summary>
    private const int PollFailures = 10;

    /// <summary>Le service oublie des résultats que personne ne demande pendant 30 minutes.</summary>
    internal TimeSpan KeepEvery { get; init; } = TimeSpan.FromMinutes(10);

    private readonly RecoverySelection _selection = new();
    private string _scanId = "";
    private CancellationTokenSource? _keeping;
    private string? _requestedLetter;
    private RecoveryDestination? _sourceAtStart;
    private string _sourceLetter = "";

    /// <summary>Change à chaque recherche lancée ou abandonnée : une réponse en retard ne touche plus à l'écran.</summary>
    private int _generation;

    /// <summary>Change à chaque filtre : seule la dernière demande remplit la liste.</summary>
    private int _filter;
    private Action? _stopCopy;
    private Task? _copy;
    private string _copyFolder = "";

    /// <summary>Dossier choisi par l'utilisateur, où « Réessayer » reprend.</summary>
    private string _copyParent = "";
    private CopyReport? _report;
    private bool _resumed;

    /// <summary>L'utilisateur a changé de page pendant une copie : la recherche est fermée dès que la copie est finie.</summary>
    private bool _leftDuringCopy;

    /// <summary>Fermeture en cours côté service : il refuserait une nouvelle recherche avant qu'elle soit finie.</summary>
    private Task _closing = Task.CompletedTask;

    public override string Title => "Fichiers supprimés";

    /// <summary>Demande un dossier avec la fenêtre de Windows ; fourni par la vue. <c>null</c> si l'utilisateur annule, vide si ce n'est pas un dossier d'un disque.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    public ObservableCollection<RecoverySource> Sources { get; } = [];

    public IReadOnlyList<CategoryChoice> Categories { get; } =
    [
        new("", "Tous"),
        new("photos", "Photos"),
        new("videos", "Vidéos"),
        new("musique", "Musique"),
        new("documents", "Documents"),
        new("autres", "Autres"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoosing), nameof(IsSearching), nameof(IsPreparing), nameof(IsPicking), nameof(IsCopying), nameof(IsDone), nameof(IsWide), nameof(Steps), nameof(StepsText))]
    [NotifyCanExecuteChangedFor(nameof(QuickScanCommand), nameof(DeepScanCommand))]
    private RecoveryStage _stage;

    public bool IsChoosing => Stage == RecoveryStage.Choose;

    public bool IsSearching => Stage == RecoveryStage.Searching;

    /// <summary>Les étapes 1 et 2 partagent un écran.</summary>
    public bool IsPreparing => Stage is RecoveryStage.Choose or RecoveryStage.Searching;

    public bool IsPicking => Stage == RecoveryStage.Pick;

    public bool IsCopying => Stage == RecoveryStage.Copying;

    public bool IsDone => Stage == RecoveryStage.Done;

    /// <summary>Tout sauf la liste des résultats, qui défile seule et occupe toute la hauteur.</summary>
    public bool IsWide => !IsPicking;

    public IReadOnlyList<StepItem> Steps
    {
        get
        {
            var current = CurrentStep;
            return [.. StepLabels.Select((label, i) => new StepItem(i + 1, label, i + 1 == current && !IsDone, i + 1 < current || IsDone))];
        }
    }

    public string StepsText => $"Étape {CurrentStep} sur 3";

    private int CurrentStep => Stage switch
    {
        RecoveryStage.Choose => SelectedSource is null ? 1 : 2,
        RecoveryStage.Searching => 2,
        _ => 3,
    };

    // Étape 1 : le support.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Steps), nameof(StepsText), nameof(HasSource), nameof(IsWindowsDisk), nameof(ScanFacts))]
    [NotifyCanExecuteChangedFor(nameof(QuickScanCommand), nameof(DeepScanCommand))]
    private RecoverySource? _selectedSource;

    public bool HasSource => SelectedSource is not null;

    /// <summary>SoluPulse n'y écrit rien, mais Windows si : promettre que rien ne change serait faux.</summary>
    public bool IsWindowsDisk => SelectedSource is { IsWindows: true };

    public string ScanFacts => IsWindowsDisk
        ? "SoluPulse ne fait que lire, mais Windows continue d'écrire sur ce disque. Agissez vite. Si ces fichiers comptent beaucoup, éteignez le PC et confiez le disque à un professionnel."
        : "SoluPulse ne fait que lire ce support, il n'y écrit rien.";

    private string StoppedText => IsWindowsDisk
        ? "Recherche arrêtée. Windows continue d'écrire sur ce disque : agissez vite, ou éteignez le PC."
        : "Recherche arrêtée. SoluPulse n'a rien écrit sur le support.";

    [ObservableProperty]
    private bool _noSource;

    [ObservableProperty]
    private string _message = "";

    /// <summary>Ce qui empêche toute la page de servir : service trop ancien, compte sans droits.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUsable))]
    private string _blockedTitle = "";

    [ObservableProperty]
    private string _blockedText = "";

    [ObservableProperty]
    private bool _needsUpdate;

    public bool IsUsable => BlockedTitle.Length == 0;

    public override async Task RefreshAsync()
    {
        _leftDuringCopy = false;
        if (Stage == RecoveryStage.Choose && !Busy)
        {
            await LoadSourcesAsync();
            if (!_resumed && IsUsable && Error is null)
            {
                _resumed = true;
                await ResumeAsync();
            }
        }
    }

    [RelayCommand]
    private Task ReloadAsync() => RefreshAsync();

    /// <summary>Ouvre la page sur un support choisi ailleurs, sauf si une copie est en cours.</summary>
    /// <param name="letter">« E: »</param>
    public void Open(string letter)
    {
        if (!IsCopying)
        {
            Restart();
            _requestedLetter = letter;
        }
        else if (!string.Equals(letter, _sourceLetter, StringComparison.OrdinalIgnoreCase))
        {
            Message = $"Une copie est en cours depuis {_sourceLetter}. Attendez la fin, puis cliquez sur « Changer de support ».";
        }
    }

    private async Task LoadSourcesAsync()
    {
        Busy = true;
        Error = null;
        try
        {
            var list = await api.ListRecoveryVolumesAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddMinutes(1));
            BlockedTitle = "";
            var previous = SelectedSource?.Fingerprint;
            Sources.Clear();
            foreach (var volume in list.Volumes.OrderBy(v => v.System).ThenBy(v => !v.External).ThenBy(v => v.Letter, StringComparer.Ordinal))
            {
                Sources.Add(new RecoverySource(volume));
            }

            NoSource = Sources.Count == 0;
            SelectedSource = Choose(previous);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Le support demandé par la page des disques, sinon celui déjà choisi, sinon le seul support externe.</summary>
    private RecoverySource? Choose(string? previous)
    {
        if (_requestedLetter is { } letter)
        {
            _requestedLetter = null;
            if (Sources.FirstOrDefault(s => string.Equals(s.Letter, letter, StringComparison.OrdinalIgnoreCase)) is { } requested)
            {
                return requested;
            }

            Message = $"Le support {letter} n'est plus là. Rebranchez-le, puis cliquez sur « Actualiser ».";
            return null;
        }

        return Sources.FirstOrDefault(s => s.Fingerprint == previous)
            ?? (Sources.Count(s => s.External) == 1 ? Sources.First(s => s.External) : null);
    }

    [RelayCommand]
    private void OpenUpdates() => openUpdates();

    // Étape 2 : la recherche.

    [ObservableProperty]
    private double _scanPercent;

    [ObservableProperty]
    private string _scanTitle = "";

    [ObservableProperty]
    private string _scanText = "";

    [ObservableProperty]
    private bool _deep;

    private bool CanScan => Stage == RecoveryStage.Choose && SelectedSource is { Locked: false };

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task QuickScanAsync() => ScanAsync(deep: false);

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task DeepScanAsync() => ScanAsync(deep: true);

    /// <summary>Après une recherche rapide sans résultat : la même, en profondeur, sur le même support.</summary>
    [RelayCommand]
    private Task RetryDeepAsync() => ScanAsync(deep: true);

    private async Task ScanAsync(bool deep)
    {
        if (SelectedSource is not { } source)
        {
            return;
        }

        var generation = ++_generation;
        Error = null;
        Message = "";
        _selection.Clear();
        MayIncludeExisting = false;
        Deep = deep;
        ScanPercent = 0;
        ScanTitle = TitleOf(source.Letter, deep);
        ScanText = "Aucun fichier trouvé pour l'instant";
        _sourceLetter = source.Letter;
        Stage = RecoveryStage.Searching;
        await CloseScanAsync();
        await RunScanAsync(
            async () =>
            {
                _sourceAtStart = ReadSource(source.Letter);
                return await api.StartRecoveryScanAsync(
                    new RecoveryScanRequest { Letter = source.Letter, Fingerprint = source.Fingerprint, Deep = deep },
                    deadline: DateTime.UtcNow.AddMinutes(2));
            },
            generation);
    }

    private static string TitleOf(string letter, bool deep) => deep ? $"Recherche approfondie sur {letter}" : $"Recherche rapide sur {letter}";

    /// <summary>L'application s'est arrêtée brusquement pendant une recherche : le service l'a gardée, on la reprend au lieu de la refaire.</summary>
    private async Task ResumeAsync()
    {
        var generation = _generation;
        RecoveryScanInfo info;
        try
        {
            info = await api.GetRecoveryScanAsync(new RecoveryScanId(), deadline: DateTime.UtcNow.AddSeconds(20));
        }
        catch (RpcException)
        {
            return; // Rien à reprendre.
        }

        if (generation != _generation || Stage != RecoveryStage.Choose)
        {
            return;
        }

        if (info.State != RecoveryScanState.EnCours && info is not { State: RecoveryScanState.Terminee, Found: > 0 })
        {
            await CloseAsync(info.Id); // Arrêtée, échouée ou vide : elle n'apprendrait rien.
            return;
        }

        generation = ++_generation;
        SelectedSource = Sources.FirstOrDefault(s => s.Letter == info.Letter) ?? SelectedSource;
        Deep = info.Deep;
        ScanTitle = TitleOf(info.Letter, info.Deep);
        _sourceLetter = info.Letter;
        _sourceAtStart = ReadSource(info.Letter);
        Stage = RecoveryStage.Searching;
        await RunScanAsync(() => Task.FromResult(info), generation);
        if (IsPicking && Message.Length == 0)
        {
            Message = $"Voici les résultats de votre dernière recherche sur {info.Letter}.";
        }
    }

    private async Task RunScanAsync(Func<Task<RecoveryScanInfo>> start, int generation)
    {
        try
        {
            var info = await start();
            if (generation != _generation)
            {
                await CloseAsync(info.Id); // « Arrêter » pendant que la recherche démarrait.
                return;
            }

            _scanId = info.Id;
            await FollowAsync(info, generation);
        }
        catch (Exception ex) when (generation == _generation)
        {
            await AbandonAsync();
            Fail(ex);
        }
        catch (Exception ex) when (ex is RpcException or IOException or HttpRequestException)
        {
            // Recherche déjà abandonnée : son échec n'intéresse plus personne.
        }
    }

    private async Task FollowAsync(RecoveryScanInfo info, int generation)
    {
        var failures = 0;
        while (info.State is RecoveryScanState.EnCours or RecoveryScanState.Unspecified)
        {
            Show(info);
            await Task.Delay(PollEvery);
            if (generation != _generation)
            {
                return;
            }

            try
            {
                info = await api.GetRecoveryScanAsync(new RecoveryScanId { Id = _scanId }, deadline: DateTime.UtcNow.AddSeconds(20));
                failures = 0;
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded && ++failures < PollFailures)
            {
                // Nouvel essai à la seconde suivante.
            }

            if (generation != _generation)
            {
                return;
            }
        }

        Show(info);
        switch (info.State)
        {
            case RecoveryScanState.Terminee:
                Message = info.Message;
                MayIncludeExisting = info.MayIncludeExisting;
                _found = info.Found;
                ResetFilters();
                await LoadRowsAsync();
                if (generation == _generation && Rows is not null)
                {
                    Stage = RecoveryStage.Pick;
                    _ = KeepAsync();
                }

                break;
            case RecoveryScanState.Annulee:
                await AbandonAsync();
                Message = StoppedText;
                break;
            default:
                await AbandonAsync();
                Error = info.Message.Length > 0 ? info.Message : "La recherche a échoué. Vérifiez que le support est bien branché, puis recommencez.";
                break;
        }
    }

    /// <summary>
    /// Une recherche finie la nuit est encore là le matin : tant que la page est ouverte, une petite demande dit au
    /// service de garder les résultats. S'arrête avec <see cref="CloseScanAsync"/>, par où passe toute fermeture.
    /// </summary>
    private async Task KeepAsync()
    {
        _keeping?.Cancel();
        using var keeping = new CancellationTokenSource();
        _keeping = keeping;
        var id = _scanId;
        try
        {
            while (true)
            {
                await Task.Delay(KeepEvery, keeping.Token);
                if (_leftDuringCopy)
                {
                    continue; // Page quittée : la copie en cours suffit à garder les résultats dont elle a besoin.
                }

                try
                {
                    await api.GetRecoveryScanAsync(new RecoveryScanId { Id = id }, deadline: DateTime.UtcNow.AddSeconds(20), cancellationToken: keeping.Token);
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound && !keeping.IsCancellationRequested)
                {
                    if (IsPicking)
                    {
                        await FailRowsAsync(ex);
                        return;
                    }

                    if (IsDone)
                    {
                        _scanId = "";
                        ShowNext(resultsKept: false); // Le bilan de la copie reste affiché.
                        return;
                    }

                    // Copie en cours : elle dit elle-même ce qui l'arrête.
                }
                catch (RpcException) when (!keeping.IsCancellationRequested)
                {
                    // Service occupé ou en train de redémarrer : nouvel essai au prochain tour.
                }
            }
        }
        catch (Exception ex) when (keeping.IsCancellationRequested && ex is OperationCanceledException or RpcException or ObjectDisposedException)
        {
            // La recherche est fermée.
        }
        finally
        {
            if (_keeping == keeping)
            {
                _keeping = null;
            }
        }
    }

    private void Show(RecoveryScanInfo info)
    {
        ScanPercent = info.Percent;
        ScanText = info.Found switch
        {
            <= 0 => "Aucun fichier trouvé pour l'instant",
            1 => "1 fichier trouvé jusqu'ici",
            _ => $"{Number(info.Found)} fichiers trouvés jusqu'ici",
        };
    }

    [RelayCommand]
    private async Task StopScanAsync()
    {
        _generation++;
        await AbandonAsync();
        Message = StoppedText;
    }

    /// <summary>Retour à l'étape 1, avec la liste des supports relue : l'un d'eux a pu être débranché.</summary>
    private async Task AbandonAsync()
    {
        Stage = RecoveryStage.Choose;
        await CloseScanAsync();
        await LoadSourcesAsync();
    }

    // Étape 3 : les résultats.

    private int _found;

    /// <summary>Support formaté ou illisible : le service ne peut pas écarter les fichiers qui n'ont pas été supprimés.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExistingText))]
    private bool _mayIncludeExisting;

    public string ExistingText => MayIncludeExisting ? "Des fichiers encore présents peuvent aussi apparaître." : "";

    [ObservableProperty]
    private DeletedFileRows? _rows;

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    private CategoryChoice? _category;

    [ObservableProperty]
    private bool _includeLost;

    [ObservableProperty]
    private string _rowsText = "";

    /// <summary>La liste est vide : pourquoi, et que faire.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    private string _emptyTitle = "";

    [ObservableProperty]
    private string _emptyText = "";

    [ObservableProperty]
    private bool _canRetryDeep;

    [ObservableProperty]
    private bool _canShowLost;

    [ObservableProperty]
    private bool _canClearFilters;

    /// <summary>Faux quand la recherche elle-même n'a rien trouvé : les filtres n'auraient rien à filtrer.</summary>
    [ObservableProperty]
    private bool _canFilter;

    public bool HasRows => EmptyTitle.Length == 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyCommand), nameof(UntickAllCommand))]
    private bool _hasTicks;

    [ObservableProperty]
    private string _ticksText = "Aucun fichier coché";

    private bool _resetting;

    partial void OnSearchChanged(string value) => _ = FilterAsync(TimeSpan.FromMilliseconds(300));

    partial void OnCategoryChanged(CategoryChoice? value) => _ = FilterAsync(TimeSpan.Zero);

    partial void OnIncludeLostChanged(bool value) => _ = FilterAsync(TimeSpan.Zero);

    private bool HasFilter => Search.Trim().Length > 0 || Category is { Id.Length: > 0 };

    private void ResetFilters()
    {
        _resetting = true;
        Search = "";
        Category = Categories[0];
        IncludeLost = false;
        _resetting = false;
        ShowTicks();
    }

    private async Task FilterAsync(TimeSpan wait)
    {
        if (_resetting || !IsPicking)
        {
            return;
        }

        try
        {
            await LoadRowsAsync(wait);
        }
        catch (Exception ex)
        {
            await FailRowsAsync(ex);
        }
    }

    private async Task LoadRowsAsync(TimeSpan wait = default)
    {
        var filter = ++_filter;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait); // L'utilisateur tape encore.
        }

        if (filter != _filter)
        {
            return;
        }

        var request = Request();
        DeletedFileList first;
        try
        {
            first = await PageAsync(request, 0);
        }
        catch (Exception) when (filter != _filter)
        {
            return;
        }

        if (filter != _filter)
        {
            return;
        }

        Error = null;
        DeletedFileRows? rows = null;
        rows = new DeletedFileRows(first, _selection, offset => PageAsync(request, offset), ex =>
        {
            if (ReferenceEquals(rows, Rows))
            {
                _ = FailRowsAsync(ex);
            }
        });
        Rows = rows;
        RowsText = rows.Count switch { 0 => "", 1 => "1 fichier", _ => $"{Number(rows.Count)} fichiers" };
        ShowEmpty(rows.Count);
    }

    private void ShowEmpty(int total)
    {
        var onlyLost = total == 0 && !HasFilter && _found > 0 && !IncludeLost;
        CanFilter = _found > 0;
        CanClearFilters = total == 0 && HasFilter;
        CanShowLost = onlyLost;
        CanRetryDeep = total == 0 && !HasFilter && !Deep;
        (EmptyTitle, EmptyText) = (total, HasFilter, onlyLost, Deep) switch
        {
            ( > 0, _, _, _) => ("", ""),
            (_, true, _, _) => ("Aucun fichier ne correspond", "Essayez un autre mot ou un autre genre de fichier. Vos coches sont gardées."),
            (_, _, true, false) => ("Il ne reste rien à récupérer ici", "Des fichiers supprimés ont été trouvés, mais leur contenu a déjà été remplacé ou effacé. La recherche approfondie peut encore retrouver des morceaux plus anciens."),
            (_, _, true, true) => ("Il ne reste rien à récupérer ici", "Des fichiers supprimés ont été trouvés, mais leur contenu a déjà été remplacé ou effacé."),
            (_, _, _, false) => ("Aucun fichier supprimé trouvé", "Si le support a été formaté ou s'il est abîmé, lancez la recherche approfondie : elle lit tout et reconnaît les fichiers à leur contenu."),
            _ => ("Aucun fichier supprimé trouvé", "Si ces fichiers comptent beaucoup, n'utilisez plus ce support et confiez-le à un professionnel de la récupération de données."),
        };
    }

    private DeletedFilesRequest Request() => new()
    {
        Id = _scanId,
        Search = Search.Trim(),
        Category = Category?.Id ?? "",
        IncludeLost = IncludeLost,
        Limit = DeletedFileRows.PageSize,
    };

    private async Task<DeletedFileList> PageAsync(DeletedFilesRequest request, int offset)
    {
        var page = request.Clone();
        page.Offset = offset;
        return await api.ListDeletedFilesAsync(page, deadline: DateTime.UtcNow.AddSeconds(30));
    }

    /// <summary>Le service a oublié la recherche (redémarrage, recherche d'un autre compte) : il faut la refaire. Sinon, un simple message.</summary>
    private async Task FailRowsAsync(Exception ex)
    {
        if (ex is RpcException { StatusCode: StatusCode.NotFound } && IsPicking)
        {
            _generation++;
            _selection.Clear();
            Rows = null;
            await AbandonAsync();
            Error = "Ces résultats ne sont plus disponibles : le service de SoluPulse a redémarré, ou une autre recherche les a remplacés. Relancez la recherche.";
        }
        else
        {
            Fail(ex);
        }
    }

    [RelayCommand]
    private void ShowLost() => IncludeLost = true;

    [RelayCommand]
    private void ClearFilters()
    {
        _resetting = true;
        Search = "";
        Category = Categories[0];
        _resetting = false;
        _ = FilterAsync(TimeSpan.Zero);
    }

    public void Toggle(DeletedFileRow row)
    {
        if (row is not { Item: { } item, CanTick: true })
        {
            return;
        }

        row.Ticked = !row.Ticked;
        if (row.Ticked)
        {
            _selection.Add(item);
        }
        else
        {
            _selection.Remove(item.Index);
        }

        ShowTicks();
    }

    /// <summary>Coche tout ce que le filtre affiche, y compris les pages pas encore lues. Les fichiers perdus ne se cochent pas.</summary>
    [RelayCommand]
    private async Task TickAllAsync()
    {
        if (Rows is not { } rows)
        {
            return;
        }

        var filter = _filter;
        var request = Request();
        try
        {
            for (var offset = 0; offset < rows.Count; offset += DeletedFileRows.PageSize)
            {
                var page = await PageAsync(request, offset);
                if (filter != _filter || !IsPicking)
                {
                    break; // L'utilisateur a changé de filtre entre-temps.
                }

                foreach (var file in page.Files.Where(DeletedFileRow.IsCopyable))
                {
                    _selection.Add(DeletedFileRow.ToItem(file));
                }

                ShowTicks();
            }
        }
        catch (Exception ex)
        {
            await FailRowsAsync(ex);
        }

        Rows?.Sync();
        ShowTicks();
    }

    [RelayCommand(CanExecute = nameof(HasTicks))]
    private void UntickAll()
    {
        _selection.Clear();
        Rows?.Sync();
        ShowTicks();
    }

    private void ShowTicks()
    {
        HasTicks = _selection.Count > 0;
        TicksText = _selection.Count switch
        {
            0 => "Aucun fichier coché",
            1 => $"1 fichier coché · {Bytes.Text(_selection.TotalSize)}",
            _ => $"{Number(_selection.Count)} fichiers cochés · {Bytes.Text(_selection.TotalSize)}",
        };
    }

    // La copie.

    [ObservableProperty]
    private double _copyPercent;

    [ObservableProperty]
    private string _copyName = "";

    [ObservableProperty]
    private string _copyText = "";

    [RelayCommand(CanExecute = nameof(HasTicks))]
    private async Task CopyAsync()
    {
        if (PickFolder is null || _copy is { IsCompleted: false })
        {
            return;
        }

        Error = null;
        Message = "";
        ShareText = "";
        if (await PickFolder() is { } parent)
        {
            await CopyToAsync(parent, shareAccepted: false);
        }
    }

    /// <summary>Le dossier choisi est un partage que SoluPulse ne sait pas situer ; vide sinon.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShareQuestion))]
    private string _shareText = "";

    public bool HasShareQuestion => ShareText.Length > 0;

    [RelayCommand]
    private Task AcceptShareAsync()
    {
        ShareText = "";
        return CopyToAsync(_copyParent, shareAccepted: true);
    }

    [ObservableProperty]
    private bool _canRetry;

    /// <summary>Reprend une copie interrompue, dans le même dossier : seuls les fichiers non copiés sont encore cochés.</summary>
    [RelayCommand]
    private Task RetryCopyAsync()
    {
        Error = null;
        return CopyToAsync(_copyParent, shareAccepted: true);
    }

    /// <summary>Lu dans Windows ; remplacé par les essais.</summary>
    internal Func<string, RecoveryDestination> ReadDestination { get; init; } = RecoveryDestination.Read;

    internal Func<string, RecoveryDestination> ReadSource { get; init; } = RecoveryDestination.ReadSource;

    private async Task CopyToAsync(string parent, bool shareAccepted)
    {
        if (_copy is { IsCompleted: false })
        {
            return;
        }

        var generation = _generation;
        _copyParent = parent;
        var items = _selection.ToList();
        RecoveryDestination destination;
        string folder;
        try
        {
            if (parent.Length == 0)
            {
                throw new InvalidOperationException("Choisissez un dossier d'un disque ou d'une clé : ce que vous avez choisi n'a pas d'emplacement où copier des fichiers.");
            }

            (destination, folder) = await Task.Run(() => PrepareDestination(parent, items.Sum(i => i.Size), shareAccepted));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = ex is UnauthorizedAccessException ? "Windows refuse d'écrire dans ce dossier. Choisissez-en un autre." : ex.Message;
            return;
        }

        if (folder.Length == 0)
        {
            if (generation == _generation)
            {
                ShareText = $"SoluPulse ne peut pas vérifier où se trouve ce dossier partagé. S'il est en réalité sur {_sourceLetter}, y copier effacerait les fichiers à récupérer.";
            }

            return;
        }

        if (generation != _generation)
        {
            RemoveIfEmpty(folder); // La page a été quittée entre-temps : la recherche est fermée.
            return;
        }

        var copier = new RecoveryCopier(Read, destination.Accepts);
        using var stop = new CancellationTokenSource();
        _stopCopy = stop.Cancel;
        CopyPercent = 0;
        CopyName = "";
        CopyText = "";
        _copyFolder = folder;
        Stage = RecoveryStage.Copying;
        var copy = Task.Run(() => copier.RunAsync(items, folder, stop.Token));
        _copy = copy;
        while (!copy.IsCompleted)
        {
            Show(copier.Progress);
            await Task.WhenAny(copy, Task.Delay(200));
        }

        _stopCopy = null;
        try
        {
            Finish(await copy);
        }
        catch (Exception ex)
        {
            Stage = RecoveryStage.Pick;
            Fail(ex);
        }
    }

    /// <summary>Vérifie le dossier choisi, y crée le sous-dossier daté, puis vérifie encore celui-ci : c'est là qu'on écrira.</summary>
    /// <returns>Un dossier vide si le partage doit d'abord être confirmé par l'utilisateur.</returns>
    private (RecoveryDestination Destination, string Folder) PrepareDestination(string parent, long needed, bool shareAccepted)
    {
        var sources = new[] { ReadSource(_sourceLetter), _sourceAtStart }.OfType<RecoveryDestination>().ToList();
        var chosen = ReadDestination(parent);
        if (chosen.Refusal(sources, needed) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        if (chosen.IsUnknownShare && !shareAccepted)
        {
            return (chosen, "");
        }

        var folder = RecoveryCopier.CreateFolder(parent, Loc.T("Fichiers récupérés"), DateTime.Now);
        var destination = ReadDestination(folder);
        if (destination.Refusal(sources, needed) is { } second)
        {
            Directory.Delete(folder);
            throw new InvalidOperationException(second);
        }

        return (destination, folder);
    }

    private async IAsyncEnumerable<DeletedFileChunk> Read(int index, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var call = api.ReadDeletedFile(new DeletedFileRequest { Id = _scanId, Index = index }, cancellationToken: cancellationToken);
        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            yield return call.ResponseStream.Current;
        }
    }

    private void Show(CopyProgress progress)
    {
        if (progress.TotalFiles == 0)
        {
            return; // La copie n'a pas encore commencé.
        }

        CopyPercent = progress.Percent;
        CopyName = progress.CurrentName;
        CopyText = $"Fichier {Number(Math.Min(progress.Files + 1, progress.TotalFiles))} sur {Number(progress.TotalFiles)} · {Bytes.Text(progress.Bytes)} copiés sur {Bytes.Text(progress.TotalBytes)}";
    }

    [RelayCommand]
    private void StopCopy() => _stopCopy?.Invoke();

    // Le bilan.

    [ObservableProperty]
    private string _doneTitle = "";

    [ObservableProperty]
    private string _doneText = "";

    [ObservableProperty]
    private IBrush _doneBrush = Palette.OkBrush;

    [ObservableProperty]
    private string _doneFolder = "";

    [ObservableProperty]
    private bool _canOpenFolder;

    /// <summary>Les résultats sont encore dans le service : on peut cocher d'autres fichiers.</summary>
    [ObservableProperty]
    private bool _canPickMore;

    [ObservableProperty]
    private IReadOnlyList<CopyCount> _counts = [];

    [ObservableProperty]
    private IReadOnlyList<CopyProblem> _problems = [];

    [ObservableProperty]
    private string _moreProblems = "";

    private void Finish(CopyReport report)
    {
        // Ce qui est copié est décoché ; ce qui a échoué reste coché, pour un nouvel essai.
        foreach (var outcome in report.Outcomes.Where(o => o.Result is CopyResult.Copied or CopyResult.ToCheck or CopyResult.Damaged))
        {
            _selection.Remove(outcome.Item.Index);
        }

        Rows?.Sync();
        ShowTicks();
        var written = report.Written;
        if (written == 0)
        {
            RemoveIfEmpty(report.Folder);
        }

        DoneTitle = report.Title;
        _report = report;
        DoneBrush = report.IsComplete ? Palette.OkBrush : written == 0 || report.Interruption.Length > 0 ? Palette.CritiqueBrush : Palette.AttentionBrush;
        DoneFolder = report.Folder;
        CanOpenFolder = written > 0;
        ShowNext(!_leftDuringCopy && _scanId.Length > 0);
        Counts =
        [
            new("Copiés", report.Copied, report.Copied > 0 ? Palette.OkBrush : Palette.UnknownBrush),
            new("À vérifier", report.ToCheck, report.ToCheck > 0 ? Palette.AttentionBrush : Palette.UnknownBrush),
            new("Abîmés", report.Damaged, report.Damaged > 0 ? Palette.AttentionBrush : Palette.UnknownBrush),
            new("Échoués", report.Failed, report.Failed > 0 ? Palette.CritiqueBrush : Palette.UnknownBrush),
            .. report.NotCopied > 0 ? new[] { new CopyCount("Non copiés", report.NotCopied, Palette.UnknownBrush) } : [],
        ];
        var problems = report.Outcomes.Where(o => o.Result is CopyResult.ToCheck or CopyResult.Damaged or CopyResult.Failed)
            .OrderBy(o => o.Result switch { CopyResult.Failed => 0, CopyResult.Damaged => 1, _ => 2 }).ToList();
        Problems = problems.Take(ProblemsShown).Select(o => new CopyProblem(RecoveryNames.File(o.Item.Name), o.Reason)).ToList();
        MoreProblems = problems.Count > ProblemsShown ? $"et {Number(problems.Count - ProblemsShown)} autres" : "";
        Stage = RecoveryStage.Done;
        if (_leftDuringCopy)
        {
            _ = CloseScanAsync();
        }
    }

    /// <summary>Ce qu'on peut encore faire après le bilan, tant que le service garde les résultats.</summary>
    private void ShowNext(bool resultsKept)
    {
        CanPickMore = resultsKept;
        CanRetry = resultsKept && _report is { Interruption.Length: > 0, ResultsLost: false };
        DoneText = _report is null ? "" : Describe(_report, resultsKept);
    }

    internal static string Describe(CopyReport report, bool resultsKept) =>
        report.Interruption.Length > 0 ? report.Interruption + "\n" + (resultsKept && !report.ResultsLost
            ? "Les fichiers non copiés restent cochés. Une fois le problème réglé, cliquez sur « Réessayer »."
            : "Pour copier les autres fichiers, relancez la recherche.")
        : report.Stopped ? "Le fichier en cours a été effacé, car il était incomplet. " + (resultsKept
            ? "Les fichiers non copiés restent cochés."
            : "Pour copier les autres fichiers, relancez la recherche.")
        : report.Written == 0 ? "Aucune copie n'est utilisable. Les raisons sont en dessous."
        : report.ToCheck > 0 ? "Les fichiers « À vérifier » peuvent contenir des morceaux d'un autre fichier. Ouvrez-les un par un avant de réutiliser le support."
        : "Ouvrez quelques fichiers pour vérifier leur contenu avant de réutiliser le support.";

    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            // Des dossiers d'origine ont pu être créés pour des fichiers qui ont échoué.
            if (Directory.Exists(folder) && !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Un dossier vide de trop ne gêne pas.
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            if (!Directory.Exists(_copyFolder))
            {
                throw new InvalidOperationException("Ce dossier n'est plus accessible.");
            }

            // La barre finale oblige Windows à ouvrir le dossier, jamais un programme du même nom.
            Process.Start(new ProcessStartInfo(_copyFolder + Path.DirectorySeparatorChar) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            Error = ex is Win32Exception ? "Windows n'a pas pu ouvrir ce dossier." : ex.Message;
        }
    }

    [RelayCommand]
    private void PickMore()
    {
        Error = null;
        Stage = RecoveryStage.Pick;
    }

    [RelayCommand]
    private async Task ChangeSourceAsync()
    {
        Restart();
        await LoadSourcesAsync();
    }

    private void Restart()
    {
        _generation++;
        Error = null;
        Message = "";
        ShareText = "";
        _selection.Clear();
        Rows = null;
        ShowTicks();
        Stage = RecoveryStage.Choose;
        _ = CloseScanAsync();
    }

    // Fin de vie de la recherche côté service.

    /// <summary>
    /// L'utilisateur passe à une autre page : la recherche est fermée, car elle bloque les réparations
    /// de disque tant qu'elle est en cours. Une copie va jusqu'au bout, elle lit encore les résultats.
    /// </summary>
    public override void Leave()
    {
        switch (Stage)
        {
            case RecoveryStage.Copying:
                _leftDuringCopy = true;
                break;
            case RecoveryStage.Done:
                ShowNext(resultsKept: false);
                _ = CloseScanAsync();
                break;
            case RecoveryStage.Searching:
                Restart();
                Message = IsWindowsDisk
                    ? "La recherche a été arrêtée, car vous avez changé de page. Windows continue d'écrire sur ce disque : agissez vite, ou éteignez le PC."
                    : "La recherche a été arrêtée, car vous avez changé de page. SoluPulse n'a rien écrit sur le support.";
                break;
            case RecoveryStage.Pick:
                var found = _found > 0;
                Restart();
                Message = found ? "Les résultats ont été effacés, car vous avez changé de page. Relancez la recherche pour les retrouver." : "";
                break;
        }
    }

    /// <summary>L'application se ferme : la copie en cours efface son fichier incomplet, et le service oublie la recherche.</summary>
    public void Shutdown()
    {
        _generation++;
        _stopCopy?.Invoke();
        try
        {
            _copy?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // La copie s'est arrêtée sur une erreur : il n'y a plus d'écran pour la montrer.
        }

        Task.Run(CloseScanAsync).Wait(TimeSpan.FromSeconds(2));
    }

    private Task CloseScanAsync()
    {
        _keeping?.Cancel();
        var id = _scanId;
        _scanId = "";
        return id.Length > 0 ? _closing = CloseAsync(id) : _closing;
    }

    private async Task CloseAsync(string id)
    {
        try
        {
            await api.CloseRecoveryScanAsync(new RecoveryScanId { Id = id }, deadline: DateTime.UtcNow.AddSeconds(15));
        }
        catch (Exception ex) when (ex is RpcException or IOException or HttpRequestException or ObjectDisposedException)
        {
            // Service arrêté : il a déjà tout oublié.
        }
    }

    private void Fail(Exception ex)
    {
        var refused = ex is RpcException { StatusCode: StatusCode.PermissionDenied };
        NeedsUpdate = ex is RpcException { StatusCode: StatusCode.Unimplemented };
        if (NeedsUpdate)
        {
            BlockedText = "Cette version du service ne sait pas encore retrouver les fichiers supprimés. Installez la dernière mise à jour de SoluPulse, puis revenez ici.";
            BlockedTitle = "SoluPulse doit être mis à jour";
        }
        else if (refused)
        {
            BlockedText = "La recherche lit tout le support, y compris les fichiers des autres comptes. Lancez SoluPulse avec « Exécuter en tant qu'administrateur », ou ouvrez une session avec un compte administrateur.";
            BlockedTitle = "Un compte administrateur est nécessaire";
        }
        else
        {
            Error = ex is RpcException { StatusCode: StatusCode.AlreadyExists or StatusCode.ResourceExhausted, Status.Detail: "" }
                ? "Une autre recherche est déjà en cours sur ce PC. Attendez qu'elle se termine, puis recommencez."
                : AgentClient.Describe(ex);
        }
    }

    private static string Number(int value) => value.ToString("N0", Loc.Culture);
}

/// <summary>Genre de fichier, tel que le service le nomme et tel qu'il s'affiche.</summary>
public sealed record CategoryChoice(string Id, string Label);

/// <summary>Étape du parcours, en haut de la page.</summary>
public sealed record StepItem(int Number, string Label, bool IsCurrent, bool IsPast);

public sealed record CopyCount(string Label, int Count, IBrush Brush)
{
    public string Text => Count.ToString("N0", Loc.Culture);
}

public sealed record CopyProblem(string Name, string Reason);

/// <summary>Support où chercher.</summary>
public sealed class RecoverySource(RecoveryVolume volume)
{
    public string Letter { get; } = volume.Letter;

    public string Fingerprint { get; } = volume.Fingerprint;

    public bool External { get; } = volume.External;

    public bool Locked { get; } = volume.Locked;

    public bool IsWindows { get; } = volume.System;

    /// <summary>Nom donné par l'utilisateur ; affiché tel quel, jamais traduit.</summary>
    public string Label { get; } = volume.Label;

    public string Kind { get; } = volume.System ? "Disque de Windows" : volume.External ? "Support externe" : "Disque interne";

    public string Detail { get; } = string.Join(" · ", new[]
    {
        volume.Disk,
        volume.Ssd ? "SSD" : "",
        volume.Locked ? "verrouillé" : volume.FileSystem.Length > 0 ? volume.FileSystem : "illisible pour Windows",
        volume.Size > 0 ? Bytes.Text(Bytes.Safe(volume.Size)) : "",
    }.Where(p => p.Length > 0));

    public string AccessibleName => string.Join(" · ", new[] { Letter, Label, Kind, Detail }.Where(p => p.Length > 0));

    /// <summary>Ce qu'il faut savoir avant de chercher ; vide si rien de particulier.</summary>
    public string Warning { get; } =
        volume.Locked ? "Ce support est verrouillé par BitLocker. Déverrouillez-le dans l'Explorateur de fichiers, puis cliquez sur « Actualiser »."
        : volume is { System: true, Ssd: true } ? "C'est le disque de Windows, et c'est un SSD : les fichiers supprimés y sont vite effacés pour de bon. La récupération est rarement possible."
        : volume.System ? "C'est le disque de Windows : il y écrit sans arrêt et remplace peu à peu ce qui est supprimé. La récupération est rarement possible."
        : volume.Ssd ? "C'est un SSD : il efface pour de bon les fichiers supprimés, souvent en quelques minutes. La récupération est rarement possible. Vous pouvez essayer, la recherche ne fait que lire."
        : volume.FileSystem.Length == 0 ? "Windows ne sait plus lire ce support. Choisissez la recherche approfondie. Si Windows vous propose de le formater, refusez."
        : "";
}
