using System.Diagnostics;
using System.Globalization;
using System.Management;
using SoluPulse.Platform.Windows.Collectors;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows;

/// <summary>Un volume d'un disque branché (externe ou secondaire).</summary>
/// <param name="Letter">« E: », ou vide pour une partition sans lettre (EFI, récupération).</param>
/// <param name="WindowsVersion">Version de Windows installée sur ce volume, s'il en contient un.</param>
public sealed record DiskVolume(
    string Letter,
    string Label,
    string FileSystem,
    string Kind,
    ulong Size,
    ulong Free,
    bool Locked,
    bool? Dirty,
    string? WindowsVersion,
    string? VolumePath);

/// <summary>Le relevé de santé d'un disque, tel qu'on a pu le lire.</summary>
public sealed record DiskHealthData
{
    public ushort HealthStatus { get; init; } = 5;

    public IReadOnlyDictionary<byte, long>? Smart { get; init; }

    public NvmeHealth? Nvme { get; init; }

    public long? ReadErrorsUncorrected { get; init; }

    public long? PowerOnHours { get; init; }

    public double? Temperature { get; init; }

    public byte? Wear { get; init; }

    public bool IsSsd { get; init; }
}

/// <summary>Disque branché sur le PC, hors disque de Windows.</summary>
public sealed record ExternalDisk(
    int Number,
    string Model,
    string Serial,
    ulong Size,
    string Bus,
    string Media,
    bool External,
    bool Gpt,
    bool Offline,
    DiskVerdict Verdict,
    IReadOnlyList<(string Label, string Value)> Details,
    IReadOnlyList<DiskVolume> Volumes);

public enum DiskHealth
{
    Inconnu,
    Bon,
    Attention,
    Mauvais,
}

public sealed record DiskVerdict(DiskHealth Health, string Summary, IReadOnlyList<string> Findings);

/// <summary>
/// Les disques branchés sur ce PC autres que celui de Windows : disques et SSD externes, clés USB,
/// cartes SD, disque retiré d'un autre PC et branché dans un boîtier. Lecture seule.
/// </summary>
public static class ExternalDisks
{
    internal const string StorageScope = @"\\.\root\Microsoft\Windows\Storage";
    private const string CimScope = @"\\.\root\cimv2";
    private const string WmiScope = @"\\.\root\WMI";
    private const string BitLockerScope = @"\\.\root\cimv2\Security\MicrosoftVolumeEncryption";

    private static readonly Guid EfiPartition = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid RecoveryPartition = new("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
    private static readonly Guid ReservedPartition = new("e3c9e316-0b5c-4db8-817d-f92df00215ae");

    public static string SystemRoot => Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');

    public static IReadOnlyList<ExternalDisk> List() => Read("");

    /// <summary>Un seul disque, relu à l'instant : il a pu être débranché ou remplacé depuis la liste.</summary>
    public static ExternalDisk? Find(int number) =>
        number < 0 ? null : Read(string.Create(CultureInfo.InvariantCulture, $" WHERE Number = {number}")).FirstOrDefault();

    private static List<ExternalDisk> Read(string filter)
    {
        var disks = Wmi.Query(StorageScope, $"SELECT Number, FriendlyName, SerialNumber, Size, BusType, PartitionStyle, IsBoot, IsSystem, IsOffline FROM MSFT_Disk{filter}").ToList();
        if (disks.Count == 0)
        {
            return [];
        }

        var locked = LockedVolumes();
        return disks.Select(d => Describe(d, locked)).OfType<ExternalDisk>().OrderBy(d => d.Number).ToList();
    }

    /// <summary>Le disque et sa santé, ou <c>null</c> si c'est celui de Windows ou un disque virtuel.</summary>
    private static ExternalDisk? Describe(ManagementBaseObject disk, HashSet<string> locked)
    {
        var bus = Wmi.Get<ushort>(disk, "BusType");
        // Disque de Windows, disques virtuels (VHD) et espaces de stockage : hors sujet.
        if (Wmi.Get<bool>(disk, "IsBoot") || Wmi.Get<bool>(disk, "IsSystem") || bus is 14 or 15 or 16)
        {
            return null;
        }

        var number = (int)Wmi.Get<uint>(disk, "Number");
        var volumes = Volumes(number, locked);
        if (volumes.Any(v => string.Equals(v.Letter, SystemRoot, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var physical = Wmi.QueryFirst(StorageScope, $"SELECT MediaType, HealthStatus, FirmwareVersion FROM MSFT_PhysicalDisk WHERE DeviceId = '{number}'");
        var mediaType = physical is null ? (ushort)0 : Wmi.Get<ushort>(physical, "MediaType");
        var model = (Wmi.Get<string>(disk, "FriendlyName") ?? $"Disque {number}").Trim();
        var size = Wmi.Get<ulong>(disk, "Size");
        var removable = bus is 7 or 12 or 13 && IsRemovableMedia(number);
        var health = ReadHealth(number, physical, mediaType, bus);
        var verdict = Evaluate(health);

        var details = new List<(string, string)>
        {
            ("Liaison", BusLabel(bus)),
            ("Type", Media(mediaType, bus, removable, health.Nvme is not null)),
        };
        var serial = (Wmi.Get<string>(disk, "SerialNumber") ?? "").Trim();
        if (physical is not null && (Wmi.Get<string>(physical, "FirmwareVersion") ?? "").Trim() is { Length: > 0 } firmware)
        {
            details.Add(("Firmware", firmware));
            if (RiskyFirmware.Find(model, firmware) is { } risky)
            {
                verdict = verdict with { Findings = [.. verdict.Findings, risky.Advice] };
            }
        }

        AddHealthDetails(details, health);
        return new ExternalDisk(
            number, model, serial, size, BusLabel(bus), Media(mediaType, bus, removable, health.Nvme is not null),
            External: bus is 4 or 7 or 12 or 13,
            Gpt: Wmi.Get<ushort>(disk, "PartitionStyle") == 2,
            Offline: Wmi.Get<bool>(disk, "IsOffline"),
            verdict, details, volumes);
    }

    /// <summary>Les Windows installés sur un disque branché : jamais celui qui tourne.</summary>
    public static IReadOnlyList<(ExternalDisk Disk, DiskVolume Volume)> OfflineWindows() =>
        List().SelectMany(d => d.Volumes.Where(v => v.WindowsVersion is not null).Select(v => (d, v))).ToList();

    /// <summary>Le volume portant cette lettre sur un disque branché, ou null (le disque de Windows est exclu).</summary>
    public static (ExternalDisk Disk, DiskVolume Volume)? FindVolume(string letter)
    {
        foreach (var partition in Wmi.Query(StorageScope, "SELECT DiskNumber, DriveLetter FROM MSFT_Partition"))
        {
            if (string.Equals($"{Wmi.Get<char>(partition, "DriveLetter")}:", letter, StringComparison.OrdinalIgnoreCase))
            {
                return Find((int)Wmi.Get<uint>(partition, "DiskNumber")) is { } disk
                    && disk.Volumes.FirstOrDefault(v => string.Equals(v.Letter, letter, StringComparison.OrdinalIgnoreCase)) is { } volume
                    ? (disk, volume)
                    : null;
            }
        }

        return null;
    }

    /// <summary>« E: » strictement : une lettre et deux-points, rien d'autre.</summary>
    public static bool IsDriveLetter(string value) =>
        value.Length == 2 && char.IsAsciiLetterUpper(value[0]) && value[1] == ':';

    public static string WindowsName(string version)
    {
        var parts = version.Split('.');
        if (parts.Length < 3 || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
        {
            return $"Windows {version}";
        }

        var name = build >= 22000 ? "Windows 11" : build >= 10240 ? "Windows 10" : build >= 9600 ? "Windows 8.1" : build >= 7600 ? "Windows 7" : "Windows";
        return $"{name} (version {version})";
    }

    internal static List<DiskVolume> Volumes(int diskNumber, HashSet<string> locked)
    {
        var volumes = new List<DiskVolume>();
        foreach (var partition in Wmi.Query(StorageScope, $"SELECT DriveLetter, Size, GptType, MbrType, AccessPaths, IsHidden FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"))
        {
            var letterChar = Wmi.Get<char>(partition, "DriveLetter");
            var letter = char.IsAsciiLetter(letterChar) ? $"{char.ToUpperInvariant(letterChar)}:" : "";
            var paths = partition["AccessPaths"] as string[] ?? [];
            var volumePath = paths.FirstOrDefault(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
            var gpt = Guid.TryParse(Wmi.Get<string>(partition, "GptType"), out var type) ? type : Guid.Empty;
            var size = Wmi.Get<ulong>(partition, "Size");

            var kind = gpt == EfiPartition || Wmi.Get<ushort>(partition, "MbrType") == 0xEF ? "Démarrage (EFI)"
                : gpt == RecoveryPartition || Wmi.Get<ushort>(partition, "MbrType") == 0x27 ? "Récupération"
                : gpt == ReservedPartition ? "Réservée par Windows"
                : "Données";

            string fileSystem = "", label = "";
            ulong free = 0;
            if (volumePath is not null
                && Wmi.QueryFirst(StorageScope, $"SELECT FileSystem, FileSystemLabel, SizeRemaining FROM MSFT_Volume WHERE Path = '{volumePath.Replace(@"\", @"\\", StringComparison.Ordinal)}'") is { } volume)
            {
                fileSystem = Wmi.Get<string>(volume, "FileSystem") ?? "";
                label = Wmi.Get<string>(volume, "FileSystemLabel") ?? "";
                free = Wmi.Get<ulong>(volume, "SizeRemaining");
            }

            var isLocked = volumePath is not null && locked.Contains(volumePath);
            string? windows = null;
            bool? dirty = null;
            if (letter.Length > 0 && !isLocked)
            {
                dirty = DeviceIo.IsVolumeDirty(letter[0]);
                windows = WindowsVersionOn(letter);
                if (windows is not null)
                {
                    kind = "Windows";
                }
            }

            volumes.Add(new DiskVolume(letter, label, fileSystem, kind, size, free, isLocked, dirty, windows, volumePath));
        }

        return volumes;
    }

    /// <summary>Version de Windows lue sur le noyau du volume, s'il contient une installation complète.</summary>
    internal static string? WindowsVersionOn(string letter)
    {
        var kernel = Path.Combine(letter + @"\", "Windows", "System32", "ntoskrnl.exe");
        if (!File.Exists(kernel) || !File.Exists(Path.Combine(letter + @"\", "Windows", "System32", "config", "SYSTEM")))
        {
            return null;
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(kernel);
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }
        catch (IOException)
        {
            return "inconnue";
        }
    }

    /// <summary>Volumes chiffrés par BitLocker et encore verrouillés : rien n'y est lisible sans la clé.</summary>
    internal static HashSet<string> LockedVolumes()
    {
        var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(BitLockerScope, "SELECT DeviceID FROM Win32_EncryptableVolume");
            foreach (ManagementObject volume in searcher.Get())
            {
                using (volume)
                {
                    var result = volume.InvokeMethod("GetLockStatus", null, null);
                    if (result?["LockStatus"] is uint status && status == 1 && volume["DeviceID"] is string id)
                    {
                        locked.Add(id);
                    }
                }
            }
        }
        catch (ManagementException)
        {
            // BitLocker absent (Windows Famille) : aucun volume n'est verrouillé par lui.
        }

        return locked;
    }

    private static bool IsRemovableMedia(int number)
    {
        var drive = Wmi.QueryFirst(CimScope, $"SELECT MediaType FROM Win32_DiskDrive WHERE Index = {number}");
        return drive is not null && (Wmi.Get<string>(drive, "MediaType") ?? "").Contains("Removable", StringComparison.OrdinalIgnoreCase);
    }

    private static DiskHealthData ReadHealth(int number, ManagementBaseObject? physical, ushort mediaType, ushort bus)
    {
        var health = new DiskHealthData
        {
            HealthStatus = physical is null ? (ushort)5 : Wmi.Get<ushort>(physical, "HealthStatus"),
            IsSsd = mediaType == 4 || bus == 17,
        };

        try
        {
            var counter = Wmi.QueryFirst(StorageScope, $"SELECT Temperature, Wear, PowerOnHours, ReadErrorsUncorrected FROM MSFT_StorageReliabilityCounter WHERE DeviceId = '{number}'");
            if (counter is not null)
            {
                health = health with
                {
                    Temperature = counter["Temperature"] is { } t && Convert.ToDouble(t, CultureInfo.InvariantCulture) is > 0 and < 120 and var temperature ? temperature : null,
                    Wear = health.IsSsd && counter["Wear"] is { } w ? Convert.ToByte(w, CultureInfo.InvariantCulture) : null,
                    PowerOnHours = counter["PowerOnHours"] is { } h ? Convert.ToInt64(h, CultureInfo.InvariantCulture) : null,
                    ReadErrorsUncorrected = counter["ReadErrorsUncorrected"] is { } r ? Convert.ToInt64(r, CultureInfo.InvariantCulture) : null,
                };
            }
        }
        catch (ManagementException)
        {
        }

        if (DeviceIo.ReadNvmeHealth(number) is { } nvme)
        {
            return health with { Nvme = nvme, IsSsd = true, PowerOnHours = (long)nvme.PowerOnHours, Temperature = double.IsNaN(nvme.TemperatureCelsius) ? health.Temperature : nvme.TemperatureCelsius };
        }

        // SMART : par le pilote (SATA) d'abord, puis à travers le boîtier USB.
        var smart = SmartFromDriver(number) ?? (DeviceIo.ReadSmartThroughBridge(number) is { } raw ? SmartAttributes.Parse(raw) : null);
        if (smart is not null)
        {
            health = health with
            {
                Smart = smart,
                PowerOnHours = health.PowerOnHours ?? (smart.TryGetValue(9, out var hours) ? hours & 0xFFFFFFFF : null),
                Temperature = health.Temperature ?? (smart.TryGetValue(194, out var temp) && (temp & 0xFF) is > 0 and < 100 ? temp & 0xFF : null),
            };
        }

        return health;
    }

    private static IReadOnlyDictionary<byte, long>? SmartFromDriver(int number)
    {
        try
        {
            var drive = Wmi.QueryFirst(CimScope, $"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {number}");
            var pnp = drive is null ? null : Wmi.Get<string>(drive, "PNPDeviceID");
            if (pnp is null)
            {
                return null;
            }

            foreach (var data in Wmi.Query(WmiScope, "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData"))
            {
                var instance = Wmi.Get<string>(data, "InstanceName") ?? "";
                if (instance.StartsWith(pnp, StringComparison.OrdinalIgnoreCase) && data["VendorSpecific"] is byte[] raw)
                {
                    return SmartAttributes.Parse(raw);
                }
            }
        }
        catch (ManagementException)
        {
        }

        return null;
    }

    /// <summary>
    /// Le verdict sur la santé du disque. Les secteurs en attente ou illisibles annoncent une panne
    /// proche ; les erreurs de liaison (attribut 199) viennent presque toujours du câble ou du boîtier.
    /// </summary>
    public static DiskVerdict Evaluate(DiskHealthData data)
    {
        var bad = new List<string>();
        var warn = new List<string>();
        long Attr(byte id) => data.Smart is not null && data.Smart.TryGetValue(id, out var v) ? v & 0xFFFFFFFFFFFF : 0;

        if (data.HealthStatus == 2)
        {
            bad.Add("Windows signale ce disque comme défaillant.");
        }
        else if (data.HealthStatus == 1)
        {
            warn.Add("Windows signale un avertissement sur ce disque.");
        }

        if (data.Smart is not null)
        {
            var pending = Attr(SmartAttributes.PendingSectors);
            var uncorrectable = Attr(SmartAttributes.UncorrectableSectors);
            var reallocated = Attr(SmartAttributes.ReallocatedSectors);
            if (pending > 0 || uncorrectable > 0)
            {
                bad.Add($"{pending + uncorrectable} secteur(s) illisible(s) : des fichiers sont peut-être déjà abîmés et la panne peut s'aggraver vite.");
            }

            if (reallocated > 50)
            {
                bad.Add($"{reallocated} secteurs défectueux déjà remplacés : la surface du disque se dégrade.");
            }
            else if (reallocated > 0)
            {
                warn.Add($"{reallocated} secteur(s) défectueux remplacé(s) : à surveiller.");
            }

            if (Attr(SmartAttributes.ReportedUncorrectable) > 0)
            {
                warn.Add($"{Attr(SmartAttributes.ReportedUncorrectable)} erreur(s) de lecture non corrigée(s) dans l'historique du disque.");
            }

            if (Attr(SmartAttributes.CrcErrors) > 0)
            {
                warn.Add($"{Attr(SmartAttributes.CrcErrors)} erreur(s) de liaison : souvent le câble, le boîtier ou le port USB, pas le disque.");
            }
        }

        if (data.Nvme is { } nvme)
        {
            if (NvmeHealth.IsCritical(nvme.CriticalWarning))
            {
                bad.Add("Le SSD signale un avertissement critique (réserve épuisée, fiabilité dégradée ou lecture seule).");
            }

            if (nvme.PercentageUsed >= 100)
            {
                bad.Add("Le SSD a dépassé sa durée de vie prévue.");
            }
            else if (nvme.PercentageUsed >= 80)
            {
                warn.Add($"Le SSD est usé à {nvme.PercentageUsed} %.");
            }

            if (nvme.MediaErrors > 0)
            {
                warn.Add($"{nvme.MediaErrors} erreur(s) de lecture enregistrée(s) par le SSD.");
            }
        }
        else if (data.Wear is >= 80)
        {
            warn.Add($"Le SSD est usé à {data.Wear} %.");
        }

        if (data.ReadErrorsUncorrected is > 0 && data.Smart is null && data.Nvme is null)
        {
            warn.Add($"{data.ReadErrorsUncorrected} erreur(s) de lecture non corrigée(s).");
        }

        if (data.Temperature is { } temperature && temperature > (data.IsSsd ? 70 : 55))
        {
            warn.Add($"Le disque chauffe : {temperature:0} °C.");
        }

        var readable = data.Smart is not null || data.Nvme is not null || data.HealthStatus <= 2;
        if (bad.Count > 0)
        {
            return new DiskVerdict(DiskHealth.Mauvais, "Disque en mauvais état : copiez vos fichiers sans attendre, puis remplacez-le.", [.. bad, .. warn]);
        }

        if (warn.Count > 0)
        {
            return new DiskVerdict(DiskHealth.Attention, "Disque à surveiller.", warn);
        }

        return readable
            ? new DiskVerdict(DiskHealth.Bon, "Aucun signe d'usure ni d'erreur.", [])
            : new DiskVerdict(DiskHealth.Inconnu, "Le boîtier ou l'adaptateur ne transmet pas la santé du disque : lancez le test de surface pour la vérifier.", []);
    }

    private static void AddHealthDetails(List<(string, string)> details, DiskHealthData health)
    {
        if (health.PowerOnHours is { } hours and > 0)
        {
            details.Add(("Heures de fonctionnement", $"{hours:N0} h (≈ {hours / 24.0 / 365:0.#} an(s) allumé)"));
        }

        if (health.Temperature is { } temperature)
        {
            details.Add(("Température", $"{temperature:0} °C"));
        }

        if (health.Nvme is { } nvme)
        {
            details.Add(("Usure", $"{nvme.PercentageUsed} %"));
            details.Add(("Réserve", $"{nvme.AvailableSparePercent} %"));
            details.Add(("Erreurs de lecture", nvme.MediaErrors.ToString("N0", CultureInfo.CurrentCulture)));
            details.Add(("Coupures sans arrêt propre", nvme.UnsafeShutdowns.ToString("N0", CultureInfo.CurrentCulture)));
        }
        else if (health.Wear is { } wear)
        {
            details.Add(("Usure", $"{wear} %"));
        }

        if (health.Smart is { } smart)
        {
            void Row(byte id, string label)
            {
                if (smart.TryGetValue(id, out var value))
                {
                    details.Add((label, (value & 0xFFFFFFFFFFFF).ToString("N0", CultureInfo.CurrentCulture)));
                }
            }

            Row(SmartAttributes.ReallocatedSectors, "Secteurs remplacés");
            Row(SmartAttributes.PendingSectors, "Secteurs en attente");
            Row(SmartAttributes.UncorrectableSectors, "Secteurs illisibles");
            Row(SmartAttributes.ReportedUncorrectable, "Erreurs non corrigées");
            Row(SmartAttributes.CrcErrors, "Erreurs de liaison");
            Row(12, "Allumages");
        }
        else if (health.Nvme is null)
        {
            details.Add(("SMART", "non transmis par le boîtier"));
        }
    }

    private static string BusLabel(ushort bus) => bus switch
    {
        7 => "USB",
        4 => "FireWire",
        12 => "carte SD",
        13 => "carte MMC",
        17 => "NVMe (interne)",
        11 => "SATA (interne ou station d'accueil)",
        _ => StorageHealthCollector.BusName(bus) ?? "inconnue",
    };

    private static string Media(ushort mediaType, ushort bus, bool removable, bool nvme) =>
        bus is 12 or 13 ? "Carte mémoire"
        : removable ? "Clé USB"
        : nvme || bus == 17 ? "SSD NVMe"
        : mediaType == 4 ? "SSD"
        : mediaType == 3 ? "Disque dur"
        : "Disque";
}
