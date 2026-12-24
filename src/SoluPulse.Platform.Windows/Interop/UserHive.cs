using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Écriture dans le registre d'un utilisateur, à appeler sous son identité (<see cref="UserSession"/>). Il
/// peut y placer des liens vers d'autres clés : l'emplacement réel de la clé ouverte est vérifié.
/// </summary>
internal static unsafe partial class UserHive
{
    private const int KeyNameInformation = 3;

    /// <summary>La clé en écriture, créée au besoin ; <c>null</c> si le registre de ce compte n'est pas chargé.</summary>
    public static RegistryKey? OpenWritable(string sid, string subKey)
    {
        using (var hive = Registry.Users.OpenSubKey(sid))
        {
            if (hive is null)
            {
                return null;
            }
        }

        var path = $@"{sid}\{subKey}";
        var key = Registry.Users.OpenSubKey(path, writable: true) ?? Registry.Users.CreateSubKey(path, writable: true);
        if (IsGenuine(key))
        {
            return key;
        }

        key.Dispose();
        throw new IOException("Un réglage de ce compte est un lien vers une autre partie du registre : opération arrêtée.");
    }

    /// <summary>Vrai si la clé ouverte est bien celle demandée, sans être passée par un lien.</summary>
    internal static bool IsGenuine(RegistryKey key)
    {
        var separator = key.Name.IndexOf('\\', StringComparison.Ordinal);
        var root = (separator < 0 ? key.Name : key.Name[..separator]) switch
        {
            "HKEY_USERS" => @"\REGISTRY\USER",
            "HKEY_LOCAL_MACHINE" => @"\REGISTRY\MACHINE",
            _ => null,
        };
        return root is not null
            && string.Equals(RealName(key.Handle), separator < 0 ? root : root + key.Name[separator..], StringComparison.OrdinalIgnoreCase);
    }

    private static string? RealName(SafeRegistryHandle handle)
    {
        // KEY_NAME_INFORMATION : la longueur du nom en octets, puis le nom. Un nom de clé complet tient largement.
        var buffer = new byte[8192];
        fixed (byte* pointer = buffer)
        {
            return NtQueryKey(handle, KeyNameInformation, pointer, (uint)buffer.Length, out _) == 0
                ? new string((char*)(pointer + sizeof(uint)), 0, (int)(*(uint*)pointer / sizeof(char)))
                : null;
        }
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryKey(SafeRegistryHandle key, int kind, byte* information, uint length, out uint returned);
}
