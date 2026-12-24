using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.ViewModels;

/// <summary>Petite fenêtre ouverte depuis une alerte.</summary>
public abstract partial class AlertToolViewModel : ObservableObject
{
    public event EventHandler? CloseRequested;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _busy;

    public virtual Task InitializeAsync() => Task.CompletedTask;

    [RelayCommand]
    protected void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    protected async Task RunAsync(Func<Task> work)
    {
        Busy = true;
        Error = null;
        Message = null;
        try
        {
            await work();
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
        }
    }
}

public sealed class ProgramItem(RunningProgram program)
{
    public RunningProgram Program { get; } = program;

    public string Name { get; } = program.Name;

    public string Usage { get; } = $"Processeur {program.CpuPercent.ToString("0.#", Format.French)} % · mémoire {program.MemoryMb.ToString("N0", Format.French)} Mo";

    public bool CanClose { get; } = program.CanClose;

    public bool Background => !CanClose;
}

/// <summary>Les programmes qui travaillent le plus, avec un bouton « Fermer ».</summary>
public sealed partial class ProgramsViewModel : AlertToolViewModel
{
    public ObservableCollection<ProgramItem> Programs { get; } = [];

    public override Task InitializeAsync() => RunAsync(LoadAsync);

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(LoadAsync);

    [RelayCommand]
    private Task CloseProgramAsync(ProgramItem item) => RunAsync(async () =>
    {
        var closed = await Task.Run(() => ProgramUsage.CloseAsync(item.Program.Process, CancellationToken.None));
        await LoadAsync();
        Message = closed
            ? $"{item.Name} est fermé."
            : $"{item.Name} est encore ouvert : regardez sa fenêtre, il demande peut-être d'enregistrer.";
    });

    private async Task LoadAsync()
    {
        var programs = await Task.Run(() => ProgramUsage.BusiestAsync(8, CancellationToken.None));
        Programs.Clear();
        foreach (var program in programs)
        {
            Programs.Add(new ProgramItem(program));
        }
    }
}

/// <summary>Redémarrer maintenant, dans une heure ou ce soir.</summary>
public sealed partial class RestartViewModel : AlertToolViewModel
{
    /// <summary>Après 21 h 45, « ce soir à 22 h » n'a plus d'intérêt.</summary>
    public bool EveningPossible { get; } = Restart.UntilEvening(DateTime.Now) is not null;

    [RelayCommand]
    private Task NowAsync() => RunAsync(() => Task.Run(() => Restart.Schedule(TimeSpan.Zero)));

    [RelayCommand]
    private Task InOneHourAsync() => ScheduleAsync(TimeSpan.FromHours(1));

    [RelayCommand]
    private Task EveningAsync() => ScheduleAsync(Restart.UntilEvening(DateTime.Now) ?? TimeSpan.FromHours(1));

    [RelayCommand]
    private Task CancelAsync() => RunAsync(async () =>
    {
        await Task.Run(Restart.Cancel);
        Message = "Le redémarrage prévu est annulé.";
    });

    private Task ScheduleAsync(TimeSpan delay) => RunAsync(async () =>
    {
        await Task.Run(() => Restart.Schedule(delay));
        Message = $"Le PC redémarrera à {DateTime.Now.Add(delay).ToString("HH:mm", Format.French)}. Enregistrez vos fichiers avant.";
    });
}
