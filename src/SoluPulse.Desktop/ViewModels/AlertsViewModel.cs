using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>Alertes et leur fiche explicative, en français simple avec l'explication technique en option (EF-IHM-02).</summary>
public sealed partial class AlertsViewModel(AgentClient client, MainViewModel main) : PageViewModel
{
    public override string Title => "Problèmes à régler";

    public ObservableCollection<AlertItem> Items { get; } = [];

    [ObservableProperty]
    private AlertItem? _selected;

    [ObservableProperty]
    private bool _showResolved;

    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>Montrer aussi les alertes ignorées ou en observation.</summary>
    [ObservableProperty]
    private bool _showSetAside;

    [ObservableProperty]
    private string _setAsideLabel = "";

    [ObservableProperty]
    private bool _hasSetAside;

    /// <summary>Réponse à la dernière demande : « C'est réglé », « Alerte ignorée »…</summary>
    [ObservableProperty]
    private string? _answer;

    [ObservableProperty]
    private IBrush _answerState = Palette.InformationBrush;

    private DateTime _answeredAt;

    /// <summary>La question « Ignorer cette alerte ? » est affichée.</summary>
    [ObservableProperty]
    private bool _confirmingIgnore;

    [ObservableProperty]
    private string _technicianCode = "";

    [ObservableProperty]
    private bool _checking;

    public bool SimpleMode => main.SimpleMode;

    partial void OnShowResolvedChanged(bool value) => _ = RefreshAsync();

    partial void OnShowSetAsideChanged(bool value) => _ = RefreshAsync();

    partial void OnSelectedChanged(AlertItem? value)
    {
        ConfirmingIgnore = false;
        TechnicianCode = "";
    }

    public override Task RefreshAsync() => RunAsync(async () =>
    {
        var selectedId = Selected?.Id;
        var list = await client.Api.ListAlertsAsync(new ListAlertsRequest { IncludeResolved = ShowResolved, Limit = 200 });
        var all = list.Alerts.Select(a => new AlertItem(a) { SimpleMode = main.SimpleMode }).ToList();
        var setAside = all.Count(a => a.SetAside);
        Items.Clear();
        foreach (var alert in all.Where(a => ShowSetAside || !a.SetAside).OrderBy(a => a.SetAside))
        {
            Items.Add(alert);
        }

        IsEmpty = Items.Count == 0;
        HasSetAside = setAside > 0;
        SetAsideLabel = setAside == 1 ? "Afficher aussi l'alerte mise de côté" : $"Afficher aussi les {setAside} alertes mises de côté";
        OnPropertyChanged(nameof(SimpleMode));
        if (DateTime.UtcNow - _answeredAt > TimeSpan.FromMinutes(1))
        {
            Answer = null; // Une réponse d'hier n'a plus de sens quand on revient sur la page.
        }

        Selected = Items.FirstOrDefault(a => a.Id == selectedId) ?? (Items.Count > 0 ? Items[0] : null);
    });

    public async Task<AlertItem?> SelectAsync(string alertId)
    {
        await RefreshAsync();
        var alert = Items.FirstOrDefault(a => a.Id == alertId);
        if (alert is null)
        {
            try
            {
                alert = new AlertItem(await client.Api.GetAlertAsync(new AlertRequest { Id = alertId })) { SimpleMode = main.SimpleMode };
                Items.Insert(0, alert);
            }
            catch (Exception ex)
            {
                Error = AgentClient.Describe(ex);
            }
        }

        Selected = alert;
        return alert;
    }

    [RelayCommand]
    private Task FixAsync(ActionItem action) => main.OpenCorrectionAsync(Selected, action);

    [RelayCommand]
    private Task OpenShortcutAsync(AlertShortcut shortcut) => RunAsync(() => main.OpenShortcutAsync(shortcut.Key));

    /// <summary>« C'est fait, vérifie » : le service refait les mesures ; cela peut durer pour Windows Update.</summary>
    [RelayCommand]
    private async Task CheckAsync()
    {
        if (Selected is not { } alert)
        {
            return;
        }

        Checking = true;
        Answer = null;
        try
        {
            await RunAsync(async () =>
            {
                var reply = await client.Api.CheckAlertAsync(new AlertRequest { Id = alert.Id }, deadline: DateTime.UtcNow.AddMinutes(5));
                var (text, state) = Describe(reply);
                await RefreshAllAsync();
                Say(text, state);
            });
        }
        finally
        {
            Checking = false;
        }
    }

    internal static (string Text, IBrush State) Describe(AlertCheckReply reply) => reply.Result switch
    {
        "resolue" => ("C'est réglé : le problème a disparu. L'alerte est fermée.", Palette.OkBrush),
        "disparue" => ("Ce composant n'est plus dans le PC : l'alerte est fermée.", Palette.OkBrush),
        "observation" => ("C'est noté. SoluPulse surveille : si le problème se reproduit, l'alerte revient aussitôt.", Palette.OkBrush),
        "compteur" => ("Les incidents des derniers jours comptent encore. Si rien ne se reproduit, l'alerte se fermera toute seule.", Palette.InformationBrush),
        "persistante" => ("Le problème est encore là. Suivez les solutions proposées, puis vérifiez de nouveau.", Palette.AttentionBrush),
        _ => ("SoluPulse n'a pas pu le mesurer maintenant. Il réessaiera tout seul.", Palette.InformationBrush),
    };

    [RelayCommand]
    private void AskIgnore() => ConfirmingIgnore = true;

    [RelayCommand]
    private void CancelIgnore() => ConfirmingIgnore = false;

    [RelayCommand]
    private Task IgnoreAsync() => SetIgnoredAsync(true, "Alerte ignorée. Elle reste visible avec « Afficher aussi l'alerte mise de côté ».");

    [RelayCommand]
    private Task RestoreAsync() => SetIgnoredAsync(false, "L'alerte est de nouveau dans la liste et compte dans le score.");

    private Task SetIgnoredAsync(bool ignored, string done) => RunAsync(async () =>
    {
        if (Selected is not { } alert)
        {
            return;
        }

        Answer = null;
        await client.Api.SetAlertIgnoredAsync(new AlertIgnoreRequest { Id = alert.Id, Ignored = ignored, TechnicianCode = TechnicianCode.Trim() });
        await RefreshAllAsync();
        Say(done, Palette.OkBrush);
    });

    private Task RefreshAllAsync() => Task.WhenAll(RefreshAsync(), main.Dashboard.RefreshAsync());

    private void Say(string text, IBrush state)
    {
        _answeredAt = DateTime.UtcNow;
        AnswerState = state;
        Answer = text;
    }
}
