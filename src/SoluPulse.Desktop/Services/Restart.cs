using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace SoluPulse.Desktop.Services;

/// <summary>Redémarrage demandé par l'utilisateur, tout de suite ou plus tard.</summary>
public static class Restart
{
    public static readonly TimeSpan Evening = TimeSpan.FromHours(22);

    /// <summary>
    /// Sans délai, les programmes peuvent encore proposer d'enregistrer. Avec un délai, Windows ferme tout à
    /// l'heure dite : la fenêtre prévient l'utilisateur.
    /// </summary>
    public static void Schedule(TimeSpan delay) => Run("/r", "/t", ((int)delay.TotalSeconds).ToString(CultureInfo.InvariantCulture));

    public static void Cancel() => Run("/a");

    /// <summary>Temps restant jusqu'à 22 h, ou <c>null</c> s'il est déjà trop tard pour parler de « ce soir ».</summary>
    internal static TimeSpan? UntilEvening(DateTime now) =>
        Evening - now.TimeOfDay is var left && left >= TimeSpan.FromMinutes(15) ? left : null;

    private static void Run(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is not null && process.WaitForExit(5000) && process.ExitCode != 0)
            {
                throw new InvalidOperationException(arguments[0] == "/a"
                    ? "Aucun redémarrage n'est prévu."
                    : "Windows a refusé le redémarrage. S'il y en a déjà un de prévu, annulez-le d'abord.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Windows n'a pas pu lancer le redémarrage.", ex);
        }
    }
}
