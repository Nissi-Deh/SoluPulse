using System.ComponentModel;
using System.Diagnostics;

namespace SoluPulse.Desktop.Services;

/// <summary>Un programme ouvert, toutes ses copies additionnées.</summary>
/// <param name="CanClose">Il a une fenêtre : on peut lui demander de se fermer, comme avec la croix.</param>
public sealed record RunningProgram(string Process, string Name, double CpuPercent, double MemoryMb, bool CanClose);

/// <summary>Les programmes de cet utilisateur qui travaillent le plus. Rien n'est fermé de force.</summary>
public static class ProgramUsage
{
    /// <summary>Le bureau de Windows et SoluPulse ne se ferment pas d'ici.</summary>
    private static readonly HashSet<string> Kept = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "sihost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost", "ApplicationFrameHost", "Taskmgr",
    };

    public static async Task<IReadOnlyList<RunningProgram>> BusiestAsync(int count, CancellationToken cancellationToken)
    {
        var before = Read();
        var clock = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken).ConfigureAwait(false);
        var after = Read();
        return Combine(before, after, clock.Elapsed, Environment.ProcessorCount)
            .OrderByDescending(p => p.CpuPercent).ThenByDescending(p => p.MemoryMb)
            .Take(count)
            .ToList();
    }

    /// <summary>Demande au programme de se fermer. Il peut proposer d'enregistrer, ou refuser.</summary>
    public static async Task<bool> CloseAsync(string process, CancellationToken cancellationToken)
    {
        if (!MayClose(process))
        {
            return false;
        }

        var session = CurrentSession();
        var asked = false;
        foreach (var running in Process.GetProcessesByName(process))
        {
            using (running)
            {
                try
                {
                    asked |= running.SessionId == session && running.MainWindowHandle != 0 && running.CloseMainWindow();
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Déjà fermé, ou protégé par Windows.
                }
            }
        }

        if (!asked)
        {
            return false;
        }

        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            if (!HasWindow(process))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MayClose(string process) =>
        !Kept.Contains(process) && !process.StartsWith("SoluPulse", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<RunningProgram> Combine(IReadOnlyList<Sample> before, IReadOnlyList<Sample> after, TimeSpan elapsed, int processors)
    {
        // Un numéro de processus peut être repris par un autre programme : le nom doit aussi être le même.
        var earlier = before.ToDictionary(s => (s.Id, s.Process), s => s.Cpu);
        return after.GroupBy(s => s.Process, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var worked = group.Sum(s => earlier.TryGetValue((s.Id, s.Process), out var cpu) ? Math.Max(0, (s.Cpu - cpu).TotalSeconds) : 0);
            return new RunningProgram(
                group.Key,
                group.Select(s => s.Description).FirstOrDefault(d => d.Length > 0) ?? group.Key,
                Math.Clamp(worked / elapsed.TotalSeconds / processors * 100, 0, 100),
                group.Sum(s => s.MemoryMb),
                group.Any(s => s.HasWindow) && MayClose(group.Key));
        });
    }

    private static bool HasWindow(string process) => Read().Any(s => s.HasWindow && s.Process.Equals(process, StringComparison.OrdinalIgnoreCase));

    private static List<Sample> Read()
    {
        var session = CurrentSession();
        var samples = new List<Sample>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == session)
                    {
                        samples.Add(new Sample(process.Id, process.ProcessName, process.TotalProcessorTime, process.WorkingSet64 / 1048576.0, process.MainWindowHandle != 0, Describe(process)));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Fermé entre-temps, ou lancé en administrateur : illisible depuis l'application.
                }
            }
        }

        return samples;
    }

    private static string Describe(Process process)
    {
        try
        {
            return process.MainModule?.FileVersionInfo.FileDescription?.Trim() ?? "";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            return "";
        }
    }

    private static int CurrentSession()
    {
        using var self = Process.GetCurrentProcess();
        return self.SessionId;
    }

    internal sealed record Sample(int Id, string Process, TimeSpan Cpu, double MemoryMb, bool HasWindow, string Description);
}
