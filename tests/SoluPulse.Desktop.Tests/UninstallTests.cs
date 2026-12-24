using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

/// <summary>Registre en mémoire : aucun programme du PC n'est concerné.</summary>
internal sealed class FakeRegistry : IProgramRegistry
{
    private readonly Dictionary<string, ProgramEntry> _entries = [];

    public Exception? Failure { get; set; }

    public void Set(string key, ProgramEntry entry)
    {
        lock (_entries)
        {
            _entries[key] = entry;
        }
    }

    public void Remove(string key)
    {
        lock (_entries)
        {
            _entries.Remove(key);
        }
    }

    public ProgramEntry? Read(string origin, string key)
    {
        lock (_entries)
        {
            return Failure is { } failure ? throw failure : _entries.GetValueOrDefault(key);
        }
    }
}

internal sealed class FakeRun : IUninstallRun
{
    public volatile bool Running = true;

    public bool HasChildren { get; set; }

    public int? ExitCode { get; set; }

    public bool IsRunning() => Running;

    public void Dispose() => Disposed = true;

    public bool Disposed { get; private set; }
}

/// <summary>Lanceur qui ne lance rien et note ce qu'on lui demande.</summary>
internal sealed class FakeLauncher : IUninstallLauncher
{
    public List<string> Started { get; } = [];

    public List<string> Winget { get; } = [];

    public int WindowsOpened { get; private set; }

    public Exception? Failure { get; set; }

    public FakeRun Run { get; set; } = new();

    public Func<int> OnWinget { get; set; } = () => 0;

    public IUninstallRun Start(string program, string arguments)
    {
        Started.Add($"{program} {arguments}".Trim());
        return Failure is { } failure ? throw failure : Run;
    }

    public Task<int> WingetAsync(string productCode)
    {
        Winget.Add(productCode);
        return Task.FromResult(OnWinget());
    }

    public void OpenWindowsApps() => WindowsOpened++;
}

public sealed class UninstallTests
{
    private const string Key = "Jeu_is1";
    private static readonly string Notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
    private static readonly string MsiExec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");

    internal static readonly UninstallTimings Fast = new(
        TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5));

    private readonly FakeRegistry _registry = new();
    private readonly FakeLauncher _launcher = new();
    private readonly List<UninstallPhase> _phases = [];

    private Task<UninstallResult> RunAsync(Action<UninstallPhase>? enter = null, CancellationToken checkNow = default) =>
        new Uninstallation(_registry, _launcher, Fast).RunAsync("machine", Key, "Jeu", phase =>
        {
            _phases.Add(phase);
            enter?.Invoke(phase);
        }, checkNow);

    private void Install(string? command) => _registry.Set(Key, new ProgramEntry("Jeu", command));

    // La commande lue dans le registre.

    [Fact]
    public void WindowsInstallerUninstallsInsteadOfRepairing()
    {
        foreach (var command in new[] { "MsiExec.exe /I{23170F69-40C1-2702-2408-000001000000}", "MsiExec.exe /X{23170F69-40C1-2702-2408-000001000000}" })
        {
            var plan = Uninstaller.Split(command)!;
            Assert.Equal((MsiExec, "/X{23170F69-40C1-2702-2408-000001000000}"), (plan.Program, plan.Arguments));
            Assert.True(plan.IsWindowsInstaller);
        }
    }

    [Fact]
    public void OnlyExistingProgramsAreLaunchedToUninstall()
    {
        // Les arguments sont ceux du logiciel, sans option ajoutée.
        Assert.Equal(new UninstallPlan(Notepad, "/x"), Uninstaller.Split($"\"{Notepad}\" /x"));
        Assert.Equal(new UninstallPlan(Notepad, ""), Uninstaller.Split(Notepad));
        Assert.Null(Uninstaller.Split(@"""C:\N'existe pas\uninstall.exe"" /S"));
        Assert.Null(Uninstaller.Split("uninstall.exe /S"));
        Assert.Null(Uninstaller.Split(""));
        Assert.Null(Uninstaller.Split(null));
    }

    [Fact]
    public void NetworkProgramsAreNeverLaunched()
    {
        // Le même fichier, existant, désigné comme sur le réseau ou par un chemin de périphérique.
        var drive = Environment.SystemDirectory[0];
        var rest = Environment.SystemDirectory[3..];

        Assert.Null(Uninstaller.Split($@"""\\localhost\{drive}$\{rest}\notepad.exe"" /S"));
        Assert.Null(Uninstaller.Split($@"""\\?\{drive}:\{rest}\notepad.exe"" /S"));
        Assert.Null(Uninstaller.Split($@"""\\.\{drive}:\{rest}\notepad.exe"" /S"));
        Assert.Null(Uninstaller.Split($@"{drive}:\{rest}\rundll32.exe \\serveur\partage\outil.dll,Entree"));
    }

    [Fact]
    public void AWingetCommandOnlyGivesTheIdentifierOfItsOwnKey()
    {
        const string FFmpeg = "Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe";

        Assert.Equal(new UninstallPlan("", "", FFmpeg), Uninstaller.Plan(new ProgramEntry("FFmpeg", $"winget uninstall --product-code {FFmpeg}"), FFmpeg, "FFmpeg"));
        Assert.Null(Uninstaller.Winget("winget uninstall --product-code Autre.Logiciel", FFmpeg));
        Assert.Null(Uninstaller.Winget($"winget uninstall --product-code {FFmpeg} --all --force", FFmpeg));
        Assert.Null(Uninstaller.Winget($"winget install --product-code {FFmpeg}", FFmpeg));
        Assert.Null(Uninstaller.Winget("winget uninstall --product-code --all", "--all"));
    }

    [Theory]
    [InlineData("machine", @"..\Run")]
    [InlineData("machine", "")]
    [InlineData("S-1-5-21-1-2-3-1001", "Jeu")]
    [InlineData("", "Jeu")]
    public void OnlyTheKeysOfThePcAndOfThisUserAreRead(string origin, string key)
    {
        Assert.False(WindowsPrograms.IsValid(origin, key));
        Assert.Throws<InvalidOperationException>(() => new WindowsPrograms().Read(origin, key));
    }

    // Le déroulement.

    [Fact]
    public async Task TheLineIsRemovedOnlyWhenTheKeyIsGone()
    {
        Install($"\"{Notepad}\" /x");
        _launcher.Run = new FakeRun { Running = true, HasChildren = true }; // Suivi jusqu'au bout, quelle que soit la vitesse du PC.
        var opened = new TaskCompletionSource();
        var run = RunAsync(enter: phase =>
        {
            if (phase == UninstallPhase.Open)
            {
                opened.TrySetResult();
            }

            if (phase == UninstallPhase.Checking)
            {
                _ = Task.Delay(20).ContinueWith(_ => _registry.Remove(Key), TaskScheduler.Default);
            }
        });
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(150);
        Assert.False(run.IsCompleted); // Désinstalleur ouvert : on attend l'utilisateur, aussi longtemps qu'il faut.
        _launcher.Run.Running = false;

        Assert.True((await run).Removed);
        Assert.Equal([$"{Notepad} /x"], _launcher.Started);
        Assert.Equal([UninstallPhase.Starting, UninstallPhase.Open, UninstallPhase.Checking], _phases);
        Assert.True(_launcher.Run.Disposed);
    }

    [Fact]
    public async Task TheKeyMayDisappearWhileTheUninstallerIsStillOpen()
    {
        Install($"\"{Notepad}\"");
        _ = Task.Delay(30).ContinueWith(_ => _registry.Remove(Key), TaskScheduler.Default);

        Assert.True((await RunAsync()).Removed);
        Assert.True(_launcher.Run.Running);
    }

    [Fact]
    public async Task AnUninstallerThatClosesWithoutRemovingIsReported()
    {
        Install($"\"{Notepad}\"");
        _launcher.Run = new FakeRun { Running = false, HasChildren = true };
        var result = await RunAsync();

        Assert.False(result.Removed);
        Assert.Contains("toujours installée", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProgramThatHandsOverAndClosesIsGivenMoreTime()
    {
        // Comme Chrome : le programme lancé se ferme aussitôt et la question s'affiche ailleurs.
        Install($"\"{Notepad}\"");
        _launcher.Run = new FakeRun { Running = false, ExitCode = 0 };
        _ = Task.Delay(200).ContinueWith(_ => _registry.Remove(Key), TaskScheduler.Default); // Après « Grace », avant « Handover ».

        Assert.True((await RunAsync()).Removed);
        Assert.Contains(UninstallPhase.Elsewhere, _phases);
    }

    [Fact]
    public async Task RefusingTheAdministratorApprovalIsNotAnError()
    {
        Install($"\"{Notepad}\"");
        _launcher.Failure = new Win32Exception(1223);
        var result = await RunAsync();

        Assert.False(result.Removed);
        Assert.True(result.Expected);
        Assert.Contains("administrateur", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnyOtherWindowsErrorIsShownInsteadOfClosingTheApplication()
    {
        Install($"\"{Notepad}\"");
        _launcher.Failure = new Win32Exception(5);

        Assert.Equal(new UninstallResult(false, "Windows n'a pas pu ouvrir le désinstalleur (erreur 5)."), await RunAsync());
    }

    [Theory]
    [InlineData(1602, "annulé", true)]
    [InlineData(1618, "Une autre installation", false)]
    public async Task WindowsInstallerSaysWhyItStopped(int code, string reason, bool expected)
    {
        Install("MsiExec.exe /I{23170F69-40C1-2702-2408-000001000000}");
        _launcher.Run = new FakeRun { Running = false, ExitCode = code };
        var result = await RunAsync();

        Assert.Contains(reason, result.Reason, StringComparison.Ordinal);
        Assert.Equal(expected, result.Expected);
    }

    [Fact]
    public async Task TheUserCanStopWaiting()
    {
        Install($"\"{Notepad}\"");
        using var checkNow = new CancellationTokenSource(50);
        var result = await RunAsync(checkNow: checkNow.Token);

        Assert.False(result.Removed);
        Assert.Contains("encore ouvert", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCommandIsReadAgainWhenTheUserClicks()
    {
        _registry.Set(Key, new ProgramEntry("Un autre logiciel", $"\"{Notepad}\""));
        Assert.Contains("a changé", (await RunAsync()).Reason, StringComparison.Ordinal);

        Install(null);
        Assert.Contains("n'indique pas", (await RunAsync()).Reason, StringComparison.Ordinal);

        _registry.Remove(Key);
        Assert.True((await RunAsync()).Removed); // Déjà retirée, depuis Windows par exemple.
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AnUnreadableKeyNeverPassesForAnUninstall()
    {
        Install($"\"{Notepad}\"");
        _launcher.Run = new FakeRun { Running = false, HasChildren = true };
        var result = await RunAsync(enter: phase => _registry.Failure = phase == UninstallPhase.Checking ? new IOException() : null);
        Assert.False(result.Removed);

        _registry.Failure = new UnauthorizedAccessException();
        Assert.False((await RunAsync()).Removed);
    }

    [Fact]
    public async Task WingetRemovesWhatItInstalled()
    {
        const string Code = "Gyan.FFmpeg_Source";
        var uninstall = new Uninstallation(_registry, _launcher, Fast);
        _registry.Set(Code, new ProgramEntry("FFmpeg", $"winget uninstall --product-code {Code}"));

        _launcher.OnWinget = () => unchecked((int)0x8A150014);
        var failed = await uninstall.RunAsync("utilisateur", Code, "FFmpeg", _phases.Add, default);
        Assert.False(failed.Removed);
        Assert.Contains("0x8A150014", failed.Reason, StringComparison.Ordinal);

        _launcher.OnWinget = () =>
        {
            _registry.Remove(Code);
            return 0;
        };
        Assert.True((await uninstall.RunAsync("utilisateur", Code, "FFmpeg", _phases.Add, default)).Removed);
        Assert.Equal([Code, Code], _launcher.Winget);
        Assert.Empty(_launcher.Started);
        Assert.Contains(UninstallPhase.Winget, _phases);
    }

    // Les processus.

    [Fact]
    public void AFamilyFollowsTheCopyOpenedByAnUninstaller()
    {
        var family = new ProcessFamily(10);
        Assert.True(family.Update([(10, 1), (99, 1)]));
        Assert.False(family.HasChildren);

        // Le premier processus s'est fermé après avoir ouvert le 20, qui a ouvert le 30.
        Assert.True(family.Update([(30, 20), (20, 10), (99, 1)]));
        Assert.True(family.HasChildren);
        Assert.True(family.Update([(30, 20), (99, 1)]));

        // Windows a redonné le numéro 10 à un autre programme : ses enfants ne comptent pas.
        Assert.False(family.Update([(10, 99), (40, 10), (99, 1)]));
        Assert.False(family.Update([(10, 99), (40, 10), (99, 1)]));
    }

    /// <summary>
    /// De bout en bout avec un vrai registre et de vrais processus : un faux logiciel, inscrit dans une clé de test de cet
    /// utilisateur, dont le « désinstalleur » se relance puis se ferme, et supprime sa propre clé plus tard.
    /// </summary>
    [Fact]
    public async Task ATestProgramIsFollowedToTheEnd()
    {
        var key = $"SoluPulse.Tests.{Guid.NewGuid():N}";
        var path = $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{key}";
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        try
        {
            using (var program = Registry.CurrentUser.CreateSubKey(path))
            {
                program.SetValue("DisplayName", "Logiciel de test SoluPulse");
                program.SetValue("SystemComponent", 1); // Invisible dans les paramètres de Windows pendant le test.
                program.SetValue("UninstallString", $"\"{cmd}\" /c start \"\" /b cmd /c \"ping -n 3 127.0.0.1 >nul & reg delete \"HKCU\\{path}\" /f\"");
            }

            var registry = new WindowsPrograms();
            Assert.Equal("Logiciel de test SoluPulse", registry.Read("utilisateur", key)?.Name);
            var launcher = new HiddenLauncher();
            var phases = new List<UninstallPhase>();
            var result = await new Uninstallation(registry, launcher, UninstallTimings.Default).RunAsync("utilisateur", key, "Logiciel de test SoluPulse", phases.Add, default);

            Assert.True(result.Removed, result.Reason);
            Assert.True(launcher.Run!.HasChildren);
            Assert.DoesNotContain(UninstallPhase.Elsewhere, phases);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    /// <summary>Le vrai suivi des processus, sans fenêtre de console à l'écran.</summary>
    private sealed class HiddenLauncher : IUninstallLauncher
    {
        public ProgramRun? Run { get; private set; }

        public IUninstallRun Start(string program, string arguments) =>
            Run = new ProgramRun(Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true }));

        public Task<int> WingetAsync(string productCode) => throw new NotSupportedException();

        public void OpenWindowsApps() => throw new NotSupportedException();
    }
}
