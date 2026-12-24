using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace SoluPulse.Desktop.Services;

public sealed record WingetUpgrade(string Name, string Id, string Version, string Available);

/// <summary>
/// Mises à jour des logiciels par winget, le gestionnaire de paquets de Windows : la liste vient de
/// « winget upgrade », la mise à jour de « winget upgrade --id … --exact ». Les sources sont celles de
/// Microsoft ; rien n'est installé sans le clic de l'utilisateur.
/// </summary>
public static partial class Winget
{
    public static async Task<IReadOnlyList<WingetUpgrade>> ListAsync(CancellationToken cancellationToken)
    {
        var (code, output) = await RunAsync(["upgrade", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromMinutes(3), cancellationToken).ConfigureAwait(false);
        var upgrades = Parse(output);
        return upgrades.Count == 0 && code != 0 && !output.Contains("---", StringComparison.Ordinal) && !NoUpdates(output)
            ? throw new InvalidOperationException($"winget n'a pas pu lister les mises à jour (code 0x{code:X8}). La connexion à ses sources est peut-être bloquée par le réseau.")
            : upgrades;
    }

    public static async Task<(bool Success, string Message)> UpgradeAsync(WingetUpgrade upgrade, CancellationToken cancellationToken)
    {
        if (!PackageId().IsMatch(upgrade.Id))
        {
            return (false, "Identifiant de paquet invalide.");
        }

        var (code, _) = await RunAsync(["upgrade", "--id", upgrade.Id, "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromMinutes(20), cancellationToken).ConfigureAwait(false);
        return code == 0
            ? (true, $"{upgrade.Name} est à jour (version {upgrade.Available}).")
            : (false, $"La mise à jour de {upgrade.Name} a échoué (code 0x{code:X8}). Le programme est peut-être ouvert : fermez-le et réessayez.");
    }

    /// <summary>
    /// Désinstalle un programme posé par winget, comme le fait Windows : par le nom de sa clé de désinstallation, qui
    /// désigne cette installation et aucune autre. Le résultat est le code de winget ; zéro s'il a réussi.
    /// </summary>
    /// <param name="productCode">Nom de la clé, déjà comparé à la commande du registre ; vérifié de nouveau ici.</param>
    public static async Task<int> UninstallAsync(string productCode, CancellationToken cancellationToken)
    {
        if (!IsPackageId(productCode))
        {
            throw new InvalidOperationException("Identifiant de paquet invalide.");
        }

        var (code, _) = await RunAsync(UninstallArguments(productCode), TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        return code;
    }

    internal static IReadOnlyList<string> UninstallArguments(string productCode) =>
        ["uninstall", "--product-code", productCode, "--accept-source-agreements", "--disable-interactivity"];

    internal static bool IsPackageId(string id) => id.Length <= 255 && PackageId().IsMatch(id);

    /// <summary>
    /// Tableau de « winget upgrade » : la ligne de tirets sépare l'en-tête des lignes ; les colonnes se
    /// lisent aux positions des titres (Nom, ID, Version, Disponible, Source), quelle que soit la langue.
    /// </summary>
    internal static IReadOnlyList<WingetUpgrade> Parse(string output)
    {
        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => l.Contains('\r', StringComparison.Ordinal) ? l[(l.LastIndexOf('\r') + 1)..] : l)
            .ToList();
        var separator = lines.FindIndex(l => l.Length > 20 && l.All(c => c == '-'));
        if (separator <= 0)
        {
            return [];
        }

        var header = lines[separator - 1];
        var starts = Columns().Matches(header).Select(m => m.Index).ToList();
        if (starts.Count < 4)
        {
            return [];
        }

        var upgrades = new List<WingetUpgrade>();
        foreach (var line in lines.Skip(separator + 1))
        {
            if (line.Length <= starts[3])
            {
                break;
            }

            string Column(int index) => index + 1 < starts.Count
                ? line[starts[index]..Math.Min(line.Length, starts[index + 1])].Trim()
                : line[Math.Min(line.Length, starts[index])..].Trim();

            var id = Column(1);
            if (PackageId().IsMatch(id))
            {
                upgrades.Add(new WingetUpgrade(Column(0), id, Column(2), Column(3)));
            }
        }

        return upgrades;
    }

    private static bool NoUpdates(string output) =>
        output.Contains("Aucune mise à niveau", StringComparison.OrdinalIgnoreCase) || output.Contains("No installed package", StringComparison.OrdinalIgnoreCase)
        || output.Contains("No available upgrade", StringComparison.OrdinalIgnoreCase);

    private static async Task<(int Code, string Output)> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("winget n'a pas démarré.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("winget n'est pas installé sur ce PC : installez « App Installer » depuis le Microsoft Store.", ex);
        }

        using (process)
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timeout);
            var output = process.StandardOutput.ReadToEndAsync(timer.Token);
            var errors = process.StandardError.ReadToEndAsync(timer.Token);
            try
            {
                await process.WaitForExitAsync(timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("winget n'a pas répondu à temps.");
            }

            return (process.ExitCode, await output.ConfigureAwait(false) + await errors.ConfigureAwait(false));
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+_\-]*[A-Za-z0-9]\z")]
    private static partial Regex PackageId();

    [GeneratedRegex(@"\S+")]
    private static partial Regex Columns();
}
