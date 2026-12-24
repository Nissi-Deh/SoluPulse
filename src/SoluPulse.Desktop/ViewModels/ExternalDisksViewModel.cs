using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>
/// Disques branchés : santé complète d'un disque externe, d'une clé ou d'une carte, tests longs, et
/// réparation d'un Windows qui ne démarre plus (disque retiré de son PC et branché en boîtier).
/// </summary>
public sealed partial class ExternalDisksViewModel : PageViewModel
{
    private readonly AgentClient _client;
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    public ExternalDisksViewModel(AgentClient client, MainViewModel main)
    {
        _client = client;
        _main = main;
        _poll.Tick += async (_, _) => await PollTestsAsync();
    }

    public override string Title => "Disques et clés USB";

    public ObservableCollection<DiskCard> Disks { get; } = [];

    [ObservableProperty]
    private bool _empty;

    [ObservableProperty]
    private string _message = "";

    public override Task RefreshAsync() => RunAsync(async () =>
    {
        var list = await _client.Api.ListExternalDisksAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddMinutes(1));
        var tests = await _client.Api.ListDiskTestsAsync(AgentClient.Empty);
        var reports = Disks.SelectMany(d => d.Volumes).Where(v => v.Report is not null).ToDictionary(v => v.Letter, v => v.Report);
        Disks.Clear();
        foreach (var disk in list.Disks)
        {
            var card = new DiskCard(disk);
            foreach (var volume in card.Volumes)
            {
                volume.Report = reports.GetValueOrDefault(volume.Letter);
            }

            Disks.Add(card);
        }

        Empty = Disks.Count == 0;
        ApplyTests(tests);
    });

    [RelayCommand]
    private Task ReloadAsync() => RefreshAsync();

    [RelayCommand]
    private Task StartTestAsync(TestButton button) => RunAsync(async () =>
    {
        var card = button.Card;
        var volume = button.NeedsVolume ? card.SelectedVolume?.Letter : "";
        if (button.NeedsVolume && string.IsNullOrEmpty(volume))
        {
            throw new InvalidOperationException("Choisissez d'abord un volume du disque.");
        }

        ApplyTests(await _client.Api.StartDiskTestAsync(new DiskTestRequest { Disk = card.Number, Fingerprint = card.Fingerprint, Kind = button.Kind, Volume = volume ?? "" }));
    });

    [RelayCommand]
    private Task CancelTestAsync(DiskCard card) => RunAsync(async () =>
        ApplyTests(await _client.Api.CancelDiskTestAsync(new DiskTestRequest { Disk = card.Number, Fingerprint = card.Fingerprint })));

    [RelayCommand]
    private async Task AnalyzeAsync(VolumeRow volume)
    {
        volume.Analyzing = true;
        Error = null;
        try
        {
            var report = await _client.Api.AnalyzeOfflineWindowsAsync(new OfflineWindowsRequest { Letter = volume.Letter }, deadline: DateTime.UtcNow.AddMinutes(3));
            volume.Report = new OfflineReportView(report);
        }
        catch (Exception ex)
        {
            Error = AgentClient.Describe(ex);
        }
        finally
        {
            volume.Analyzing = false;
        }
    }

    /// <summary>Ouvre la fiche de la réparation, avec le disque ou le Windows déjà choisi.</summary>
    [RelayCommand]
    private async Task RepairAsync(RepairButton repair)
    {
        ActionInfo? action = null;
        await RunAsync(async () =>
        {
            var actions = await _client.Api.ListActionsAsync(AgentClient.Empty);
            action = actions.Actions.FirstOrDefault(a => a.Id == repair.ActionId)
                ?? throw new InvalidOperationException("Cette version du service ne connaît pas cette réparation.");
        });
        if (action is null)
        {
            return;
        }

        var presets = new Dictionary<string, string>();
        foreach (var name in action.ParameterNames)
        {
            presets[name] = name == "pilote" ? "" : repair.Letter;
        }

        await _main.OpenCorrectionAsync(null, new ActionItem(action), presets);
        await RefreshAsync();
    }

    [RelayCommand]
    private void RecoverFiles(VolumeRow volume) => _main.ShowRecovery(volume.Letter);

    private async Task PollTestsAsync()
    {
        try
        {
            ApplyTests(await _client.Api.ListDiskTestsAsync(AgentClient.Empty));
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or HttpRequestException)
        {
            _poll.Stop();
        }
    }

    private void ApplyTests(DiskTestList tests)
    {
        foreach (var card in Disks)
        {
            card.Apply(tests.Tests.FirstOrDefault(t => t.Fingerprint == card.Fingerprint));
        }

        if (tests.Tests.Any(t => t.State == DiskTestState.EnCours))
        {
            _poll.Start();
        }
        else
        {
            _poll.Stop();
        }
    }

    internal static IBrush Brush(string severity) => new SolidColorBrush(severity switch
    {
        "attention" => Palette.Attention,
        "critique" => Palette.Critique,
        "information" => Palette.Information,
        _ => Palette.Unknown,
    });

    internal static IBrush Brush(DiskCondition condition) => new SolidColorBrush(condition switch
    {
        DiskCondition.Bon => Palette.Ok,
        DiskCondition.Attention => Palette.Attention,
        DiskCondition.Mauvais => Palette.Critique,
        _ => Palette.Unknown,
    });

    internal static string VerdictLabel(DiskCondition condition) => condition switch
    {
        DiskCondition.Bon => "Bon état",
        DiskCondition.Attention => "À surveiller",
        DiskCondition.Mauvais => "Mauvais état",
        _ => "État inconnu",
    };

    internal static string Size(ulong bytes) =>
        bytes >= 1_000_000_000_000 ? $"{bytes / 1e12:0.##} To" : bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.#} Go" : $"{bytes / 1e6:0} Mo";
}

public sealed record DetailItem(string Label, string Value);

public sealed record TestButton(DiskCard Card, DiskTestKind Kind, string Label, string Description, bool NeedsVolume);

public sealed record RepairButton(string ActionId, string Label, string Letter);

public sealed partial class DiskCard : ObservableObject
{
    public DiskCard(ExternalDiskInfo disk)
    {
        Number = disk.Number;
        Fingerprint = disk.Fingerprint;
        Title = disk.Model;
        Subtitle = $"{ExternalDisksViewModel.Size(disk.Size)} · {disk.Media} · {disk.Bus}" + (disk.Serial.Length > 0 ? $" · n° {disk.Serial}" : "");
        _health = disk.Health;
        HealthLabel = ExternalDisksViewModel.VerdictLabel(disk.Health);
        HealthBrush = ExternalDisksViewModel.Brush(disk.Health);
        HealthSummary = disk.Offline ? "Disque hors ligne dans Windows (souvent un clone du disque de ce PC) : ouvrez « Gestion des disques » et mettez-le en ligne pour l'analyser." : disk.HealthSummary;
        Findings = disk.Findings.ToList();
        Details = disk.Details.Select(d => new DetailItem(d.Label, d.Value)).ToList();
        Volumes = disk.Volumes.Select(v => new VolumeRow(v)).ToList();
        LetteredVolumes = Volumes.Where(v => v.Letter.Length > 0 && !v.Locked).ToList();
        SelectedVolume = LetteredVolumes.FirstOrDefault(v => !v.IsWindows) ?? (LetteredVolumes.Count > 0 ? LetteredVolumes[0] : null);
        var removable = disk.Media is "Clé USB" or "Carte mémoire";
        Tests =
        [
            new(this, DiskTestKind.SurfaceRapide, "Test de surface rapide", "Lit 1 024 zones réparties sur tout le disque et mesure la vitesse de lecture. Quelques minutes, lecture seule.", false),
            new(this, DiskTestKind.SurfaceComplete, "Test de surface complet", "Lit tout le disque, zone par zone. Lecture seule ; compter environ 3 heures par To en USB 3.", false),
            new(this, DiskTestKind.Fichiers, "Vérifier le système de fichiers", "Cherche les erreurs dans les dossiers et fichiers du volume choisi, sans rien corriger.", true),
            new(this, DiskTestKind.Ecriture, "Test d'écriture (1 Go)", "Écrit 1 Go dans l'espace libre du volume choisi, le relit et mesure la vitesse. Vos fichiers ne sont pas touchés.", true),
            new(this, DiskTestKind.Capacite, removable ? "Vérifier la capacité réelle (fausse clé)" : "Vérifier toute la capacité", "Remplit l'espace libre du volume choisi puis relit tout : repère les clés et cartes contrefaites qui annoncent plus qu'elles ne contiennent. Long ; vos fichiers ne sont pas touchés.", true),
        ];
        HasVolumes = LetteredVolumes.Count > 0;
    }

    public int Number { get; }

    public string Fingerprint { get; }

    public string Title { get; }

    public string Subtitle { get; }

    private readonly DiskCondition _health;

    public string HealthLabel { get; }

    /// <summary>Un test réussi n'efface pas ce que le disque garde dans son historique : la fiche le dit, sinon les deux semblent se contredire.</summary>
    [ObservableProperty]
    private bool _hasTestNote;

    public IBrush HealthBrush { get; }

    public string HealthSummary { get; }

    public IReadOnlyList<string> Findings { get; }

    public bool HasFindings => Findings.Count > 0;

    public IReadOnlyList<DetailItem> Details { get; }

    public IReadOnlyList<VolumeRow> Volumes { get; }

    public IReadOnlyList<VolumeRow> LetteredVolumes { get; }

    public bool HasVolumes { get; }

    public IReadOnlyList<TestButton> Tests { get; }

    [ObservableProperty]
    private VolumeRow? _selectedVolume;

    [ObservableProperty]
    private bool _testRunning;

    [ObservableProperty]
    private double _testProgress;

    [ObservableProperty]
    private string _testTitle = "";

    [ObservableProperty]
    private string _testResult = "";

    [ObservableProperty]
    private IBrush _testBrush = Brushes.Transparent;

    [ObservableProperty]
    private string _testVerdict = "";

    [ObservableProperty]
    private bool _hasTestResult;

    public void Apply(DiskTestInfo? test)
    {
        TestProgress = (test?.Progress ?? 0) * 100; // Avant TestRunning : un nouveau test ne part pas du pourcentage du précédent.
        TestRunning = test?.State == DiskTestState.EnCours;
        if (test is null)
        {
            HasTestResult = false;
            HasTestNote = false;
            return;
        }

        var label = Tests.FirstOrDefault(t => t.Kind == test.Kind)?.Label ?? "Test";
        TestTitle = label + (test.Volume.Length > 0 ? $" ({test.Volume})" : "");
        TestResult = test.Result;
        TestVerdict = test.State switch
        {
            DiskTestState.EnCours => "En cours",
            DiskTestState.Annulee => "Arrêté",
            DiskTestState.Echouee => "Échec",
            _ when test.Verdict == DiskCondition.Bon => "Test réussi",
            _ => ExternalDisksViewModel.VerdictLabel(test.Verdict),
        };
        HasTestNote = test.State == DiskTestState.Terminee && test.Verdict == DiskCondition.Bon && _health is DiskCondition.Attention or DiskCondition.Mauvais;
        TestBrush = TestRunning ? ExternalDisksViewModel.Brush("information") : ExternalDisksViewModel.Brush(test.Verdict);
        HasTestResult = true;
    }
}

public sealed partial class VolumeRow : ObservableObject
{
    public VolumeRow(ExternalVolumeInfo volume)
    {
        Letter = volume.Letter;
        Locked = volume.Locked;
        IsWindows = volume.WindowsVersion.Length > 0;
        NeedsRepair = volume.NeedsRepair;
        var name = Letter.Length > 0 ? $"{Letter} " : "";
        Title = name + (volume.Label.Length > 0 ? volume.Label : Loc.T(volume.Kind))
            + (IsWindows ? $" (Windows {volume.WindowsVersion})" : "");
        Description = Locked
            ? $"{ExternalDisksViewModel.Size(volume.Size)} · chiffré par BitLocker et verrouillé : déverrouillez-le avec sa clé de récupération pour l'analyser."
            : $"{volume.Kind} · {(volume.FileSystem.Length > 0 ? volume.FileSystem : "sans système de fichiers")} · {ExternalDisksViewModel.Size(volume.Size)}"
                + (volume.FileSystem.Length > 0 && volume.Size > 0 ? $" dont {ExternalDisksViewModel.Size(volume.Free)} libres" : "")
                + (NeedsRepair ? " · marqué « à réparer » par Windows" : "");

        var repairs = new List<RepairButton>();
        if (Locked)
        {
            repairs.Add(new("ACT-EXT-GUIDE-BITLOCKER", "Comment le déverrouiller", Letter));
        }
        else if (Letter.Length > 0 && volume.FileSystem is "NTFS" or "FAT32" or "FAT" or "exFAT")
        {
            repairs.Add(new("ACT-EXT-CHKDSK", "Réparer le système de fichiers", Letter));
        }

        if (IsWindows)
        {
            repairs.Add(new("ACT-EXT-GUIDE-RESCUE", "Récupérer les fichiers d'abord", Letter));
            repairs.Add(new("ACT-EXT-WIN-SFC", "Réparer les fichiers de Windows (SFC)", Letter));
            repairs.Add(new("ACT-EXT-WIN-DISM", "Réparer l'image de Windows (DISM)", Letter));
            repairs.Add(new("ACT-EXT-WIN-BOOT", "Réparer le démarrage", Letter));
            repairs.Add(new("ACT-EXT-WIN-REVERT", "Annuler une mise à jour bloquée", Letter));
            repairs.Add(new("ACT-EXT-WIN-DRIVER", "Retirer un pilote", Letter));
        }

        Repairs = repairs;
    }

    public string Letter { get; }

    public string Title { get; }

    public string Description { get; }

    public bool Locked { get; }

    /// <summary>Un volume que Windows ne sait plus lire compte aussi : c'est là qu'on perd le plus de fichiers.</summary>
    public bool CanRecover => Letter.Length > 0 && !Locked;

    public bool IsWindows { get; }

    public bool NeedsRepair { get; }

    public IReadOnlyList<RepairButton> Repairs { get; }

    public bool HasRepairs => Repairs.Count > 0;

    [ObservableProperty]
    private bool _analyzing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReport))]
    private OfflineReportView? _report;

    public bool HasReport => Report is not null;

    public override string ToString() => Title;
}

public sealed record FindingItem(string Title, string Text, string SeverityLabel, IBrush SeverityBrush, RepairButton? Repair)
{
    public bool HasRepair => Repair is not null;
}

public sealed class OfflineReportView(OfflineWindowsReport report)
{
    public string Title { get; } = $"Diagnostic de {report.Version} sur {report.Letter}";

    public IReadOnlyList<DetailItem> Details { get; } = report.Details.Select(d => new DetailItem(d.Label, d.Value)).ToList();

    public IReadOnlyList<DetailItem> Crashes { get; } = report.Crashes.Select(d => new DetailItem(d.Label, d.Value)).ToList();

    public bool HasCrashes => Crashes.Count > 0;

    public IReadOnlyList<FindingItem> Findings { get; } = report.Findings.Select(f => new FindingItem(
        f.Title,
        f.Text,
        Palette.SeverityLabel(f.Severity),
        ExternalDisksViewModel.Brush(f.Severity),
        f.ActionId.Length > 0 ? new RepairButton(f.ActionId, f.ActionId.Contains("GUIDE", StringComparison.Ordinal) ? "Voir comment faire" : "Lancer cette réparation", report.Letter) : null)).ToList();
}
