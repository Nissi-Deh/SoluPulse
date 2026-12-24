using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SoluPulse.Desktop.Services;

public enum UninstallPhase
{
    /// <summary>Windows ouvre le désinstalleur et demande, au besoin, l'accord d'un administrateur.</summary>
    Starting,

    /// <summary>Le désinstalleur est ouvert : l'utilisateur suit ses étapes.</summary>
    Open,

    /// <summary>Le programme lancé s'est fermé aussitôt : la suite se passe dans une autre fenêtre (Chrome, par exemple).</summary>
    Elsewhere,

    /// <summary>winget travaille, sans fenêtre.</summary>
    Winget,

    /// <summary>Tout est fermé : la clé de désinstallation doit disparaître.</summary>
    Checking,
}

/// <param name="Removed">La clé de désinstallation a disparu : l'application n'est plus installée.</param>
/// <param name="Reason">Sinon, pourquoi elle est toujours là.</param>
/// <param name="Expected">Vrai si l'utilisateur a lui-même renoncé : ce n'est pas une erreur.</param>
public sealed record UninstallResult(bool Removed, string Reason = "", bool Expected = false);

/// <summary>Un désinstalleur lancé, avec les programmes qu'il a ouverts à son tour.</summary>
public interface IUninstallRun : IDisposable
{
    /// <summary>Encore ouvert, lui ou un programme qu'il a ouvert.</summary>
    bool IsRunning();

    /// <summary>Il a ouvert au moins un autre programme, dont la fin a été suivie.</summary>
    bool HasChildren { get; }

    int? ExitCode { get; }
}

/// <summary>Ce qui agit sur le PC ; remplacé par un faux dans les tests.</summary>
public interface IUninstallLauncher
{
    IUninstallRun Start(string program, string arguments);

    Task<int> WingetAsync(string productCode);

    /// <summary>« Applications installées », dans les paramètres de Windows.</summary>
    void OpenWindowsApps();
}

/// <param name="Poll">Entre deux lectures du registre.</param>
/// <param name="Grace">Après la fermeture du désinstalleur, temps laissé à la clé pour disparaître.</param>
/// <param name="Handover">Le même temps, quand le programme lancé s'est fermé aussitôt et que la suite est ailleurs.</param>
/// <param name="Instant">En dessous de cette durée, un désinstalleur « s'est fermé aussitôt ».</param>
/// <param name="Afterwards">Une application restée installée est encore surveillée : elle peut être retirée depuis Windows.</param>
/// <param name="Farewell">Temps d'affichage de « Désinstallée » avant le retrait de la ligne.</param>
public sealed record UninstallTimings(TimeSpan Poll, TimeSpan Grace, TimeSpan Handover, TimeSpan Instant, TimeSpan Afterwards, TimeSpan Farewell)
{
    public static UninstallTimings Default { get; } = new(
        TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(3.5));
}

/// <summary>
/// Suit une désinstallation jusqu'au bout. Un désinstalleur qui se ferme n'a rien prouvé : seule la disparition de sa
/// clé du registre dit que l'application est partie.
/// </summary>
public sealed class Uninstallation(IProgramRegistry registry, IUninstallLauncher launcher, UninstallTimings timings)
{
    /// <summary>L'utilisateur a fermé la fenêtre d'accord administrateur (ERROR_CANCELLED).</summary>
    private const int Refused = 1223;
    private const int MsiCancelled = 1602;
    private const int MsiBusy = 1618;

    /// <param name="enter">Appelé au début de chaque étape, sur le fil de l'appelant.</param>
    /// <param name="checkNow">Annulé quand l'utilisateur ne veut plus attendre : le registre est lu une dernière fois.</param>
    public async Task<UninstallResult> RunAsync(string origin, string key, string name, Action<UninstallPhase> enter, CancellationToken checkNow)
    {
        try
        {
            if (await Task.Run(() => registry.Read(origin, key), CancellationToken.None) is not { } entry)
            {
                return new UninstallResult(true); // Retirée entre-temps, depuis Windows par exemple.
            }

            var plan = await Task.Run(() => Uninstaller.Plan(entry, key, name), CancellationToken.None);
            return plan switch
            {
                null => new UninstallResult(false, "Ce logiciel n'indique pas comment le désinstaller. Passez par les applications installées de Windows."),
                { ProductCode: { } productCode } => await WithWingetAsync(origin, key, productCode, enter, checkNow),
                _ => await WithItsUninstallerAsync(origin, key, plan, enter, checkNow),
            };
        }
        catch (Win32Exception ex)
        {
            return ex.NativeErrorCode == Refused
                ? new UninstallResult(false, "L'accord d'un administrateur a été refusé. Rien n'a été désinstallé.", Expected: true)
                : new UninstallResult(false, $"Windows n'a pas pu ouvrir le désinstalleur (erreur {ex.NativeErrorCode}).");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return new UninstallResult(false, ex.Message);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return new UninstallResult(false, "Windows refuse la lecture de ce programme dans le registre.");
        }
    }

    /// <summary>Attend que la clé disparaisse, au plus <paramref name="limit"/>.</summary>
    public async Task<bool> WaitUntilGoneAsync(string origin, string key, TimeSpan limit, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (await IsGoneAsync(origin, key))
            {
                return true;
            }

            if (watch.Elapsed >= limit || !await PauseAsync(cancellationToken))
            {
                return false;
            }
        }
    }

    private async Task<UninstallResult> WithItsUninstallerAsync(string origin, string key, UninstallPlan plan, Action<UninstallPhase> enter, CancellationToken checkNow)
    {
        enter(UninstallPhase.Starting);
        // Hors du fil de l'interface : l'appel attend la réponse à la demande d'accord administrateur.
        using var run = await Task.Run(() => launcher.Start(plan.Program, plan.Arguments), CancellationToken.None);
        var watch = Stopwatch.StartNew();
        enter(UninstallPhase.Open);
        while (await Task.Run(run.IsRunning, CancellationToken.None))
        {
            if (await IsGoneAsync(origin, key))
            {
                return new UninstallResult(true);
            }

            if (!await PauseAsync(checkNow))
            {
                return await ConcludeAsync(origin, key, "Le désinstalleur est encore ouvert. Terminez ses étapes : la ligne se mettra à jour toute seule.");
            }
        }

        // Windows Installer dit pourquoi il s'arrête ; les autres désinstalleurs n'ont pas de code commun.
        if (plan.IsWindowsInstaller && run.ExitCode is MsiCancelled or MsiBusy)
        {
            return await ConcludeAsync(origin, key, run.ExitCode == MsiBusy
                ? "Une autre installation est en cours sur ce PC. Attendez qu'elle se termine, puis réessayez."
                : "Vous avez annulé la désinstallation. Rien n'a été retiré.", expected: run.ExitCode == MsiCancelled);
        }

        var elsewhere = !run.HasChildren && watch.Elapsed < timings.Instant && run.ExitCode is null or 0 && !plan.IsWindowsInstaller;
        enter(elsewhere ? UninstallPhase.Elsewhere : UninstallPhase.Checking);
        return await WaitUntilGoneAsync(origin, key, elsewhere ? timings.Handover : timings.Grace, checkNow)
            ? new UninstallResult(true)
            : new UninstallResult(false, "L'application est toujours installée : son désinstalleur s'est fermé sans la retirer, ou vous l'avez annulé.");
    }

    private async Task<UninstallResult> WithWingetAsync(string origin, string key, string productCode, Action<UninstallPhase> enter, CancellationToken checkNow)
    {
        enter(UninstallPhase.Winget);
        var code = await launcher.WingetAsync(productCode);
        enter(UninstallPhase.Checking);
        if (await WaitUntilGoneAsync(origin, key, code == 0 ? timings.Grace : TimeSpan.Zero, checkNow))
        {
            return new UninstallResult(true);
        }

        return new UninstallResult(false, code == 0
            ? "winget dit avoir terminé, mais l'application est toujours installée."
            : $"winget n'a pas pu retirer l'application (code 0x{code:X8}). Fermez-la si elle est ouverte, puis réessayez.");
    }

    private async Task<UninstallResult> ConcludeAsync(string origin, string key, string reason, bool expected = false) =>
        await IsGoneAsync(origin, key) ? new UninstallResult(true) : new UninstallResult(false, reason, expected);

    private Task<bool> IsGoneAsync(string origin, string key) => Task.Run(() =>
    {
        try
        {
            return registry.Read(origin, key) is null;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return false; // Clé en cours de suppression, ou illisible : rien n'est prouvé.
        }
    });

    /// <summary>Faux si l'attente a été interrompue.</summary>
    private async Task<bool> PauseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(timings.Poll, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    internal static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

/// <summary>Le vrai lanceur.</summary>
public sealed class WindowsUninstallLauncher : IUninstallLauncher
{
    public IUninstallRun Start(string program, string arguments) =>
        new ProgramRun(Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = true }));

    public Task<int> WingetAsync(string productCode) => Winget.UninstallAsync(productCode, CancellationToken.None);

    public void OpenWindowsApps() => Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true })?.Dispose();
}

/// <summary>
/// Beaucoup de désinstalleurs se copient dans un dossier temporaire, relancent cette copie et se ferment. Le processus
/// lancé ne suffit donc pas : ses descendants sont suivis aussi, d'après la liste des processus de Windows.
/// </summary>
internal sealed class ProgramRun(Process? process) : IUninstallRun
{
    private readonly ProcessFamily? _family = Id(process) is { } id ? new ProcessFamily(id) : null;

    public bool HasChildren { get; private set; }

    public int? ExitCode
    {
        get
        {
            try
            {
                return process is { HasExited: true } ? process.ExitCode : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return null;
            }
        }
    }

    public bool IsRunning()
    {
        if (_family is null)
        {
            return false;
        }

        var alive = _family.Update(ProcessList.Read());
        HasChildren |= _family.HasChildren;
        return alive;
    }

    public void Dispose() => process?.Dispose();

    private static int? Id(Process? process)
    {
        try
        {
            return process?.Id;
        }
        catch (InvalidOperationException)
        {
            return null; // Déjà fermé.
        }
    }
}

/// <summary>Un processus et ses descendants encore ouverts.</summary>
internal sealed class ProcessFamily(int root)
{
    private HashSet<int> _alive = [root];

    public bool HasChildren { get; private set; }

    /// <summary>
    /// Windows garde le numéro du parent même quand celui-ci est fermé : un enfant ouvert juste avant la fin de son
    /// parent est donc encore trouvé à la lecture suivante. Un numéro fermé est ensuite oublié, car Windows le réutilise.
    /// </summary>
    /// <returns>Vrai s'il reste au moins un processus ouvert.</returns>
    public bool Update(IReadOnlyList<(int Id, int Parent)> processes)
    {
        var family = new HashSet<int>(_alive);
        for (var added = true; added;)
        {
            added = false;
            foreach (var (id, parent) in processes)
            {
                if (id != 0 && family.Contains(parent) && family.Add(id))
                {
                    HasChildren = added = true;
                }
            }
        }

        family.IntersectWith(processes.Select(p => p.Id));
        _alive = family;
        return _alive.Count > 0;
    }
}

/// <summary>Les processus ouverts et leurs parents ; lisible sans droit particulier, même pour un programme administrateur.</summary>
internal static partial class ProcessList
{
    private const uint Processes = 0x2;

    public static unsafe IReadOnlyList<(int Id, int Parent)> Read()
    {
        var list = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(Processes, 0);
        if (snapshot is 0 or -1)
        {
            return list;
        }

        try
        {
            var entry = new ProcessEntry { Size = (uint)sizeof(ProcessEntry) };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
            {
                list.Add(((int)entry.Id, (int)entry.Parent));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return list;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint process);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32First(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32Next(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>PROCESSENTRY32W.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint Id;
        public nuint Heap;
        public uint Module;
        public uint Threads;
        public uint Parent;
        public int Priority;
        public uint Flags;
        public fixed char File[260];
    }
}
