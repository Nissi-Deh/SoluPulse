using Microsoft.Extensions.DependencyInjection;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core.Collection;
using SoluPulse.Core.Corrections;
using static SoluPulse.Agent.Tests.Support.Callers;

namespace SoluPulse.Agent.Tests;

/// <summary>L'avancement montré pendant l'attente : chacun ne voit que celui de la correction qu'il suit.</summary>
public sealed class WorkProgressTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly FakeAction _first = FakeAction.Create("TEST-A");
    private readonly FakeAction _second = FakeAction.Create("TEST-B");
    private TestAgent _agent = null!;

    public async Task InitializeAsync() => _agent = await TestAgent.StartAsync(_first, _second);

    public async Task DisposeAsync() => await _agent.DisposeAsync();

    [Fact]
    public async Task NothingIsShownWhenNothingRuns() => Assert.Equal(new Shown(), await ProgressAsync(Alice));

    [Fact]
    public async Task OnlyTheAuthorWithTheTokenSeesTheStepAndThePercentage()
    {
        var held = new HeldWork(_first);
        var (token, running) = await StartAsync(_first);
        var progress = await held.Started.WaitAsync(Limit);

        // L'outil n'a encore rien donné : l'étape seule, sans un 0 % inventé.
        Assert.Equal(new Shown(Step: "Correction en cours"), await ProgressAsync(Alice, token));

        progress.Report(42.5);
        Assert.Equal(new Shown(Step: "Correction en cours", Correction: 42.5), await ProgressAsync(Alice, token));
        Assert.Equal(new Shown(Waiting: true), await ProgressAsync(Bob, token));
        Assert.Equal(new Shown(Waiting: true), await ProgressAsync(Alice));

        held.Finish();
        Assert.Equal(ExecutionState.Reussie, (await running.WaitAsync(Limit)).State);
        Assert.Equal(new Shown(), await ProgressAsync(Alice, token));
        Assert.Equal(new Shown(), await ProgressAsync(Bob, token));
    }

    [Fact]
    public async Task ASecondCorrectionOfTheSameUserWaitsForItsTurn()
    {
        var firstWork = new HeldWork(_first);
        var secondWork = new HeldWork(_second);
        var (firstToken, first) = await StartAsync(_first);
        (await firstWork.Started.WaitAsync(Limit)).Report(42.5);
        var (secondToken, second) = await StartAsync(_second);

        Assert.Equal(new Shown(Step: "Correction en cours", Correction: 42.5), await ProgressAsync(Alice, firstToken));
        Assert.Equal(new Shown(Waiting: true), await ProgressAsync(Alice, secondToken));
        Assert.Equal(0, _second.Executions);

        firstWork.Finish();
        await first.WaitAsync(Limit);
        await secondWork.Started.WaitAsync(Limit);
        Assert.Equal(new Shown(Step: "Correction en cours"), await ProgressAsync(Alice, secondToken));
        Assert.Equal(new Shown(Waiting: true), await ProgressAsync(Alice, firstToken));

        secondWork.Finish();
        await second.WaitAsync(Limit);
    }

    [Fact]
    public async Task TheFullDiagnosticAdvancesWithEachCollectorUpToTheEnd()
    {
        var failing = new HeldCollector("test-panne", TimeSpan.FromMinutes(1));
        var slow = new HeldCollector("test-lent", TimeSpan.FromHours(1));
        var daily = new HeldCollector("test-quotidien", TimeSpan.FromHours(24));
        var state = _agent.Get<AgentState>();
        using var runner = ActivatorUtilities.CreateInstance<DiagnosticRunner>(_agent.Get<IServiceProvider>(), new List<ICollector> { failing, slow, daily });

        var run = runner.RunFullDiagnosticAsync(CancellationToken.None);
        await WaitAsync(() => state.DiagnosticRunning);
        Assert.Equal(new Shown(Diagnostic: 0), await ProgressAsync(Alice));

        // Un collecteur en panne est terminé lui aussi : il ne bloque pas l'avancement.
        failing.Result.SetException(new InvalidOperationException("capteur absent"));
        await WaitAsync(() => state.DiagnosticPercent > 0);
        Assert.Equal(new Shown(Diagnostic: 50), await ProgressAsync(Bob));

        slow.Result.SetResult(CollectorResult.Empty);
        await run.WaitAsync(Limit);
        Assert.Equal(100, state.DiagnosticPercent);
        Assert.Equal(0, daily.Runs);
        Assert.Equal(new Shown(), await ProgressAsync(Alice));
    }

    [Fact]
    public async Task SimultaneousCollectorsNeverMoveTheDiagnosticBack()
    {
        const int Workers = 4;
        const int Each = 2_000_000;
        var state = new AgentState();
        state.BeginDiagnostic(Workers * Each);
        var finished = false;
        var drops = 0;
        using var together = new Barrier(Workers); // Sans départ commun, ils se suivraient au lieu de se chevaucher.
        var reader = Task.Run(() =>
        {
            var previous = 0d;
            while (!Volatile.Read(ref finished))
            {
                var percent = state.DiagnosticPercent;
                drops += percent < previous ? 1 : 0;
                previous = percent;
            }
        });

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Factory.StartNew(() =>
        {
            together.SignalAndWait();
            for (var i = 0; i < Each; i++)
            {
                state.CollectorDone();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Volatile.Write(ref finished, true);
        await reader;

        Assert.Equal(0, drops);
        Assert.Equal(100, state.DiagnosticPercent);

        state.BeginDiagnostic(4);
        Assert.Equal(0, state.DiagnosticPercent);
    }

    /// <summary>Lance la correction pour Alice, comme après la validation de sa fiche.</summary>
    private async Task<(string Token, Task<CorrectionResult> Running)> StartAsync(FakeAction action)
    {
        var executor = _agent.Get<CorrectionExecutor>();
        var card = await executor.PrepareAsync(action.Descriptor.Id, null, new Dictionary<string, string>(), Alice, CancellationToken.None);
        return (card.Token, executor.ExecuteAsync(card.Token, Alice, CancellationToken.None));
    }

    private async Task<Shown> ProgressAsync(CallerIdentity caller, string token = "")
    {
        var reply = await _agent.CallAsync<WorkProgressRequest, WorkProgressReply>(caller, s => s.GetWorkProgress, new WorkProgressRequest { Token = token });
        return new Shown(reply.Step, reply.HasCorrectionPercent ? reply.CorrectionPercent : null, reply.Waiting, reply.HasDiagnosticPercent ? reply.DiagnosticPercent : null);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Limit);
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    /// <summary>La réponse, où un pourcentage absent (nul) se distingue d'un 0 %.</summary>
    private sealed record Shown(string Step = "", double? Correction = null, bool Waiting = false, double? Diagnostic = null);

    /// <summary>Fait durer une action jusqu'à ce que le test la termine.</summary>
    private sealed class HeldWork
    {
        private readonly TaskCompletionSource<IProgress<double>> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeldWork(FakeAction action) => action.Work = context =>
        {
            _started.SetResult(context.Progress!);
            return _finish.Task;
        };

        public Task<IProgress<double>> Started => _started.Task;

        public void Finish() => _finish.SetResult();
    }

    /// <summary>Un collecteur qui se termine quand le test le décide.</summary>
    private sealed class HeldCollector(string name, TimeSpan interval) : ICollector
    {
        private int _runs;

        public string Name { get; } = name;

        public TimeSpan Interval { get; } = interval;

        public int Runs => _runs;

        public TaskCompletionSource<CollectorResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CollectorResult> CollectAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            return Result.Task;
        }
    }
}
