using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows;

namespace SoluPulse.Agent.Tests;

/// <summary>Suivi des tests de disque : un seul à la fois, toujours sur le disque affiché, jamais bloqué.</summary>
public sealed class ExternalDiskServiceTests
{
    private readonly FakeRunner _runner = new();
    private readonly IAuditLog _audit = Substitute.For<IAuditLog>();
    private readonly DiskActivity _activity = new();
    private readonly ExternalDiskService _service;

    public ExternalDiskServiceTests() =>
        _service = new ExternalDiskService(_audit, _runner, _activity, Substitute.For<IHostApplicationLifetime>(), NullLogger<ExternalDiskService>.Instance);

    private static ExternalDisk Disk(string serial) =>
        new(1, "Clé", serial, 64_000_000_000, "USB", "Clé USB", true, true, false, new DiskVerdict(DiskHealth.Bon, "", []), [], []);

    private static DiskTestRequest Surface(string serial) =>
        new() { Disk = 1, Kind = DiskTestKind.SurfaceRapide, Fingerprint = $"1|{serial}|Clé|64000000000" };

    private Task<DiskTestList> StartAsync(string serial = "A") => _service.StartAsync(Surface(serial), Callers.Admin, default);

    private async Task<DiskTestInfo> FinishedAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            if (_service.Tests().Tests.SingleOrDefault() is { State: not DiskTestState.EnCours } test)
            {
                return test;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Le test est resté en cours.");
    }

    [Fact]
    public async Task TheTestIsRefusedWhenAnotherDiskTookTheSameNumber()
    {
        _runner.Plugged = Disk("B");

        await Assert.ThrowsAsync<ArgumentException>(() => StartAsync("A"));

        Assert.Equal(0, _runner.Runs);
        Assert.True(_activity.TryBeginRepair());
    }

    [Fact]
    public async Task TheResultStaysWithTheDiskThatWasTested()
    {
        await StartAsync("A");
        _runner.Result.SetResult(new DiskTestOutcome(DiskHealth.Mauvais, "Zones illisibles."));

        var test = await FinishedAsync();

        Assert.Equal(DiskCondition.Mauvais, test.Verdict);
        Assert.Equal(Surface("A").Fingerprint, test.Fingerprint);
    }

    [Fact]
    public async Task SimultaneousRequestsStartOnlyOneTest()
    {
        var starts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            try
            {
                await StartAsync();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        })));

        Assert.Single(starts, started => started);
    }

    [Fact]
    public async Task AnUnexpectedErrorNeverLeavesTheDiskBlocked()
    {
        await StartAsync();
        _runner.Result.SetException(new NotSupportedException("imprévu"));
        Assert.Equal(DiskTestState.Echouee, (await FinishedAsync()).State);

        _runner.Result = new();
        await StartAsync();
        Assert.Equal(DiskTestState.EnCours, Assert.Single(_service.Tests().Tests).State);
    }

    [Fact]
    public async Task ATestAndARepairNeverRunTogether()
    {
        Assert.True(_activity.TryBeginRepair());
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync());
        Assert.Empty(_service.Tests().Tests);
        _activity.EndRepair();

        await StartAsync();
        Assert.False(_activity.TryBeginRepair());
        _runner.Result.SetResult(new DiskTestOutcome(DiskHealth.Bon, ""));
        await FinishedAsync();
        await WaitAsync(_activity.TryBeginRepair);
    }

    [Fact]
    public async Task WithoutATraceInTheAuditLogNoTestStarts()
    {
        _audit.AppendAsync(default!, default).ReturnsForAnyArgs(Task.FromException(new IOException("disque plein")));

        await Assert.ThrowsAsync<IOException>(() => StartAsync());

        Assert.Equal(0, _runner.Runs);
        Assert.Empty(_service.Tests().Tests);
        Assert.True(_activity.TryBeginRepair());
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("La place n'a pas été rendue.");
    }

    private sealed class FakeRunner : IDiskTestRunner
    {
        private int _runs;

        public ExternalDisk Plugged { get; set; } = Disk("A");

        public TaskCompletionSource<DiskTestOutcome> Result { get; set; } = new();

        public int Runs => _runs;

        public ExternalDisk? Find(int number) => Plugged;

        public Task<DiskTestOutcome> RunAsync(DiskTestKind kind, ExternalDisk disk, DiskVolume? volume, IProgress<double> progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            return Result.Task;
        }
    }
}
