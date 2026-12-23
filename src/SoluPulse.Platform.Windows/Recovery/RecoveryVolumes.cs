using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>Volume avec une lettre où chercher des fichiers supprimés.</summary>
/// <param name="FileSystem">Vide si Windows ne sait plus lire le volume.</param>
/// <param name="Fingerprint">Change si un autre support prend la même lettre, ou si le volume est formaté.</param>
public sealed record RecoverableVolume(
    string Letter,
    string Label,
    string FileSystem,
    ulong Size,
    string Disk,
    bool External,
    bool Ssd,
    bool System,
    bool Locked,
    string Fingerprint);

/// <summary>Volumes de tous les disques, celui de Windows compris : la récupération ne fait que lire.</summary>
public static class RecoveryVolumes
{
    private const ushort NvmeBus = 17;
    private const ushort SsdMedia = 4;

    public static IReadOnlyList<RecoverableVolume> List() => Read("");

    /// <summary>Le volume qui porte cette lettre, relu à l'instant.</summary>
    public static RecoverableVolume? Find(string letter)
    {
        if (!ExternalDisks.IsDriveLetter(letter))
        {
            return null;
        }

        foreach (var partition in Wmi.Query(ExternalDisks.StorageScope, "SELECT DiskNumber, DriveLetter FROM MSFT_Partition"))
        {
            if (string.Equals($"{Wmi.Get<char>(partition, "DriveLetter")}:", letter, StringComparison.OrdinalIgnoreCase))
            {
                return Read(string.Create(CultureInfo.InvariantCulture, $" WHERE Number = {Wmi.Get<uint>(partition, "DiskNumber")}")).FirstOrDefault(v => v.Letter == letter);
            }
        }

        return null;
    }

    private static List<RecoverableVolume> Read(string filter)
    {
        var volumes = new List<RecoverableVolume>();
        var locked = ExternalDisks.LockedVolumes();
        foreach (var disk in Wmi.Query(ExternalDisks.StorageScope, $"SELECT Number, FriendlyName, SerialNumber, BusType, IsOffline FROM MSFT_Disk{filter}"))
        {
            if (Wmi.Get<bool>(disk, "IsOffline"))
            {
                continue;
            }

            var number = (int)Wmi.Get<uint>(disk, "Number");
            var bus = Wmi.Get<ushort>(disk, "BusType");
            var model = (Wmi.Get<string>(disk, "FriendlyName") ?? $"Disque {number}").Trim();
            var serial = (Wmi.Get<string>(disk, "SerialNumber") ?? "").Trim();
            var physical = Wmi.QueryFirst(ExternalDisks.StorageScope, $"SELECT MediaType FROM MSFT_PhysicalDisk WHERE DeviceId = '{number}'");
            var ssd = bus == NvmeBus || (physical is not null && Wmi.Get<ushort>(physical, "MediaType") == SsdMedia) || DeviceIo.SupportsTrim(number);
            volumes.AddRange(ExternalDisks.Volumes(number, locked).Where(v => v.Letter.Length > 0).Select(v => new RecoverableVolume(
                v.Letter, v.Label, string.Equals(v.FileSystem, "RAW", StringComparison.OrdinalIgnoreCase) ? "" : v.FileSystem, v.Size, model,
                External: bus is 4 or 7 or 12 or 13,
                ssd,
                System: string.Equals(v.Letter, ExternalDisks.SystemRoot, StringComparison.OrdinalIgnoreCase),
                v.Locked,
                Fingerprint(string.Create(CultureInfo.InvariantCulture, $"{number}|{serial}|{model}|{v.VolumePath}|{v.Size}|{VolumeIdentity.Of(v.Letter + @"\")}")))));
        }

        return volumes.OrderBy(v => v.Letter, StringComparer.Ordinal).ToList();
    }

    /// <summary>Une empreinte et non le texte : le numéro de série du disque n'a pas à circuler.</summary>
    private static string Fingerprint(string identity) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
}
