using System.Diagnostics;
using SoluPulse.Platform.Windows.Actions;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Une correction interrompue ou à moitié ratée ne laisse ni service arrêté, ni carte réseau coupée.</summary>
public sealed class InterruptedActionTests
{
    private static readonly ToolResult Done = new(0, "", false);

    [Fact]
    public async Task ACancelledToolIsStoppedBeforeReturning()
    {
        var id = 0;
        using var source = new CancellationTokenSource();
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var run = SystemTools.RunAsync(info, TimeSpan.FromMinutes(1), source.Token, started: value => id = value);

        source.CancelAfter(300);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(id));
    }

    [Fact]
    public async Task ATimedOutToolIsStoppedToo()
    {
        var id = 0;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };

        var result = await SystemTools.RunAsync(info, TimeSpan.FromMilliseconds(300), default, started: value => id = value);

        Assert.True(result.TimedOut);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(id));
    }

    [Fact]
    public async Task TheAddressIsRenewedEvenAfterACancelledRelease()
    {
        var calls = new List<string>();
        using var source = new CancellationTokenSource();
        Task<ToolResult> Run(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            calls.Add(arguments[0]);
            if (arguments[0] == "/release")
            {
                source.Cancel();
            }

            token.ThrowIfCancellationRequested();
            return Task.FromResult(Done);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RenewIpAction.RenewAsync(Run, source.Token));
        Assert.Equal(["/release", "/renew"], calls);
    }

    [Fact]
    public async Task TheAdapterIsEnabledAgainAndRetried()
    {
        var calls = new List<string>();
        using var source = new CancellationTokenSource();
        Task<ToolResult> Run(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            calls.Add(arguments[^1]);
            source.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(calls.Count < 3 ? new ToolResult(1, "", false) : Done);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RestartAdapterAction.RestartAsync("Wi-Fi", Run, TimeSpan.Zero, source.Token));
        Assert.Equal(["disabled", "enabled", "enabled"], calls);
    }

    [Fact]
    public async Task ServicesAlreadyStoppedAreStartedAgainOneByOne()
    {
        var started = new List<string>();
        Task<bool> Stop(string name, CancellationToken token) => name switch
        {
            "bits" => Task.FromResult(false), // Déjà arrêté avant la correction : il le reste.
            "msiserver" => throw new InvalidOperationException("arrêt refusé"),
            _ => Task.FromResult(true),
        };
        Task Start(string name, CancellationToken token)
        {
            started.Add(name);
            return name == "msiserver" ? throw new InvalidOperationException("démarrage refusé") : Task.CompletedTask;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Services.WhileStoppedAsync(["wuauserv", "bits", "cryptsvc", "msiserver"], () => Assert.Fail("Le travail ne doit pas commencer."), default, Stop, Start));

        Assert.Equal(["msiserver", "cryptsvc", "wuauserv"], started);
        Assert.Contains("arrêt refusé", error.Message, StringComparison.Ordinal);
        Assert.Contains("msiserver (démarrage refusé)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServiceThatDoesNotRestartIsReported()
    {
        var warning = await Services.WhileStoppedAsync(["a", "b"], () => { }, default, (_, _) => Task.FromResult(true),
            (name, _) => name == "b" ? throw new InvalidOperationException("refusé.") : Task.CompletedTask);

        Assert.Contains("b (refusé)", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("a (", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsUpdateFoldersCanBePutBackSeveralTimes()
    {
        using var folder = new TestFolder();
        var original = folder.At("SoftwareDistribution");
        for (var i = 0; i < 2; i++)
        {
            folder.File("recréé", "SoftwareDistribution", "nouveau.txt");
            var backup = folder.At($"sauvegarde{i}");
            folder.File($"ancien {i}", $"sauvegarde{i}", "ancien.txt");

            ResetWindowsUpdateAction.PutBack(original, backup);

            Assert.Equal($"ancien {i}", File.ReadAllText(Path.Combine(original, "ancien.txt")));
            Assert.False(Directory.Exists(backup));
        }
    }
}
