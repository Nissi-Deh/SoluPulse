using System.Globalization;
using System.Runtime.InteropServices;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Reconnaît une clé USB : deux clés branchées l'une après l'autre reçoivent souvent la même lettre. Le
/// numéro de série du volume est donné au formatage ; la taille écarte deux clés copiées l'une sur l'autre.
/// </summary>
internal static unsafe partial class VolumeIdentity
{
    /// <summary>L'identité du volume « E:\ », ou <c>null</c> s'il n'est pas lisible.</summary>
    public static string? Of(string root)
    {
        try
        {
            return GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0)
                ? string.Create(CultureInfo.InvariantCulture, $"{serial:X8}-{new DriveInfo(root).TotalSize}")
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, char* name, uint nameLength, out uint serial, out uint maximumComponent, out uint flags, char* fileSystem, uint fileSystemLength);
}
