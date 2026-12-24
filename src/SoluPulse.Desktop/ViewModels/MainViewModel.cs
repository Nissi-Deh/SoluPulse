using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

public abstract partial class PageViewModel : ObservableObject
{
    public abstract string Title { get; }

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private bool _busy;

    /// <summary>Début du travail en cours, pour en estimer l'avancement.</summary>
    [ObservableProperty]
    private long _busySince;

    private int _works;

    public abstract Task RefreshAsync();

    /// <summary>L'utilisateur passe à une autre page.</summary>
    public virtual void Leave()
    {
    }

    protected async Task RunAsync(Func<Task> work)
    {
        // Une relecture de la page pendant un long travail ne doit pas le faire passer pour fini.
        if (_works++ == 0)
        {
            BusySince = Environment.TickCount64;
            Busy = true;
        }

        Error = null;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Error = AgentClient.Describe(ex);
        }
        finally
        {
            Busy = --_works > 0;
        }
    }
}

/// <summary>
/// Une entrée du menu : ce qu'on y trouve (<paramref name="Title"/>), ce qu'on peut y faire (<paramref name="Help"/>),
/// et le nom de sa famille sur la première entrée de chacune.
/// </summary>
public sealed record NavigationItem(string Title, string Help, Avalonia.Media.Geometry Icon, PageViewModel Page, string Group = "")
{
    public bool HasGroup => Group.Length > 0;
}

/// <summary>Fenêtre principale : navigation, connexion au service, notifications, ouverture des fiches.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly AgentClient _client;
    private readonly NotificationService _notifications;
    private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private SettingsReply? _settings;

    public MainViewModel(AgentClient client, NotificationService notifications)
    {
        _client = client;
        _notifications = notifications;
        Dashboard = new DashboardViewModel(client, this);
        Computer = new ComputerViewModel(client, this);
        Alerts = new AlertsViewModel(client, this);
        History = new HistoryViewModel(client);
        Journal = new JournalViewModel(client);
        Inventory = new InventoryViewModel(client);
        Snapshots = new SnapshotsViewModel(client, this);
        Network = new NetworkViewModel(client);
        DeviceTests = new DeviceTestsViewModel(client);
        ExternalDisks = new ExternalDisksViewModel(client, this);
        Recovery = new RecoveryViewModel(client.Api, () => Navigate(Settings!));
        Apps = new AppsViewModel(client.Api);
        Settings = new SettingsViewModel(client, this);
        Navigation =
        [
            // Les règles citent les pages « Mon PC » et « Applications » : ces deux noms ne changent pas sans elles.
            new("Accueil", "La santé de votre PC", Icons.Dashboard, Dashboard),
            new("Problèmes à régler", "Alertes et corrections", Icons.Alert, Alerts),
            new("Mon PC", "Composants et place libre", Icons.Computer, Computer),
            new("Internet et Wi-Fi", "Tester, voir qui est connecté", Icons.Network, Network, "TESTER ET ENTRETENIR"),
            new("Applications", "Mettre à jour, désinstaller", Icons.Apps, Apps),
            new("Tester le matériel", "Écran, clavier, son, caméra", Icons.Tests, DeviceTests),
            new("Disques et clés USB", "Tester, réparer un Windows", Icons.Disk, ExternalDisks),
            new("Fichiers supprimés", "Les retrouver et les copier", Icons.Recovery, Recovery),
            new("Corrections effectuées", "Journal : voir et annuler", Icons.Journal, Journal, "SUIVRE ET REVENIR EN ARRIÈRE"),
            new("Revenir en arrière", "Remettre Windows comme avant", Icons.Snapshot, Snapshots),
            new("Évolution des mesures", "Courbes jour après jour", Icons.History, History),
            new("Détails de Windows", "Démarrage, services, pannes", Icons.Inventory, Inventory, "RÉGLAGES ET DÉTAILS"),
            new("Paramètres", "Notifications, langue, seuils", Icons.Settings, Settings),
        ];
        _selectedNavigation = Navigation[0];
        Tour = new TourViewModel(() => Navigate(Dashboard), () => RunDiagnosticCommand.ExecuteAsync(null), TourViewModel.DefaultMarker);

        // Valeurs en direct du tableau de bord : relues tant qu'il est affiché et que la fenêtre est ouverte.
        _liveTimer.Tick += (_, _) =>
        {
            if (Connected && WindowVisible && CurrentPage == Dashboard)
            {
                _ = Dashboard.RefreshLiveAsync();
            }
        };
        _liveTimer.Start();

        client.EventReceived += (_, e) => Dispatcher.UIThread.Post(() => OnAgentEvent(e));
        client.ConnectionChanged += (_, connected) => Dispatcher.UIThread.Post(() => OnConnectionChanged(connected));
        client.ConnectionFailed += (_, failure) => Dispatcher.UIThread.Post(() => OnConnectionFailed(failure));
        notifications.Activated += (_, activation) => Dispatcher.UIThread.Post(() => _ = OpenAlertAsync(activation.AlertId, activation.Action == NotificationService.FixAction));
    }

    public TourViewModel Tour { get; }

    /// <summary>L'animation du logo joue une fois, à la première ouverture depuis le démarrage de l'application, et jamais devant une alerte.</summary>
    public bool Intro { get; set; } = true;

    public DashboardViewModel Dashboard { get; }

    public ComputerViewModel Computer { get; }

    public AlertsViewModel Alerts { get; }

    public HistoryViewModel History { get; }

    public JournalViewModel Journal { get; }

    public InventoryViewModel Inventory { get; }

    public SnapshotsViewModel Snapshots { get; }

    public NetworkViewModel Network { get; }

    public ExternalDisksViewModel ExternalDisks { get; }

    public RecoveryViewModel Recovery { get; }

    public DeviceTestsViewModel DeviceTests { get; }

    public AppsViewModel Apps { get; }

    public SettingsViewModel Settings { get; }

    public IReadOnlyList<NavigationItem> Navigation { get; }

    public ObservableCollection<string> Toasts { get; } = [];

    /// <summary>Ouvre la fiche de correction dans une fenêtre modale ; fourni par la vue.</summary>
    public Func<CorrectionViewModel, Task>? ShowCorrection { get; set; }

    /// <summary>Ouvre une petite fenêtre (programmes gourmands, redémarrage) ; fourni par la vue.</summary>
    public Func<AlertToolViewModel, Task>? ShowTool { get; set; }

    /// <summary>Ramène la fenêtre au premier plan ; fourni par l'application.</summary>
    public Action? BringToFront { get; set; }

    public event EventHandler<StatusReply>? StatusChanged;

    [ObservableProperty]
    private NavigationItem _selectedNavigation;

    [ObservableProperty]
    private bool _connected;

    [ObservableProperty]
    private bool _disconnected = true;

    /// <summary>Cause de la coupure, affichée dans le bandeau et en bas du menu.</summary>
    [ObservableProperty]
    private ConnectionFailure _failure = ConnectionFailure.NotResponding;

    public PageViewModel CurrentPage => SelectedNavigation.Page;

    /// <summary>Faux quand l'application tourne dans la zone de notification ; fourni par la fenêtre.</summary>
    public bool WindowVisible { get; set; } = true;

    partial void OnSelectedNavigationChanged(NavigationItem? oldValue, NavigationItem newValue)
    {
        oldValue?.Page.Leave();
        OnPropertyChanged(nameof(CurrentPage));
        _ = newValue.Page.RefreshAsync();
    }

    public void Navigate(PageViewModel page) => SelectedNavigation = Navigation.First(n => n.Page == page);

    /// <summary>« Libérer de l'espace » : la page « Mon PC », ouverte sur la fiche de l'espace disque.</summary>
    public void ShowDiskSpace()
    {
        Computer.OpenOnDiskSpace = true;
        Navigate(Computer);
    }

    /// <summary>« Retrouver des fichiers supprimés » : la page, avec ce support déjà choisi.</summary>
    /// <param name="letter">« E: »</param>
    public void ShowRecovery(string letter)
    {
        Recovery.Open(letter);
        Navigate(Recovery);
    }

    /// <summary>Ouvre la fiche d'une correction du catalogue, sans passer par une alerte.</summary>
    public async Task OpenActionAsync(string actionId)
    {
        var actions = await _client.Api.ListActionsAsync(AgentClient.Empty);
        if (actions.Actions.FirstOrDefault(a => a.Id == actionId) is not { } action)
        {
            throw new InvalidOperationException("Cette version du service ne connaît pas cette correction.");
        }

        await OpenCorrectionAsync(null, new ActionItem(action));
    }

    /// <summary>Le bouton d'une alerte : une page, une petite fenêtre ou un réglage de Windows.</summary>
    public async Task OpenShortcutAsync(string key)
    {
        switch (key)
        {
            case "applications":
                Navigate(Apps);
                break;
            case "espace":
                ShowDiskSpace();
                break;
            case "internet":
                Navigate(Network);
                break;
            case "programmes" when ShowTool is not null:
                await ShowTool(new ProgramsViewModel());
                break;
            case "redemarrer" when ShowTool is not null:
                await ShowTool(new RestartViewModel());
                break;
            default:
                AlertShortcuts.OpenWindows(key);
                break;
        }
    }

    public async Task OpenAlertAsync(string alertId, bool fix)
    {
        Tour.Postpone();
        Intro = false;
        BringToFront?.Invoke();
        Navigate(Alerts);
        var alert = await Alerts.SelectAsync(alertId);
        if (fix && alert?.Corrections.FirstOrDefault(c => !c.Info.Guide) is { } action)
        {
            await OpenCorrectionAsync(alert, action);
        }
        else if (fix && alert is { Corrections.Count: > 0 })
        {
            await OpenCorrectionAsync(alert, alert.Corrections[0]);
        }
    }

    public async Task OpenCorrectionAsync(AlertItem? alert, ActionItem action, IReadOnlyDictionary<string, string>? presets = null)
    {
        if (ShowCorrection is null)
        {
            return;
        }

        var correction = new CorrectionViewModel(_client, action.Info, alert?.Id, presets);
        await ShowCorrection(correction);
        if (correction.Completed)
        {
            await Task.WhenAll(Dashboard.RefreshAsync(), Alerts.RefreshAsync(), Journal.RefreshAsync());
        }
    }

    [RelayCommand]
    private async Task RunDiagnosticAsync()
    {
        Navigate(Dashboard);
        await Dashboard.RunDiagnosticCommand.ExecuteAsync(null);
    }

    public void ApplySettings(SettingsReply settings) => _settings = settings;

    /// <summary>Mode simplifié (« PC d'un proche ») : explications techniques masquées, corrections à risque réservées au technicien.</summary>
    public bool SimpleMode => _settings?.SimpleMode == true;

    private void OnConnectionChanged(bool connected)
    {
        Connected = connected;
        Disconnected = !connected;
        if (connected)
        {
            _ = LoadSettingsAsync();
            _ = CurrentPage.RefreshAsync();
        }
    }

    private void OnConnectionFailed(ConnectionFailure failure)
    {
        Failure = failure;
        if (failure.Refused)
        {
            Dashboard.ShowRefused();
        }
    }

    private void OnAgentEvent(AgentEvent agentEvent)
    {
        switch (agentEvent.Kind)
        {
            case "etat" when agentEvent.Status is not null:
                Dashboard.Apply(agentEvent.Status);
                StatusChanged?.Invoke(this, agentEvent.Status);
                if (CurrentPage == Dashboard)
                {
                    _ = Dashboard.RefreshLiveAsync();
                }

                break;
            case "alerte_ouverte" or "alerte_revenue" when agentEvent.Alert is not null:
                if (ShouldNotify(agentEvent.Alert))
                {
                    _notifications.ShowAlert(agentEvent.Alert, again: agentEvent.Kind == "alerte_revenue");
                }

                _ = Dashboard.RefreshAsync();
                _ = Alerts.RefreshAsync();
                break;
            case "alerte_resolue":
                _ = Dashboard.RefreshAsync();
                _ = Alerts.RefreshAsync();
                break;
            case "resume":
                _ = ShowWeeklySummaryAsync();
                break;
        }
    }

    private bool ShouldNotify(AlertInfo alert)
    {
        if (_settings is { NotificationsEnabled: false })
        {
            return false;
        }

        static int Rank(string severity) => severity switch { "critique" => 2, "attention" => 1, _ => 0 };
        return Rank(alert.Severity) >= Rank(_settings?.NotificationMinSeverity ?? "attention");
    }

    private async Task ShowWeeklySummaryAsync()
    {
        try
        {
            if (_settings is not { NotificationsEnabled: false })
            {
                NotificationService.ShowSummary(await _client.Api.GetWeeklySummaryAsync(AgentClient.Empty));
            }
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException)
        {
            // Le résumé sera proposé à la prochaine connexion.
        }
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            _settings = await _client.Api.GetSettingsAsync(AgentClient.Empty);
            await ShowWeeklySummaryAsync();
            if (_settings.NotificationsEnabled)
            {
                NotificationService.ShowUpdate(await _client.Api.GetUpdateInfoAsync(AgentClient.Empty));
            }
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException)
        {
            // Les paramètres par défaut s'appliquent jusqu'à la prochaine connexion.
        }
    }
}
