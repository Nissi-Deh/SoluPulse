using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>
/// La fiche de correction (EF-COR-01, EF-COR-02) : actions prévues, risque, durée, redémarrage,
/// réversibilité, puis validation explicite. Le service ne délivre le jeton d'exécution qu'à
/// l'affichage de la fiche ; sans clic sur « Valider », rien n'est exécuté.
/// </summary>
public sealed partial class CorrectionViewModel : ObservableObject
{
    private readonly AgentClient _client;
    private readonly string? _alertId;
    private string? _token;
    private readonly IReadOnlyDictionary<string, string>? _presets;

    /// <param name="presets">Valeurs déjà choisies (par exemple le disque sur lequel on a cliqué), si elles sont proposées.</param>
    public CorrectionViewModel(AgentClient client, ActionInfo action, string? alertId, IReadOnlyDictionary<string, string>? presets = null)
    {
        _client = client;
        _alertId = alertId;
        _presets = presets;
        Action = action;
        Steps = action.Steps.ToList();
        RiskText = action.Guide ? "Aucun : rien n'est modifié sur votre PC" : ActionItem.Risk(action.Risk);
        DurationText = Format.Duration(action.EstimatedSeconds);
        RebootText = action.RequiresReboot ? "Oui, pour terminer la correction" : "Non";
        ReversibleText = action.Guide ? "Sans objet"
            : action.Reversible ? "Oui : un bouton « Annuler » restera disponible dans le journal"
            : "Non : cette opération ne peut pas être annulée";
        RestorePointText = !action.RestorePoint ? ""
            : action.RestorePointMandatory ? "Un point de restauration Windows sera créé avant ; sans lui, rien ne sera modifié."
            : "Un point de restauration Windows sera créé avant, si la protection du système est active.";
        ConfirmLabel = action.Guide ? "J'ai compris" : "Valider la correction";
        NeedsTechnician = action.TechnicianOnly;
        Parameters = new ObservableCollection<ParameterItem>(action.ParameterNames.Select(n => new ParameterItem(n, action.MultiChoiceParameters.Contains(n))));
        foreach (var parameter in Parameters)
        {
            parameter.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ParameterItem.Value))
                {
                    _ = PrepareSoonAsync();
                }
            };
        }
    }

    private int _pendingPrepare;
    private int _prepareVersion;

    /// <summary>Les cases cochées à la suite sont regroupées : une seule estimation après la dernière.</summary>
    private async Task PrepareSoonAsync()
    {
        var version = ++_pendingPrepare;
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        if (version == _pendingPrepare)
        {
            await PrepareAsync();
        }
    }

    public ActionInfo Action { get; }

    public string Title => Action.Title;

    public string Description => Action.Description;

    public IReadOnlyList<string> Steps { get; }

    public string RiskText { get; }

    public string DurationText { get; }

    public string RebootText { get; }

    public string ReversibleText { get; }

    public string RestorePointText { get; }

    public bool HasRestorePoint => RestorePointText.Length > 0;

    public string ConfirmLabel { get; }

    public ObservableCollection<ParameterItem> Parameters { get; }

    /// <summary>Mode simplifié : la correction est réservée au technicien, qui saisit son code.</summary>
    public bool NeedsTechnician { get; }

    [ObservableProperty]
    private string _technicianCode = "";

    [ObservableProperty]
    private bool _unlocked;

    public bool Locked => NeedsTechnician && !Unlocked;

    partial void OnUnlockedChanged(bool value) => OnPropertyChanged(nameof(Locked));

    /// <summary>Le technicien a saisi son code : le service le vérifie en préparant la fiche.</summary>
    [RelayCommand]
    private async Task UnlockAsync()
    {
        Unlocked = true;
        await PrepareAsync();
        if (!Ready)
        {
            Unlocked = false;
        }
    }

    public bool HasParameters => Parameters.Count > 0;

    public bool Completed { get; private set; }

    public event EventHandler? CloseRequested;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _ready;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    [NotifyPropertyChangedFor(nameof(Working))]
    private bool _running;

    /// <summary>Une autre correction doit d'abord finir : rien n'avance encore ici.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Working))]
    private bool _waiting;

    public bool Working => Running && !Waiting;

    [ObservableProperty]
    private string _step = "";

    /// <summary>Pourcentage donné par l'outil Windows ; NaN quand il n'en donne pas.</summary>
    [ObservableProperty]
    private double _percent = double.NaN;

    [ObservableProperty]
    private string _elapsed = "";

    [ObservableProperty]
    private bool _finished;

    [ObservableProperty]
    private string _estimate = "";

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _resultMessage = "";

    [ObservableProperty]
    private bool _success;

    /// <summary>Lecture des choix possibles, puis estimation : le service mesure parfois des dossiers entiers.</summary>
    [ObservableProperty]
    private bool _preparing;

    public async Task InitializeAsync()
    {
        Preparing = HasParameters;
        try
        {
            foreach (var parameter in Parameters)
            {
                var choices = await _client.Api.GetActionChoicesAsync(new ChoicesRequest { ActionId = Action.Id, Parameter = parameter.Name });
                parameter.Choices = choices.Choices.ToList();
                if (parameter.IsSingle && _presets?.GetValueOrDefault(parameter.Name) is { Length: > 0 } preset)
                {
                    parameter.Selected = parameter.Choices.FirstOrDefault(c => c.Value == preset);
                }
                if (parameter.Choices.Count == 0)
                {
                    Error = $"Aucun choix disponible pour « {parameter.Label} » : le problème a peut-être déjà disparu.";
                }
            }
        }
        catch (Exception ex)
        {
            Error = AgentClient.Describe(ex);
            return;
        }
        finally
        {
            Preparing = false;
        }

        if (!HasParameters && !NeedsTechnician)
        {
            await PrepareAsync();
        }
    }

    private async Task PrepareAsync()
    {
        var version = ++_prepareVersion;
        Ready = false;
        await ReleaseTokenAsync();
        if (Parameters.Any(p => p.Value is null) || Locked)
        {
            Estimate = "";
            Preparing = false;
            return;
        }

        Estimate = "Estimation en cours…";
        Preparing = true;
        try
        {
            var request = new PrepareRequest { ActionId = Action.Id, AlertId = _alertId ?? "", TechnicianCode = TechnicianCode.Trim() };
            foreach (var parameter in Parameters)
            {
                request.Parameters[parameter.Name] = parameter.Value!;
            }

            var card = await _client.Api.PrepareCorrectionAsync(request);
            if (version != _prepareVersion)
            {
                // Le choix a changé pendant l'estimation : cette fiche est périmée.
                await CancelTokenAsync(card.Token);
                return;
            }

            _token = card.Token;
            Estimate = card.Estimate;
            Error = null;
            Ready = true;
        }
        catch (Exception ex)
        {
            if (version == _prepareVersion)
            {
                Estimate = "";
                Error = AgentClient.Describe(ex);
            }
        }
        finally
        {
            if (version == _prepareVersion)
            {
                Preparing = false;
            }
        }
    }

    private bool CanConfirm() => Ready && !Running && _token is not null;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        Running = true;
        Error = null;
        using var finished = new CancellationTokenSource();
        var token = _token!;
        _ = FollowAsync(token, finished.Token);
        try
        {
            _token = null;
            var reply = await _client.Api.ConfirmCorrectionAsync(new TokenRequest { Token = token }, deadline: DateTime.UtcNow.AddHours(3));
            Completed = true;
            Success = reply.State == "Reussie";
            ResultMessage = reply.Message
                + (reply.Verification switch
                {
                    "Resolue" => "\nVérification : le problème est résolu.",
                    "Observation" => "\nEn observation : si le problème se reproduit, l'alerte revient aussitôt.",
                    "Persistante" => "\nVérification : le problème est toujours présent.",
                    _ => "",
                })
                + (reply.RequiresReboot ? "\nRedémarrez le PC pour terminer." : "");
            Finished = true;
        }
        catch (Exception ex)
        {
            Error = AgentClient.Describe(ex);
        }
        finally
        {
            await finished.CancelAsync();
            Running = false;
        }
    }

    /// <summary>Demande chaque seconde au service où en est la correction, jusqu'à sa réponse finale.</summary>
    private async Task FollowAsync(string token, CancellationToken finished)
    {
        var started = Environment.TickCount64;
        Step = "Préparation";
        while (!finished.IsCancellationRequested)
        {
            var minutes = (Environment.TickCount64 - started) / 60_000;
            Elapsed = $"{(minutes < 1 ? "Commencé à l'instant" : $"Commencé il y a {minutes} min")} · durée habituelle : {DurationText}";
            try
            {
                var progress = await _client.Api.GetWorkProgressAsync(new WorkProgressRequest { Token = token }, cancellationToken: finished);
                Waiting = progress.Waiting;
                Percent = progress.HasCorrectionPercent ? progress.CorrectionPercent : double.NaN;
                Step = progress.Waiting ? "En attente : une autre correction doit d'abord se terminer." : progress.Step.Length > 0 ? progress.Step : Step;
            }
            catch (Exception ex) when (ex is OperationCanceledException || finished.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or HttpRequestException)
            {
                Percent = double.NaN; // L'avancement est un confort : la correction continue, on redemandera.
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), finished);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [RelayCommand]
    private async Task CloseAsync()
    {
        if (Running)
        {
            return;
        }

        await ReleaseTokenAsync();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Fiche fermée sans validation : le jeton est détruit côté service et le refus journalisé.</summary>
    public async Task ReleaseTokenAsync()
    {
        if (_token is { } token)
        {
            _token = null;
            await CancelTokenAsync(token);
        }
    }

    private async Task CancelTokenAsync(string token)
    {
        try
        {
            await _client.Api.CancelCorrectionAsync(new TokenRequest { Token = token });
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException)
        {
            // Le jeton expirera de lui-même.
        }
    }
}
