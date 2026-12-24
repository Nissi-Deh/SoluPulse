using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>Raccourci de l'accueil vers une tâche courante.</summary>
public sealed record Shortcut(string Title, string Help, Geometry Icon, IRelayCommand Command);

/// <summary>Accueil : score de santé, raccourcis, quatre domaines, valeurs en direct, alertes actives (EF-IHM-01).</summary>
public sealed partial class DashboardViewModel(AgentClient client, MainViewModel main) : PageViewModel
{
    public override string Title => "Accueil";

    /// <summary>Les tâches les plus demandées ; chacune ouvre directement la page qui la fait.</summary>
    public IReadOnlyList<Shortcut> Shortcuts { get; } =
    [
        new("Tester ma connexion", "Débit Internet, en 20 secondes environ", Icons.Speed, new RelayCommand(() => main.Navigate(main.Network))),
        new("Libérer de l'espace", "Voir ce qui prend de la place, puis nettoyer", Icons.Volumes, new RelayCommand(main.ShowDiskSpace)),
        new("Vérifier un disque ou une clé", "Santé, tests, réparation", Icons.Disk, new RelayCommand(() => main.Navigate(main.ExternalDisks))),
        new("Mettre à jour mes logiciels", "Et retirer ceux qui ne servent plus", Icons.Download, new RelayCommand(() => main.Navigate(main.Apps))),
        new("Tester l'écran, le clavier, le son", "Avant un achat ou après une réparation", Icons.Tests, new RelayCommand(() => main.Navigate(main.DeviceTests))),
        new("Revenir en arrière", "Après une installation qui a mal tourné", Icons.Snapshot, new RelayCommand(() => main.Navigate(main.Snapshots))),
    ];

    public ObservableCollection<DomainItem> Domains { get; } = [];

    public ObservableCollection<AlertItem> ActiveAlerts { get; } = [];

    public ObservableCollection<GaugeItem> Live { get; } = [];

    public ObservableCollection<string> SensorIssues { get; } = [];

    [ObservableProperty]
    private string _scoreText = "…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScoreSweep))]
    private double _scoreValue;

    /// <summary>Angle de l'anneau de score : 360° pour 100.</summary>
    public double ScoreSweep => ScoreValue * 3.6;

    [ObservableProperty]
    private IBrush _scoreBrush = new SolidColorBrush(Palette.Unknown);

    [ObservableProperty]
    private string _verdict = "Connexion au service SoluPulse…";

    /// <summary>Le service refuse cette fenêtre : ne pas laisser croire que la connexion est encore en cours.</summary>
    public void ShowRefused() => Verdict = "Score indisponible dans cette fenêtre";

    /// <summary>D'où vient le score : ce qui le fait baisser, et si c'est urgent.</summary>
    [ObservableProperty]
    private string _scoreReason = "";

    [ObservableProperty]
    private string _lastCollection = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiagnosticText), nameof(DiagnosticLabel))]
    private bool _diagnosticRunning;

    /// <summary>Avancement du diagnostic complet, de 0 à 100 ; nul tant que le service ne l'a pas donné.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiagnosticText), nameof(DiagnosticLabel))]
    private double? _diagnosticPercent;

    public string DiagnosticText => DiagnosticPercent is { } percent ? $"Diagnostic en cours : {Math.Floor(percent):0} %" : "Diagnostic en cours : moins de 2 minutes.";

    /// <summary>Texte du bouton du menu : l'avancement se voit de toutes les pages.</summary>
    public string DiagnosticLabel => !DiagnosticRunning ? "Diagnostic complet" : DiagnosticPercent is { } percent ? $"Diagnostic : {Math.Floor(percent):0} %" : "Diagnostic en cours";

    [ObservableProperty]
    private bool _hasAlerts;

    [ObservableProperty]
    private bool _hasSensorIssues;

    [ObservableProperty]
    private bool _hasLive;

    public override Task RefreshAsync() => RunAsync(async () =>
    {
        var status = await client.Api.GetStatusAsync(AgentClient.Empty);
        var alerts = await client.Api.ListAlertsAsync(new ListAlertsRequest());
        Apply(status);
        ActiveAlerts.Clear();
        foreach (var alert in alerts.Alerts.Where(a => a.Treatment.Length == 0))
        {
            ActiveAlerts.Add(new AlertItem(alert));
        }

        HasAlerts = ActiveAlerts.Count > 0;
        await RefreshLiveAsync();
    });

    /// <summary>Met à jour les valeurs en direct ; une erreur ici ne doit pas masquer le reste du tableau de bord.</summary>
    public async Task RefreshLiveAsync()
    {
        try
        {
            var metrics = new MetricValues(await client.Api.GetLiveMetricsAsync(AgentClient.Empty));
            Live.Clear();
            foreach (var gauge in ComponentCards.LiveGauges(metrics))
            {
                Live.Add(gauge);
            }

            HasLive = Live.Count > 0;
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException)
        {
            // Les valeurs précédentes restent affichées jusqu'au prochain relevé.
        }
    }

    internal static string Explain(StatusReply status)
    {
        var tips = status.ActiveAlerts - status.CriticalAlerts - status.AttentionAlerts;
        var reason = (status.CriticalAlerts, status.AttentionAlerts, tips) switch
        {
            (1, _, _) => "1 problème critique fait baisser le score : à régler en premier.",
            ( > 1, _, _) => $"{status.CriticalAlerts} problèmes critiques font baisser le score : à régler en premier.",
            (_, 1, _) => "1 point à surveiller, rien d'urgent.",
            (_, > 1, _) => $"{status.AttentionAlerts} points à surveiller, rien d'urgent.",
            (_, _, 1) => "1 conseil, sans effet sur le score.",
            (_, _, > 1) => $"{tips} conseils, sans effet sur le score.",
            _ => "Rien ne fait baisser le score.",
        };
        return status.SetAsideAlerts switch
        {
            0 => reason,
            1 => reason + "\n1 alerte mise de côté ne compte pas.",
            _ => reason + $"\n{status.SetAsideAlerts} alertes mises de côté ne comptent pas.",
        };
    }

    public void Apply(StatusReply status)
    {
        ScoreValue = status.GlobalScore;
        ScoreText = status.GlobalScore.ToString(Format.French);
        ScoreBrush = new SolidColorBrush(Palette.ForScore(status.GlobalScore));
        Verdict = status switch
        {
            { CriticalAlerts: 0, AttentionAlerts: 0 } => "Votre PC est en bonne santé.",
            { CriticalAlerts: 0 } => "Votre PC va bien, quelques points sont à regarder.",
            { GlobalScore: >= 50 } => "Votre PC a des problèmes à corriger.",
            _ => "Votre PC a des problèmes importants.",
        };
        ScoreReason = Explain(status);
        LastCollection = $"Dernière mesure {Format.Ago(status.LastCollection)} · service {status.AgentVersion}";
        DiagnosticRunning = status.DiagnosticRunning;

        Domains.Clear();
        foreach (var domain in status.Domains)
        {
            Domains.Add(new DomainItem(domain));
        }

        SensorIssues.Clear();
        foreach (var issue in status.SensorIssues)
        {
            SensorIssues.Add(issue.Message);
        }

        HasSensorIssues = SensorIssues.Count > 0;
    }

    partial void OnDiagnosticRunningChanged(bool value)
    {
        DiagnosticPercent = null;
        if (value)
        {
            _ = FollowDiagnosticAsync();
        }
    }

    private async Task FollowDiagnosticAsync()
    {
        while (DiagnosticRunning)
        {
            try
            {
                var progress = await client.Api.GetWorkProgressAsync(new WorkProgressRequest());
                if (DiagnosticRunning && progress.HasDiagnosticPercent)
                {
                    DiagnosticPercent = progress.DiagnosticPercent;
                }
            }
            catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or HttpRequestException)
            {
                DiagnosticPercent = null; // Le texte donne alors la durée habituelle ; on redemandera.
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    [RelayCommand]
    private Task RunDiagnosticAsync() => RunAsync(async () =>
    {
        DiagnosticRunning = true;
        try
        {
            var status = await client.Api.RunDiagnosticAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddMinutes(5));
            Apply(status);
        }
        finally
        {
            DiagnosticRunning = false;
        }

        await RefreshAsync();
    });

    [RelayCommand]
    private Task OpenAlertAsync(AlertItem alert) => main.OpenAlertAsync(alert.Id, fix: false);

    [RelayCommand]
    private void ShowAlerts() => main.Navigate(main.Alerts);

    [RelayCommand]
    private void ShowComputer() => main.Navigate(main.Computer);
}
