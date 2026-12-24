using System.Text.RegularExpressions;

namespace SoluPulse.Desktop.Services;

/// <summary>Comment un programme se retire : son désinstalleur, ou winget si c'est lui qui l'a installé.</summary>
/// <param name="ProductCode">Pour winget : le nom de la clé de désinstallation. Le programme et ses arguments sont alors vides.</param>
public sealed record UninstallPlan(string Program, string Arguments, string? ProductCode = null)
{
    public bool IsWinget => ProductCode is not null;

    public bool IsWindowsInstaller { get; init; }
}

/// <summary>
/// Trouve le désinstalleur officiel d'un programme, comme « Applications installées » de Windows. Il demande
/// lui-même l'accord d'un administrateur et ses propres confirmations : aucune option silencieuse n'est ajoutée.
/// </summary>
public static partial class Uninstaller
{
    /// <summary>
    /// La commande est relue dans le registre à chaque appel, donc au moment du clic. <c>null</c> si le programme
    /// n'indique pas de désinstalleur utilisable.
    /// </summary>
    /// <param name="name">Nom affiché, qui doit être encore celui de la clé.</param>
    internal static UninstallPlan? Plan(ProgramEntry entry, string key, string name)
    {
        if (entry.Name != name)
        {
            throw new InvalidOperationException("Ce programme a changé depuis la dernière lecture : cliquez sur « Actualiser », puis réessayez.");
        }

        return Winget(entry.Command, key) is { } productCode ? new UninstallPlan("", "", productCode) : Split(entry.Command);
    }

    /// <summary>
    /// « winget uninstall --product-code … », écrit par winget pour les programmes qu'il installe lui-même. La commande
    /// n'est jamais lancée telle quelle : seul l'identifiant sert, et il doit être celui de la clé.
    /// </summary>
    internal static string? Winget(string? command, string key) =>
        WingetCommand().Match(command?.Trim() ?? "") is { Success: true } winget
        && string.Equals(winget.Groups[1].Value, key, StringComparison.OrdinalIgnoreCase) && Services.Winget.IsPackageId(key)
            ? key
            : null;

    /// <summary>
    /// Sépare le programme de ses arguments. Pour Windows Installer, /I (installer ou modifier) devient
    /// /X (désinstaller). Seul un programme existant sur ce PC, ou msiexec, est accepté.
    /// </summary>
    internal static UninstallPlan? Split(string? command)
    {
        var text = Environment.ExpandEnvironmentVariables(command?.Trim() ?? "");
        if (text.Length == 0)
        {
            return null;
        }

        if (MsiCommand().Match(text) is { Success: true } msi)
        {
            return new UninstallPlan(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/X{msi.Groups[1].Value}") { IsWindowsInstaller = true };
        }

        string program, arguments;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0)
            {
                return null;
            }

            program = text[1..end];
            arguments = text[(end + 1)..].Trim();
        }
        else
        {
            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            program = exe > 0 ? text[..(exe + 4)] : text.Split(' ')[0];
            arguments = exe > 0 ? text[(exe + 4)..].Trim() : string.Join(' ', text.Split(' ').Skip(1));
        }

        return LocalFile.IsOnThisPc(program) && !NetworkPath().IsMatch(arguments) && File.Exists(program) ? new UninstallPlan(program, arguments) : null;
    }

    [GeneratedRegex(@"(?:^|[\s""'=,;])\\\\")]
    private static partial Regex NetworkPath();

    [GeneratedRegex(@"^msiexec(?:\.exe)?\s+/[IX]\s*(\{[0-9A-Fa-f\-]{36}\})", RegexOptions.IgnoreCase)]
    private static partial Regex MsiCommand();

    [GeneratedRegex(@"^""?winget(?:\.exe)?""?\s+uninstall\s+--product-code\s+""?([^\s""]+)""?\z", RegexOptions.IgnoreCase)]
    private static partial Regex WingetCommand();
}
