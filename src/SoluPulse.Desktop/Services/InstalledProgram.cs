using Microsoft.Win32;

namespace SoluPulse.Desktop.Services;

/// <summary>Ce que la clé de désinstallation d'un programme dit de lui.</summary>
public sealed record ProgramEntry(string Name, string? Command, string? Icon = null, string? Location = null);

/// <summary>Accès en lecture aux clés de désinstallation ; remplacé par un faux dans les tests.</summary>
public interface IProgramRegistry
{
    /// <summary>
    /// La fiche du programme, ou <c>null</c> s'il n'est plus installé. Une clé illisible lève une exception : elle ne
    /// passe jamais pour une désinstallation.
    /// </summary>
    /// <param name="origin">« machine », « machine32 » ou « utilisateur ».</param>
    /// <param name="key">Nom de la clé de désinstallation.</param>
    ProgramEntry? Read(string origin, string key);
}

/// <summary>
/// Le service ne donne que l'emplacement de la clé et son nom. Elle est relue ici, dans les réglages du PC ou dans
/// ceux de cet utilisateur : jamais ceux d'un autre compte.
/// </summary>
public sealed class WindowsPrograms : IProgramRegistry
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallKey32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Un nom de clé ne contient jamais « \ » : il désignerait une autre partie du registre.</summary>
    public static bool IsValid(string origin, string key) =>
        origin is "machine" or "machine32" or "utilisateur"
        && key.Length is > 0 and <= 255 && !key.Contains('\\', StringComparison.Ordinal) && !key.Contains('\0', StringComparison.Ordinal);

    public ProgramEntry? Read(string origin, string key)
    {
        if (!IsValid(origin, key))
        {
            throw new InvalidOperationException("Clé de désinstallation invalide.");
        }

        using var program = origin switch
        {
            "machine" => Registry.LocalMachine.OpenSubKey($@"{UninstallKey}\{key}"),
            "machine32" => Registry.LocalMachine.OpenSubKey($@"{UninstallKey32}\{key}"),
            _ => Registry.CurrentUser.OpenSubKey($@"{UninstallKey}\{key}"),
        };

        // Une clé sans nom affiché est un reste : Windows ne la montre plus parmi les applications installées.
        return program?.GetValue("DisplayName") is string name && name.Trim().Length > 0
            ? new ProgramEntry(name.Trim(), program.GetValue("UninstallString") as string, program.GetValue("DisplayIcon") as string, program.GetValue("InstallLocation") as string)
            : null;
    }
}

/// <summary>Chemins trouvés dans le registre : seuls les fichiers de ce PC sont lus ou lancés.</summary>
internal static class LocalFile
{
    /// <summary>« C:\… » sur un disque de ce PC : jamais un chemin du réseau, ni « \\?\ » ou « \\.\ ».</summary>
    public static bool IsOnThisPc(string path)
    {
        if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
        {
            return false;
        }

        return new DriveInfo(path[..1]).DriveType is not (DriveType.Network or DriveType.NoRootDirectory);
    }
}
