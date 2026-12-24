using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

public sealed partial class UpgradeItem(WingetUpgrade upgrade) : ObservableObject
{
    public WingetUpgrade Upgrade { get; } = upgrade;

    public string Title => Upgrade.Name;

    public string Detail => $"{Upgrade.Version} → {Upgrade.Available}";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _running;
}

public enum AppView
{
    Unused,
    Heaviest,
    All,
}

/// <summary>Un choix de la barre de filtres, avec le nombre d'applications qu'il montre.</summary>
public sealed partial class AppFilter(AppView view, string label) : ObservableObject
{
    public AppView View { get; } = view;

    public string Label { get; } = label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private int _count;

    public string AccessibleName => $"{Loc.T(Label)}, {Count}";
}

/// <summary>Ce dont la page a besoin sur le PC ; remplacé par des faux dans les tests.</summary>
/// <param name="LoadIcon">Fiche du programme, nom de sa clé, côté en pixels.</param>
public sealed record AppsTools(IProgramRegistry Registry, IUninstallLauncher Launcher, UninstallTimings Timings, Func<ProgramEntry, string, int, IconPixels?> LoadIcon)
{
    public static AppsTools Default { get; } = new(new WindowsPrograms(), new WindowsUninstallLauncher(), UninstallTimings.Default, AppIcons.Load);
}

/// <summary>
/// Page « Applications » : celles qui ne servent plus ou prennent de la place, désinstallées par leur propre
/// désinstalleur et suivies jusqu'à leur disparition, et les mises à jour proposées par winget.
/// </summary>
public sealed partial class AppsViewModel(AgentService.AgentServiceClient api, AppsTools? tools = null) : PageViewModel
{
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(200);

    private readonly AppsTools _tools = tools ?? AppsTools.Default;
    private readonly Dictionary<(string Id, int Size), IconPixels?> _icons = [];
    private readonly Dictionary<AppItem, CancellationTokenSource> _waits = [];
    private List<AppItem> _apps = [];
    private int _iconSize = 32;

    /// <summary>Change à chaque lecture : une réponse en retard ne remplace pas une liste plus récente.</summary>
    private int _loading;
    private int _iconRound;

    public override string Title => "Applications";

    /// <summary>Une ligne change d'étape : la vue la garde visible et y ramène le clavier.</summary>
    public event EventHandler<AppItem>? StageChanged;

    /// <summary>Une ligne va être retirée ; la vue passe le clavier à sa voisine.</summary>
    public event EventHandler<AppItem>? Removing;

    // La liste.

    public IReadOnlyList<AppFilter> Filters { get; } =
    [
        new(AppView.Unused, "Inutilisées"),
        new(AppView.Heaviest, "Les plus lourdes"),
        new(AppView.All, "Toutes"),
    ];

    [ObservableProperty]
    private AppFilter? _filter;

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    private ObservableCollection<AppItem> _rows = [];

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _emptyText = "";

    /// <summary>Une liste a été reçue : les filtres et la recherche ont un sens.</summary>
    [ObservableProperty]
    private bool _hasApps;

    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>« Toutes » donnerait d'autres résultats pour cette recherche.</summary>
    [ObservableProperty]
    private bool _canSearchAll;

    /// <summary>Durée habituelle du travail en cours, pour estimer son avancement.</summary>
    [ObservableProperty]
    private double _expectedSeconds = 5;

    public override Task RefreshAsync()
    {
        if (!Busy)
        {
            ExpectedSeconds = 5;
        }

        return RunAsync(LoadAsync);
    }

    [RelayCommand]
    private Task ReloadAsync() => RunAsync(async () =>
    {
        ExpectedSeconds = 30;
        Summary = "Relecture des applications installées…";
        _icons.Clear();
        try
        {
            await api.RefreshApplicationsAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddMinutes(2));
        }
        finally
        {
            Summary = "";
            Show();
        }

        await LoadAsync();
        _ = LoadIconsAsync(again: true);
    });

    [RelayCommand]
    private void SearchAll() => Filter = Filters.First(f => f.View == AppView.All);

    /// <summary>Taille des icônes en pixels, selon l'échelle de l'écran ; donnée par la vue.</summary>
    public void SetIconSize(int pixels)
    {
        if (_iconSize != pixels)
        {
            _iconSize = pixels;
            _ = LoadIconsAsync(again: true);
        }
    }

    partial void OnFilterChanged(AppFilter? value) => Show();

    partial void OnSearchChanged(string value) => Show();

    private async Task LoadAsync()
    {
        var round = ++_loading;
        var inventory = await api.GetInventoryAsync(AgentClient.Empty);
        var snapshot = inventory.Items.FirstOrDefault(i => i.Kind == "applications");
        var facts = snapshot is null ? null : await Task.Run(() => Read(snapshot.Json, _tools.Registry));
        if (round != _loading)
        {
            return;
        }

        if (facts is null)
        {
            _apps = [];
            HasApps = false;
            Rows = [];
            IsEmpty = false;
            Summary = "La liste des applications n'est pas encore prête : le service la prépare dans les minutes qui suivent son démarrage.";
            return;
        }

        var known = _apps.ToDictionary(a => a.Id);
        var apps = new List<AppItem>();
        foreach (var app in facts)
        {
            var item = new AppItem(app) { CheckSeconds = _tools.Timings.Grace.TotalSeconds };
            if (known.Remove(item.Id, out var shown) && (shown.Facts == app || shown.IsActive))
            {
                item = shown; // La même ligne, avec sa désinstallation en cours et son icône.
            }

            apps.Add(item);
        }

        // Une ligne dont la désinstallation finit de s'afficher reste jusqu'à son retrait.
        apps.AddRange(known.Values.Where(a => a.IsWaiting || a.Stage == UninstallStage.Removed));
        _apps = apps;
        Count();
        if (!HasApps)
        {
            HasApps = true; // Première liste : ensuite, le filtre est celui de l'utilisateur.
            Filter = Filters.First(f => f.View == (Filters[0].Count > 0 ? AppView.Unused : AppView.All));
        }

        Show();
        _ = LoadIconsAsync(again: false);
    }

    /// <summary>
    /// Le relevé du service, sans ce qui a été désinstallé depuis : il peut dater de plusieurs heures. L'application lit
    /// aussi, avec les droits de l'utilisateur, si elle saura ouvrir le désinstalleur.
    /// </summary>
    internal static List<AppFacts> Read(string json, IProgramRegistry registry)
    {
        var apps = new List<AppFacts>();
        var ids = new HashSet<(string, string, string)>();
        using var document = JsonDocument.Parse(json);
        foreach (var app in document.RootElement.Items())
        {
            var (name, origin, key) = (app.Str("name") ?? "?", app.Str("origin") ?? "", app.Str("key") ?? "");
            UninstallPlan? plan = null;
            if (WindowsPrograms.IsValid(origin, key))
            {
                try
                {
                    if (registry.Read(origin, key) is not { } entry)
                    {
                        continue;
                    }

                    plan = Uninstaller.Plan(entry, key, name);
                }
                catch (Exception ex) when (ex is InvalidOperationException || Uninstallation.IsUnreadable(ex))
                {
                    // Renommée par une mise à jour, ou illisible : elle reste listée, à désinstaller depuis Windows.
                }
            }

            if (ids.Add((origin, key, name)))
            {
                apps.Add(new AppFacts(
                    name,
                    app.Str("publisher")?.Trim() ?? "",
                    app.Num("sizeMb") is > 0 and var size ? size : null,
                    DateTimeOffset.TryParse(app.Str("lastUsed"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) ? last : null,
                    app.Bool("unused") == true,
                    origin,
                    key,
                    plan is not null,
                    plan?.IsWinget == true));
            }
        }

        return apps;
    }

    private void Count()
    {
        foreach (var filter in Filters)
        {
            filter.Count = _apps.Count(a => Matches(a, filter.View));
        }
    }

    private static bool Matches(AppItem app, AppView view) => view switch
    {
        AppView.Unused => app.Facts.Unused,
        AppView.Heaviest => app.HasSize,
        _ => true,
    };

    private void Show()
    {
        if (!HasApps || Filter is null)
        {
            return;
        }

        var search = Search.Trim();
        bool Found(AppItem app) => search.Length == 0 || Contains(app.Name, search) || Contains(app.Facts.Publisher, search);
        var view = Filter.View;
        var rows = _apps.Where(a => Matches(a, view) && Found(a));
        rows = view == AppView.All
            ? rows.OrderBy(a => a.Name, StringComparer.Create(Format.French, ignoreCase: true))
            : rows.OrderByDescending(a => a.Facts.SizeMb ?? 0).ThenBy(a => a.Name, StringComparer.Create(Format.French, ignoreCase: true));
        var list = rows.ToList();
        if (!list.SequenceEqual(Rows))
        {
            Rows = new ObservableCollection<AppItem>(list); // Sinon la liste ne bouge pas : la lecture en cours n'est pas perdue.
        }

        var elsewhere = search.Length == 0 || view == AppView.All ? 0 : _apps.Count(Found) - list.Count;
        Summary = search.Length == 0 ? Describe(view, _apps.Where(a => Matches(a, view)).ToList())
            : list.Count == 0 ? ""
            : list.Count == 1 ? "1 résultat dans cette liste."
            : $"{list.Count} résultats dans cette liste.";
        IsEmpty = list.Count == 0;
        CanSearchAll = elsewhere > 0;
        EmptyText = !IsEmpty ? ""
            : CanSearchAll ? "Aucun résultat dans cette liste, mais il y en a parmi toutes les applications."
            : search.Length > 0 ? "Aucune application ne porte ce nom."
            : view == AppView.Unused ? "Rien à retirer : toutes ces applications ont servi ces six derniers mois."
            : view == AppView.Heaviest ? "Aucune application n'indique sa taille."
            : "Aucune application trouvée.";
    }

    private static bool Contains(string text, string search) =>
        Format.French.CompareInfo.IndexOf(text, search, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    internal static string Describe(AppView view, IReadOnlyList<AppItem> apps)
    {
        var total = apps.Sum(a => a.Facts.SizeMb ?? 0);
        return (view, apps.Count) switch
        {
            (_, 0) => "",
            (AppView.Unused, 1) => total > 0
                ? $"1 application n'a pas servi depuis plus de six mois. Elle prend environ {AppItem.FormatSize(total)}."
                : "1 application n'a pas servi depuis plus de six mois.",
            (AppView.Unused, _) => total > 0
                ? $"{apps.Count} applications n'ont pas servi depuis plus de six mois. Elles prennent environ {AppItem.FormatSize(total)}."
                : $"{apps.Count} applications n'ont pas servi depuis plus de six mois.",
            (AppView.Heaviest, _) => $"Les plus lourdes d'abord, environ {AppItem.FormatSize(total)} en tout. La taille est celle que chaque logiciel annonce à Windows.",
            (_, 1) => "1 application installée.",
            _ => $"{apps.Count} applications installées, de A à Z.",
        };
    }

    // Les icônes : lues une par une hors du fil de l'interface, dans l'ordre de la liste.

    private async Task LoadIconsAsync(bool again)
    {
        var (round, size) = (++_iconRound, _iconSize);
        foreach (var app in Rows.Concat(_apps).Distinct().Where(a => again || !a.IconRead).ToList())
        {
            if (!_icons.TryGetValue((app.Id, size), out var icon))
            {
                icon = await Task.Run(() => ReadIcon(app.Facts, size));
                if (round != _iconRound)
                {
                    return;
                }

                _icons[(app.Id, size)] = icon;
            }

            app.Icon = icon ?? app.Icon;
            app.IconRead = true;
        }
    }

    private IconPixels? ReadIcon(AppFacts app, int size)
    {
        try
        {
            return WindowsPrograms.IsValid(app.Origin, app.Key) && _tools.Registry.Read(app.Origin, app.Key) is { } entry ? _tools.LoadIcon(entry, app.Key, size) : null;
        }
        catch (Exception ex) when (Uninstallation.IsUnreadable(ex))
        {
            return null;
        }
    }

    // La désinstallation.

    /// <summary>Montre la demande de confirmation sous la ligne. Une seule à la fois.</summary>
    [RelayCommand]
    private void AskUninstall(AppItem item)
    {
        foreach (var other in _apps.Where(a => a.IsConfirming && a != item))
        {
            other.Enter(UninstallStage.None);
        }

        if (!item.IsActive)
        {
            Enter(item, UninstallStage.Confirm);
        }
    }

    [RelayCommand]
    private void Close(AppItem item)
    {
        if (item.IsConfirming || item.CanClose)
        {
            StopWaiting(item);
            Enter(item, UninstallStage.None);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task UninstallAsync(AppItem item)
    {
        if (item.IsWaiting || item.Stage == UninstallStage.Removed)
        {
            return; // Double clic.
        }

        StopWaiting(item);
        using var wait = _waits[item] = new CancellationTokenSource();
        Enter(item, UninstallStage.Starting);
        var result = await new Uninstallation(_tools.Registry, _tools.Launcher, _tools.Timings)
            .RunAsync(item.Facts.Origin, item.Facts.Key, item.Name, phase => Enter(item, StageOf(phase)), wait.Token);
        Forget(item, wait);
        if (result.Removed)
        {
            await RetireAsync(item);
            return;
        }

        item.Keep(result.Reason, result.Expected);
        StageChanged?.Invoke(this, item);
        await WatchAsync(item);
    }

    /// <summary>« Vérifier maintenant » : le désinstalleur reste ouvert, mais la ligne donne tout de suite son résultat.</summary>
    [RelayCommand]
    private void CheckNow(AppItem item) => StopWaiting(item);

    /// <summary>Ouvre les paramètres de Windows, puis surveille la ligne : l'application peut être retirée de là.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenInWindowsAsync(AppItem item)
    {
        try
        {
            _tools.Launcher.OpenWindowsApps();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            item.Keep("Windows n'a pas pu ouvrir ses paramètres. Ouvrez-les depuis le menu Démarrer, puis « Applications ».", declined: false);
            StageChanged?.Invoke(this, item);
            return;
        }

        if (!item.IsActive)
        {
            Enter(item, UninstallStage.InWindows);
        }

        await WatchAsync(item);
    }

    /// <summary>
    /// Une ligne « toujours installée » n'est pas abandonnée : elle est encore regardée quelque temps, car un désinstalleur
    /// lent ou les paramètres de Windows peuvent finir le travail.
    /// </summary>
    private async Task WatchAsync(AppItem item)
    {
        if (!WindowsPrograms.IsValid(item.Facts.Origin, item.Facts.Key))
        {
            return;
        }

        StopWaiting(item);
        using var wait = _waits[item] = new CancellationTokenSource();
        var gone = await new Uninstallation(_tools.Registry, _tools.Launcher, _tools.Timings)
            .WaitUntilGoneAsync(item.Facts.Origin, item.Facts.Key, _tools.Timings.Afterwards, wait.Token);
        var current = Forget(item, wait);
        if (gone && current)
        {
            await RetireAsync(item);
        }
    }

    private async Task RetireAsync(AppItem item)
    {
        Enter(item, UninstallStage.Removed);
        await Task.Delay(_tools.Timings.Farewell);
        Removing?.Invoke(this, item);
        if (Controls.Motion.Enabled && Rows.Contains(item))
        {
            item.Leaving = true;
            await Task.Delay(FadeOut);
        }

        _apps.Remove(item);
        Rows.Remove(item);
        Count();
        Show();
        await AskServiceAsync();
    }

    /// <summary>Le relevé du service est refait en arrière-plan. S'il ne répond pas, la ligne est déjà retirée : rien à signaler.</summary>
    private async Task AskServiceAsync()
    {
        try
        {
            await api.RefreshApplicationsAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddMinutes(2));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is RpcException or IOException or HttpRequestException or JsonException)
        {
            // La page se relira à la prochaine visite, sans cette application : sa clé n'existe plus.
        }
    }

    private void Enter(AppItem item, UninstallStage stage)
    {
        item.Enter(stage);
        StageChanged?.Invoke(this, item);
    }

    private void StopWaiting(AppItem item)
    {
        if (_waits.Remove(item, out var wait))
        {
            wait.Cancel();
        }
    }

    /// <returns>Vrai si cette attente n'a pas été remplacée ni arrêtée.</returns>
    private bool Forget(AppItem item, CancellationTokenSource wait)
    {
        if (_waits.TryGetValue(item, out var current) && current == wait)
        {
            _waits.Remove(item);
            return true;
        }

        return false;
    }

    private static UninstallStage StageOf(UninstallPhase phase) => phase switch
    {
        UninstallPhase.Starting => UninstallStage.Starting,
        UninstallPhase.Open => UninstallStage.Open,
        UninstallPhase.Elsewhere => UninstallStage.Elsewhere,
        UninstallPhase.Winget => UninstallStage.Winget,
        _ => UninstallStage.Checking,
    };

    // Les mises à jour.

    public ObservableCollection<UpgradeItem> Upgrades { get; } = [];

    [ObservableProperty]
    private string _upgradesStatus = "Les logiciels à jour reçoivent les correctifs de sécurité.";

    /// <summary>Une recherche ou une mise à jour est en cours : winget n'en fait qu'une à la fois.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchUpgradesCommand), nameof(UpgradeCommand))]
    private bool _upgrading;

    private bool CanUseWinget => !Upgrading;

    [RelayCommand(CanExecute = nameof(CanUseWinget))]
    private async Task SearchUpgradesAsync()
    {
        Upgrading = true;
        UpgradesStatus = "Recherche des mises à jour (jusqu'à une minute)…";
        try
        {
            var upgrades = await Winget.ListAsync(CancellationToken.None);
            Upgrades.Clear();
            foreach (var upgrade in upgrades)
            {
                Upgrades.Add(new UpgradeItem(upgrade));
            }

            UpgradesStatus = upgrades.Count switch
            {
                0 => "Tous vos logiciels connus de winget sont à jour.",
                1 => "1 logiciel peut être mis à jour.",
                _ => $"{upgrades.Count} logiciels peuvent être mis à jour.",
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            UpgradesStatus = ex.Message;
        }
        finally
        {
            Upgrading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseWinget))]
    private async Task UpgradeAsync(UpgradeItem item)
    {
        Upgrading = true;
        item.Running = true;
        item.Status = "Mise à jour en cours…";
        try
        {
            var (success, message) = await Winget.UpgradeAsync(item.Upgrade, CancellationToken.None);
            item.Status = message;
            if (success)
            {
                Upgrades.Remove(item);
                UpgradesStatus = message;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            item.Status = ex.Message;
        }
        finally
        {
            item.Running = false;
            Upgrading = false;
        }
    }
}
