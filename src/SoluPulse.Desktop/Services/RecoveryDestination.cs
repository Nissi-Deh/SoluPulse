using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SoluPulse.Desktop.Services;

/// <summary>Volume où se trouve un dossier, tel que Windows le voit après avoir suivi les raccourcis et les points de montage.</summary>
/// <param name="Device">Volume réel, « \Device\HarddiskVolume5 » ; vide s'il est inconnu.</param>
/// <param name="Serial">Numéro de série du système de fichiers ; 0 s'il est inconnu.</param>
/// <param name="Remote">Dossier d'un autre ordinateur, ou partagé par celui-ci.</param>
/// <param name="FileSystem">NTFS, exFAT, FAT32…</param>
/// <param name="Free">Place libre pour l'utilisateur, en octets.</param>
public sealed partial record RecoveryDestination(string Device, uint Serial, bool Remote, string FileSystem, long Free)
{
    /// <summary>Le plus grand fichier que FAT32 accepte : 4 Go moins un octet.</summary>
    private const long LargestOnFat = uint.MaxValue;

    public bool Accepts(long size) => size <= LargestOnFat || FileSystem is not ("FAT32" or "FAT");

    /// <summary>
    /// Pourquoi ce dossier ne convient pas, ou <c>null</c>. Écrire sur le support examiné effacerait ce qu'on cherche :
    /// dans le doute, c'est non.
    /// </summary>
    /// <param name="sources">Le support examiné, relu maintenant et tel qu'il était au début de la recherche.</param>
    /// <param name="needed">Taille totale des fichiers cochés, en octets.</param>
    public string? Refusal(IReadOnlyList<RecoveryDestination> sources, long needed)
    {
        if (sources.All(s => s.Device.Length == 0))
        {
            return "Le support des fichiers supprimés n'est plus branché. Rebranchez-le, puis relancez la recherche.";
        }

        if (Device.Length == 0)
        {
            return "SoluPulse n'arrive pas à savoir sur quel disque se trouve ce dossier. Choisissez-en un autre.";
        }

        if (sources.Any(IsSameVolume))
        {
            return "Ce dossier est sur le support où se trouvent les fichiers supprimés : y écrire les effacerait. Choisissez un dossier sur un autre disque ou une autre clé.";
        }

        return needed > Free
            ? $"Il n'y a pas assez de place ici : il faut {Bytes.Text(needed)}, il reste {Bytes.Text(Free)}. Choisissez un autre disque ou cochez moins de fichiers."
            : null;
    }

    /// <summary>Un partage qui ne donne pas son numéro de série : rien ne dit s'il est, ou non, sur le support examiné.</summary>
    public bool IsUnknownShare => Remote && Serial == 0;

    /// <summary>Un partage de ce même PC (« \\localhost\photos ») cache son vrai volume : seul son numéro de série le trahit.</summary>
    internal bool IsSameVolume(RecoveryDestination source) =>
        Remote
            ? Serial != 0 && Serial == source.Serial
            : source.Device.Length > 0 && string.Equals(Device, source.Device, StringComparison.OrdinalIgnoreCase);

    /// <summary>« \Device\HarddiskVolume5\Photos » donne « \Device\HarddiskVolume5 », et si le dossier vient du réseau.</summary>
    internal static (string Device, bool Remote) Split(string devicePath)
    {
        const string prefix = @"\Device\";
        if (!devicePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return ("", false);
        }

        var end = devicePath.IndexOf('\\', prefix.Length);
        var device = end < 0 ? devicePath : devicePath[..end];
        var name = device[prefix.Length..];
        return (device, name.Equals("Mup", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Redirector", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Lit le volume réel d'un dossier. Il est ouvert puis relu par Windows : une jonction ne trompe pas la comparaison.</summary>
    /// <exception cref="IOException">Le dossier n'est pas accessible.</exception>
    public static RecoveryDestination Read(string folder)
    {
        using var handle = OpenFolder(folder);
        if (handle.IsInvalid)
        {
            throw new IOException("Ce dossier n'est pas accessible.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        var (device, remote) = Split(RealPath(handle));
        var fileSystem = new char[64];
        if (!NativeMethods.GetVolumeInformationByHandle(handle, null, 0, out var serial, out _, out _, fileSystem, (uint)fileSystem.Length))
        {
            serial = 0;
        }

        if (!NativeMethods.GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(folder) ? folder : folder + @"\", out var free, out _, out _))
        {
            throw new IOException("Ce dossier n'est pas accessible.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return new RecoveryDestination(device, serial, remote, new string(fileSystem).TrimEnd('\0'), (long)Math.Min(free, long.MaxValue));
    }

    /// <summary>Chemin que Windows donne à un dossier une fois les raccourcis suivis ; vide s'il est inconnu.</summary>
    internal static string RealPath(string folder)
    {
        using var handle = OpenFolder(folder);
        return handle.IsInvalid ? "" : RealPath(handle);
    }

    internal static string RealPath(SafeFileHandle handle)
    {
        var path = new char[32768];
        var length = NativeMethods.GetFinalPathNameByHandle(handle, path, (uint)path.Length, 2);
        return length > 0 && length < path.Length ? new string(path, 0, (int)length) : "";
    }

    private static SafeFileHandle OpenFolder(string folder) => NativeMethods.CreateFile(folder, 0x80, 7, 0, 3, 0x02000000, 0);

    /// <summary>Le support examiné. Il peut être illisible pour Windows (formaté, abîmé) : son volume est connu quand même.</summary>
    /// <param name="letter">« E: »</param>
    public static RecoveryDestination ReadSource(string letter)
    {
        var target = new char[1024];
        var length = NativeMethods.QueryDosDevice(letter, target, (uint)target.Length);
        var device = length > 0 ? new string(target, 0, Array.IndexOf(target, '\0')) : "";
        if (!NativeMethods.GetVolumeInformation(letter + @"\", null, 0, out var serial, out _, out _, null, 0))
        {
            serial = 0;
        }

        return new RecoveryDestination(device, serial, false, "", 0);
    }

    private static partial class NativeMethods
    {
        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        internal static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

        [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        internal static partial uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

        [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetVolumeInformationByHandle(SafeFileHandle file, char[]? label, uint labelLength, out uint serial, out uint longestName, out uint flags, [Out] char[]? fileSystem, uint fileSystemLength);

        [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetVolumeInformation(string root, char[]? label, uint labelLength, out uint serial, out uint longestName, out uint flags, char[]? fileSystem, uint fileSystemLength);

        [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        internal static partial uint QueryDosDevice(string device, [Out] char[] target, uint length);

        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetDiskFreeSpaceEx(string folder, out ulong available, out ulong total, out ulong free);
    }
}

/// <summary>Taille lisible : « 512 octets », « 34 Ko », « 3,2 Mo », « 64 Go ».</summary>
public static class Bytes
{
    public static string Text(long bytes)
    {
        var culture = Loc.Culture;
        return bytes switch
        {
            1 => "1 octet",
            < 1_000 => $"{Math.Max(0, bytes)} octets",
            < 1_000_000 => string.Create(culture, $"{bytes / 1e3:0} Ko"),
            < 1_000_000_000 => string.Create(culture, $"{bytes / 1e6:0.#} Mo"),
            < 1_000_000_000_000 => string.Create(culture, $"{bytes / 1e9:0.##} Go"),
            _ => string.Create(culture, $"{bytes / 1e12:0.##} To"),
        };
    }

    /// <summary>Taille annoncée par le support, ramenée à une valeur que les additions supportent.</summary>
    public static long Safe(ulong announced) => (long)Math.Min(announced, 1_000_000_000_000_000);
}
