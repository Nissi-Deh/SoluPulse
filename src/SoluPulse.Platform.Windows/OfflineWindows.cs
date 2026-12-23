using System.Buffers.Binary;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Collectors;

namespace SoluPulse.Platform.Windows;

/// <summary>Un constat sur un Windows qui ne démarre plus, avec la réparation à tenter.</summary>
public sealed record OfflineFinding(string Severity, string Title, string Text, string? ActionId);

/// <summary>Un écran bleu retrouvé dans le journal ou dans un fichier de vidage du disque.</summary>
public sealed record OfflineCrash(DateTime When, uint Code)
{
    public string Name => BugCheck.NameOf(Code) ?? BugCheck.Format(Code);
}

/// <summary>Un pilote ajouté à ce Windows (fichier oemNN.inf), par date d'installation.</summary>
public sealed record OfflineDriver(string PublishedName, string OriginalName, string Provider, string Class, DateTime Installed);

public sealed record OfflineReport(
    string Letter,
    string Version,
    DateTime? LastRun,
    IReadOnlyList<OfflineCrash> Crashes,
    IReadOnlyList<OfflineFinding> Findings,
    IReadOnlyList<(string Label, string Value)> Details);

/// <summary>
/// Diagnostic d'un Windows installé sur un disque branché (retiré d'un PC qui ne démarre plus) :
/// on lit ses journaux, ses fichiers de vidage et ses dossiers, sans rien y modifier.
/// </summary>
public static class OfflineWindows
{
    private const int MaxEvents = 400;

    public static OfflineReport Analyze(string letter, string? efiVolumePath)
    {
        var root = letter + @"\";
        var windows = Path.Combine(root, "Windows");
        var version = ExternalDisks.WindowsVersionOn(letter) ?? throw new InvalidOperationException($"Aucun Windows trouvé sur {letter}.");
        var findings = new List<OfflineFinding>();
        var details = new List<(string, string)> { ("Système", ExternalDisks.WindowsName(version)) };

        var system = Path.Combine(windows, "System32", "winevt", "Logs", "System.evtx");
        var events = File.Exists(system) ? ReadEvents(system) : [];
        var lastRun = events.Count > 0 ? events.Max(e => e.When) : (DateTime?)null;
        if (lastRun is { } last)
        {
            details.Add(("Dernière activité enregistrée", last.ToLocalTime().ToString("dddd d MMMM yyyy à HH:mm", CultureInfo.CurrentCulture)));
        }

        // Écrans bleus des 30 derniers jours d'activité : journal et fichiers de vidage.
        var since = (lastRun ?? DateTime.UtcNow).AddDays(-30);
        var crashes = events.Where(e => e.Kind == EventKind.BugCheck && e.Code is not null && e.When >= since)
            .Select(e => new OfflineCrash(e.When, e.Code!.Value))
            .Concat(Minidumps(windows).Where(c => c.When >= since))
            .GroupBy(c => (c.Code, Minute: new DateTime(c.When.Ticks - (c.When.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc)))
            .Select(g => g.First())
            .OrderByDescending(c => c.When)
            .ToList();
        if (crashes.Count > 0)
        {
            details.Add(("Écrans bleus (30 jours)", crashes.Count.ToString(CultureInfo.InvariantCulture)));
            findings.Add(CrashFinding(crashes));
        }

        var powerLosses = events.Count(e => e.Kind == EventKind.UnexpectedShutdown && e.When >= since);
        if (powerLosses >= 3 && crashes.Count == 0)
        {
            findings.Add(new("attention", $"{powerLosses} arrêts brutaux sans écran bleu",
                "Le PC s'est éteint d'un coup plusieurs fois : coupures de courant, alimentation ou batterie défaillante, ou surchauffe. Vérifiez le chargeur et le ventilateur de ce PC.",
                ActionIds.GuidePowerSupply));
        }

        var diskErrors = events.Count(e => e.Kind == EventKind.DiskError && e.When >= since);
        if (diskErrors > 0)
        {
            findings.Add(new("critique", $"{diskErrors} erreur(s) de disque dans le journal",
                "Windows n'arrivait plus à lire certaines zones du disque. Copiez les fichiers importants avant toute réparation, puis lancez le test de surface : un disque qui se dégrade peut empêcher Windows de démarrer.",
                ActionIds.GuideExternalRescue));
        }

        if (File.Exists(Path.Combine(windows, "WinSxS", "pending.xml")))
        {
            findings.Add(new("critique", "Une mise à jour est restée en cours d'installation",
                "Une mise à jour interrompue empêche souvent Windows de démarrer (redémarrages en boucle, « Préparation de Windows » sans fin). Annulez les opérations en attente.",
                ActionIds.RevertOfflinePending));
        }

        if (efiVolumePath is not null && !File.Exists(Path.Combine(efiVolumePath, "EFI", "Microsoft", "Boot", "BCD")))
        {
            findings.Add(new("critique", "Les fichiers de démarrage de Windows sont absents",
                "La partition de démarrage ne contient plus la configuration de démarrage de Windows : le PC affiche « aucun système » ou démarre sur le BIOS. Réparez le démarrage.",
                ActionIds.RepairOfflineBoot));
        }
        else if (efiVolumePath is null)
        {
            details.Add(("Partition de démarrage", "aucune sur ce disque (démarrage par le BIOS, ou disque de données)"));
        }

        var drivers = Drivers(letter);
        var recent = drivers.Where(d => lastRun is { } run && d.Installed >= run.AddDays(-7)).ToList();
        if (recent.Count > 0)
        {
            findings.Add(new("attention", $"{recent.Count} pilote(s) installé(s) dans les 7 jours avant la panne",
                "Dernier : " + string.Join(", ", recent.Take(3).Select(d => $"{d.Provider} ({d.Class}, {d.OriginalName})")) + ". Un nouveau pilote est une cause fréquente d'écran bleu au démarrage : vous pouvez le retirer de ce Windows.",
                ActionIds.RemoveOfflineDriver));
        }

        if (findings.Count == 0)
        {
            findings.Add(new("information", "Aucune cause évidente trouvée",
                "Lancez d'abord la vérification du système de fichiers, puis la réparation des fichiers de Windows (SFC). Si le PC ne démarre toujours pas, réparez le démarrage.",
                ActionIds.RepairOfflineFiles));
        }

        details.Add(("Pilotes ajoutés", drivers.Count.ToString(CultureInfo.InvariantCulture)));
        return new OfflineReport(letter, version, lastRun, crashes, findings, details);
    }

    /// <summary>Les pilotes ajoutés (oemNN.inf), du plus récent au plus ancien.</summary>
    public static IReadOnlyList<OfflineDriver> Drivers(string letter)
    {
        var folder = Path.Combine(letter + @"\", "Windows", "INF");
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return Directory.EnumerateFiles(folder, "oem*.inf")
            .Select(path => ReadInf(path))
            .OfType<OfflineDriver>()
            .OrderByDescending(d => d.Installed)
            .ToList();
    }

    /// <summary>Le dossier du magasin de pilotes qui contient ce pilote : sa copie de sauvegarde.</summary>
    public static string? DriverStoreFolder(string letter, OfflineDriver driver)
    {
        var repository = Path.Combine(letter + @"\", "Windows", "System32", "DriverStore", "FileRepository");
        if (!Directory.Exists(repository))
        {
            return null;
        }

        var published = File.ReadAllBytes(Path.Combine(letter + @"\", "Windows", "INF", driver.PublishedName));
        return Directory.EnumerateDirectories(repository, Path.GetFileNameWithoutExtension(driver.OriginalName) + ".inf_*")
            .FirstOrDefault(dir => File.Exists(Path.Combine(dir, driver.OriginalName))
                && File.ReadAllBytes(Path.Combine(dir, driver.OriginalName)).AsSpan().SequenceEqual(published));
    }

    internal static OfflineDriver? ReadInf(string path)
    {
        try
        {
            // Les INF sont en ANSI ou en UTF-16 avec marque d'ordre : la lecture reconnaît la marque.
            var lines = File.ReadAllLines(path, Encoding.Latin1);
            return ParseInf(Path.GetFileName(path), lines, File.GetCreationTimeUtc(path));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Section [Version] : Provider et Class, avec les %chaînes% résolues dans [Strings]. Le nom
    /// d'origine du pilote est dans le commentaire laissé par Windows ou, à défaut, dans CatalogFile.
    /// </summary>
    internal static OfflineDriver ParseInf(string publishedName, IEnumerable<string> lines, DateTime installed)
    {
        var section = "";
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            var semicolon = line.IndexOf(';', StringComparison.Ordinal);
            if (semicolon >= 0 && !line[..semicolon].Contains('"', StringComparison.Ordinal))
            {
                line = line[..semicolon].Trim();
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim().Trim('"');
            if (section.Equals("Version", StringComparison.OrdinalIgnoreCase))
            {
                values[key] = value;
            }
            else if (section.StartsWith("Strings", StringComparison.OrdinalIgnoreCase))
            {
                strings.TryAdd(key, value);
            }
        }

        string Resolve(string key)
        {
            var value = values.GetValueOrDefault(key, "");
            return value.StartsWith('%') && value.EndsWith('%') && value.Length > 2
                ? strings.GetValueOrDefault(value[1..^1], value.Trim('%'))
                : value;
        }

        var catalog = values.GetValueOrDefault("CatalogFile", "");
        var original = catalog.Length > 0 ? Path.ChangeExtension(catalog, ".inf") : publishedName;
        return new OfflineDriver(publishedName, original.ToLowerInvariant(), Resolve("Provider") is { Length: > 0 } p ? p : "Fabricant inconnu", Resolve("Class") is { Length: > 0 } c ? c : "Autre", installed);
    }

    /// <summary>Code d'arrêt d'un fichier de vidage 64 bits : en-tête « PAGEDU64 », code à l'octet 0x38.</summary>
    internal static uint? DumpBugCheck(ReadOnlySpan<byte> header) =>
        header.Length >= 0x40 && header[..8].SequenceEqual("PAGEDU64"u8)
            ? BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..])
            : null;

    private static IEnumerable<OfflineCrash> Minidumps(string windows)
    {
        var folder = Path.Combine(windows, "Minidump");
        var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.dmp").ToList() : [];
        if (File.Exists(Path.Combine(windows, "MEMORY.DMP")))
        {
            files.Add(Path.Combine(windows, "MEMORY.DMP"));
        }

        foreach (var file in files)
        {
            uint? code = null;
            try
            {
                using var stream = File.OpenRead(file);
                var header = new byte[0x40];
                if (stream.Read(header) == header.Length)
                {
                    code = DumpBugCheck(header);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (code is { } value)
            {
                yield return new OfflineCrash(File.GetLastWriteTimeUtc(file), value);
            }
        }
    }

    private static OfflineFinding CrashFinding(List<OfflineCrash> crashes)
    {
        var main = crashes.GroupBy(c => c.Code).OrderByDescending(g => g.Count()).First();
        var code = main.Key;
        var title = $"{crashes.Count} écran(s) bleu(s), surtout {main.First().Name} ({BugCheck.Format(code)})";
        return code switch
        {
            0x7B => new("critique", title, "Windows ne trouve plus son disque au démarrage : réglage SATA (AHCI/RAID) changé dans le BIOS, pilote de stockage abîmé ou disque défaillant. Vérifiez le réglage du BIOS, puis réparez les fichiers de Windows.", ActionIds.RepairOfflineFiles),
            0xED or 0x24 => new("critique", title, "Le système de fichiers du disque est abîmé. Réparez-le d'abord, puis lancez la réparation des fichiers de Windows.", ActionIds.RepairExternalFileSystem),
            0xEF or 0xF4 or 0xC000021A => new("critique", title, "Un processus vital de Windows s'arrête : fichiers système abîmés le plus souvent, parfois après une mise à jour. Réparez les fichiers de Windows (SFC), puis l'image (DISM).", ActionIds.RepairOfflineFiles),
            _ when BugCheck.FamilyOf(code) == BugCheckFamily.Memoire => new("critique", title, "Erreurs de mémoire vive : testez la RAM de ce PC (outil « Diagnostic de mémoire Windows » ou MemTest86) et nettoyez les contacts des barrettes.", ActionIds.GuideMemoryTest),
            _ when BugCheck.FamilyOf(code) == BugCheckFamily.Materiel => new("critique", title, "Erreur matérielle signalée par le processeur : surchauffe, alimentation ou processeur. Nettoyez le ventilateur de ce PC et vérifiez son alimentation.", ActionIds.GuideCooling),
            _ when BugCheck.FamilyOf(code) == BugCheckFamily.Stockage => new("critique", title, "Windows n'arrive plus à lire son disque : lancez le test de surface et copiez les fichiers importants.", ActionIds.GuideExternalRescue),
            _ when BugCheck.FamilyOf(code) == BugCheckFamily.Graphique => new("attention", title, "Le pilote de la carte graphique plante : retirez le dernier pilote graphique installé sur ce Windows.", ActionIds.RemoveOfflineDriver),
            _ => new("critique", title, "Ce type d'écran bleu vient le plus souvent d'un pilote. Retirez le dernier pilote installé sur ce Windows, puis réparez les fichiers de Windows.", ActionIds.RemoveOfflineDriver),
        };
    }

    private enum EventKind
    {
        BugCheck,
        UnexpectedShutdown,
        DiskError,
        Other,
    }

    private sealed record OfflineEvent(DateTime When, EventKind Kind, uint? Code);

    private static List<OfflineEvent> ReadEvents(string path)
    {
        var events = new List<OfflineEvent>();
        try
        {
            // Les plus récents d'abord : le dernier événement dit quand Windows a tourné pour la dernière fois.
            using var reader = new EventLogReader(new EventLogQuery(path, PathType.FilePath, "*") { ReverseDirection = true });
            var lastSeen = 0;
            for (var record = reader.ReadEvent(); record is not null && lastSeen < 20_000; record = reader.ReadEvent(), lastSeen++)
            {
                using (record)
                {
                    var when = record.TimeCreated?.ToUniversalTime() ?? DateTime.MinValue;
                    var kind = Classify(record.ProviderName, record.Id);
                    if (events.Count == 0)
                    {
                        events.Add(new OfflineEvent(when, EventKind.Other, null));
                    }

                    if (kind == EventKind.Other)
                    {
                        continue;
                    }

                    uint? code = kind == EventKind.BugCheck ? BugCheck.ParseCode(XDocument.Parse(record.ToXml())) : null;
                    events.Add(new OfflineEvent(when, kind, code));
                    if (events.Count >= MaxEvents)
                    {
                        break;
                    }
                }
            }
        }
        catch (EventLogException)
        {
            // Journal abîmé ou d'une version trop différente : le reste du diagnostic continue.
        }

        return events;
    }

    private static EventKind Classify(string? provider, int id) => (provider, id) switch
    {
        ("Microsoft-Windows-WER-SystemErrorReporting", 1001) => EventKind.BugCheck,
        ("Microsoft-Windows-Kernel-Power", 41) => EventKind.UnexpectedShutdown,
        ("disk", 7 or 51 or 153) or ("Disk", 7 or 51 or 153) or ("Ntfs", 55 or 98) or ("Microsoft-Windows-Ntfs", 55 or 98) => EventKind.DiskError,
        _ => EventKind.Other,
    };
}
