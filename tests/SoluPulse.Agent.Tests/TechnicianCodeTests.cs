using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Collectors;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Tests;

/// <summary>Le compteur d'erreurs du code technicien, avec une vraie base : il ne doit pas pouvoir être contourné.</summary>
public sealed class TechnicianCodeTests : IAsyncLifetime, IDisposable
{
    private const string Code = "246810";
    private const string Wrong = "000000";

    private readonly TempFolder _folder = new();
    private readonly ManualTime _time = new();
    private readonly List<SettingsService> _started = [];
    private SettingsService _settings = null!;

    public async Task InitializeAsync()
    {
        await _folder.CreateDatabaseAsync();
        _settings = StartService();
        await _settings.SetSimpleModeAsync(true, TechnicianLock.Hash(Code));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _started.ForEach(s => s.Dispose());
        _folder.Dispose();
    }

    [Fact]
    public async Task FiveMistakesLockEvenTheRightCode()
    {
        await FailAsync(TechnicianLock.MaxFailures - 1);

        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Wrong));
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Code));

        _time.Advance(TechnicianLock.LockDuration - TimeSpan.FromSeconds(1));
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Code));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TechnicianCheck.Accepte, await TryAsync(Code));
    }

    [Fact]
    public async Task TheRightCodeGivesBackAllTheAttempts()
    {
        await FailAsync(TechnicianLock.MaxFailures - 1);
        Assert.Equal(TechnicianCheck.Accepte, await TryAsync(Code));

        await FailAsync(TechnicianLock.MaxFailures - 1);
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Wrong));
    }

    [Fact]
    public async Task RestartingTheServiceDoesNotLiftTheLock()
    {
        await FailAsync(TechnicianLock.MaxFailures - 1);
        await TryAsync(Wrong);

        _settings = StartService();

        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Code));

        // La sixième erreur, après le blocage et un autre redémarrage, bloque deux fois plus longtemps.
        _time.Advance(TechnicianLock.LockDuration);
        _settings = StartService();
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Wrong));
        _time.Advance(TechnicianLock.LockDuration);
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Code));
        _time.Advance(TechnicianLock.LockDuration);
        Assert.Equal(TechnicianCheck.Accepte, await TryAsync(Code));
    }

    [Fact]
    public async Task RestartingTheServiceDoesNotGiveBackAttempts()
    {
        for (var i = 0; i < TechnicianLock.MaxFailures - 1; i++)
        {
            Assert.Equal(TechnicianCheck.Refuse, await TryAsync(Wrong));
            _settings = StartService();
        }

        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Wrong));
    }

    [Fact]
    public async Task SimultaneousCallsGiveNoExtraAttempt()
    {
        const int calls = 24;
        using var start = new ManualResetEventSlim();
        var attempts = Enumerable.Range(0, calls).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await _settings.VerifyTechnicianAsync(Wrong);
        })).ToList();
        start.Set();
        var results = await Task.WhenAll(attempts);

        Assert.Equal(TechnicianLock.MaxFailures - 1, results.Count(r => r.Check == TechnicianCheck.Refuse));
        Assert.Equal(calls - TechnicianLock.MaxFailures + 1, results.Count(r => r.Check == TechnicianCheck.Bloque));
        Assert.Equal(TechnicianLock.MaxFailures, results.Max(r => r.State.Failures));
        Assert.Equal(TechnicianCheck.Bloque, await TryAsync(Code));
    }

    [Fact]
    public async Task ChangingTheCodeResetsTheCounter()
    {
        await FailAsync(TechnicianLock.MaxFailures - 1);
        await TryAsync(Wrong);

        await _settings.SetSimpleModeAsync(true, TechnicianLock.Hash("135791"));

        await FailAsync(TechnicianLock.MaxFailures - 2);
        Assert.Equal(TechnicianCheck.Refuse, await TryAsync(Code)); // L'ancien code ne vaut plus rien.
        Assert.Equal(TechnicianCheck.Accepte, await TryAsync("135791"));
    }

    [Fact]
    public async Task DisablingTheCodeResetsTheCounter()
    {
        await FailAsync(TechnicianLock.MaxFailures - 1);
        await TryAsync(Wrong);

        await _settings.SetSimpleModeAsync(false, null);
        Assert.False((await _settings.GetAsync()).SimpleMode);
        Assert.Null((await _settings.GetAsync()).TechnicianCodeHash);

        await _settings.SetSimpleModeAsync(true, TechnicianLock.Hash(Code));
        await FailAsync(TechnicianLock.MaxFailures - 1);
        Assert.Equal(TechnicianCheck.Accepte, await TryAsync(Code));
    }

    private async Task FailAsync(int times)
    {
        for (var i = 0; i < times; i++)
        {
            Assert.Equal(TechnicianCheck.Refuse, await TryAsync(Wrong));
        }
    }

    private async Task<TechnicianCheck> TryAsync(string code) => (await _settings.VerifyTechnicianAsync(code)).Check;

    /// <summary>Rien n'est partagé avec l'instance précédente, sauf la base : c'est un redémarrage du service.</summary>
    private SettingsService StartService()
    {
        var service = new SettingsService(new SettingsStore(new SqliteDatabase(_folder.DatabasePath)), new NetworkProbeOptions(), new TechnicianLock(_time));
        _started.Add(service);
        return service;
    }
}
