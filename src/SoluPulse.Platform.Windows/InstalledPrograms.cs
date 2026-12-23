using System.Globalization;
using Microsoft.Win32;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows;

/// <summary>Programmes installés, lus dans les clés de désinstallation de Windows (machine et utilisateurs).</summary>
public static class InstalledPrograms
{
    /// <param name="HasUninstaller">
    /// Le programme indique comment le désinstaller. La commande elle-même n'est ni gardée ni transmise :
    /// l'application la relit dans le registre, à partir de <paramref name="Origin"/> et <paramref name="Key"/>.
    /// </param>
    /// <param name="Origin">Où la clé se trouve : <see cref="Machine"/>, <see cref="Machine32"/> ou <see cref="User"/>.</param>
    /// <param name="UserSid">Le compte qui l'a installé pour lui seul ; <c>null</c> s'il est installé pour tout le PC.</param>
    public sealed record Program(
        string Name,
        string? Version,
        string? Publisher,
        string? InstallLocation = null,
        string? DisplayIcon = null,
        long? SizeKb = null,
        DateOnly? InstallDate = null,
        bool HasUninstaller = false,
        string Key = "",
        string Origin = Machine,
        string? UserSid = null);

    public const string Machine = "machine";
    public const string Machine32 = "machine32";
    public const string User = "utilisateur";

    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ];

    public static IReadOnlyList<Program> All()
    {
        var programs = new List<Program>();
        Read(Registry.LocalMachine.OpenSubKey(UninstallKeys[0]), programs, Machine, null);
        Read(Registry.LocalMachine.OpenSubKey(UninstallKeys[1]), programs, Machine32, null);

        foreach (var profile in UserProfiles.All())
        {
            Read(profile.OpenKey(UninstallKeys[0]), programs, User, profile.Sid);
        }

        return programs;
    }

    internal static DateOnly? ParseInstallDate(string? text) =>
        text is { Length: 8 } && DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static void Read(RegistryKey? root, List<Program> programs, string origin, string? sid)
    {
        using (root)
        {
            if (root is null)
            {
                return;
            }

            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("DisplayName") is not string display || display.Length == 0 || key.GetValue("SystemComponent") is 1
                    || key.GetValue("ParentKeyName") is string)
                {
                    continue;
                }

                programs.Add(new Program(
                    display.Trim(),
                    key.GetValue("DisplayVersion") as string,
                    key.GetValue("Publisher") as string,
                    (key.GetValue("InstallLocation") as string)?.Trim().Trim('"'),
                    (key.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim().Trim('"'),
                    key.GetValue("EstimatedSize") is int size && size > 0 ? size : null,
                    ParseInstallDate(key.GetValue("InstallDate") as string),
                    key.GetValue("UninstallString") is string { Length: > 0 },
                    name,
                    origin,
                    sid));
            }
        }
    }
}
