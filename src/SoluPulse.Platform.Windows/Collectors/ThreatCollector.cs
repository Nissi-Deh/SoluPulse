using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using SoluPulse.Core.Collection;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Collectors;

/// <summary>
/// Signes de compromission et portes ouvertes : exclusions anormales de Defender, Bureau à distance,
/// fichier hosts, proxy et DNS détournés, Wi-Fi ouverts enregistrés, programmes au démarrage et tâches
/// planifiées suspects, logiciels vulnérables, notifications et extensions des navigateurs.
/// </summary>
public sealed class ThreatCollector(TimeProvider timeProvider) : ICollector
{
    private const int MaxPreferences = 64 << 20;
    private const string DefenderScope = @"\\.\root\Microsoft\Windows\Defender";

    public string Name => "menaces";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public Task<CollectorResult> CollectAsync(CancellationToken cancellationToken)
    {
        var result = new CollectorResultBuilder(Name, timeProvider);
        var findings = new Dictionary<string, object?>();
        var restricted = new Dictionary<string, object?>();
        var profiles = UserProfiles.All();
        var accounts = profiles.ToDictionary(p => p.Sid, _ => new Dictionary<string, object?>(), StringComparer.OrdinalIgnoreCase);

        result.Try("defender_exclusions", () =>
        {
            var preference = Wmi.QueryFirst(DefenderScope, "SELECT ExclusionPath, ExclusionExtension, ExclusionProcess FROM MSFT_MpPreference");
            if (preference is null)
            {
                return;
            }

            string[] Values(string property) => (preference[property] as string[] ?? [])
                .Where(v => !v.StartsWith("N/A", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var raw = preference["ExclusionPath"] as string[] ?? [];

            // Hors du service, Defender répond « N/A: Must be an administrator » : rien à conclure.
            if (raw.Any(v => v.StartsWith("N/A", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var dangerous = DefenderExclusions.Dangerous(Values("ExclusionPath"), Values("ExclusionExtension"), Values("ExclusionProcess"));
            result.Add("securite.defender.exclusions_dangereuses", dangerous.Count, "");

            // Windows cache ces exclusions aux comptes standards : elles disent où l'antivirus ne regarde pas.
            restricted["ExclusionsDefender"] = dangerous;
        });

        result.Try("bureau_a_distance", () =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
            var enabled = key?.GetValue("fDenyTSConnections") is 0;
            result.Add("securite.bureau_a_distance_actif", enabled ? 1 : 0, "");
            findings["BureauADistance"] = enabled;
        });

        result.Try("hosts", () =>
        {
            var path = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
            if (File.Exists(path))
            {
                var suspicious = HostsFile.Suspicious(File.ReadLines(path));
                result.Add("reseau.hosts_entrees_suspectes", suspicious.Count, "");
                findings["Hosts"] = suspicious;
            }
        });

        result.Try("proxy", () =>
        {
            var count = 0;
            foreach (var profile in profiles)
            {
                var proxies = new List<string>();
                using var settings = profile.OpenKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                if (settings?.GetValue("ProxyEnable") is 1 && settings.GetValue("ProxyServer") is string server && server.Length > 0)
                {
                    proxies.Add(Short(server));
                }

                if (settings?.GetValue("AutoConfigURL") is string pac && pac.Length > 0)
                {
                    proxies.Add(Short(pac));
                }

                count += proxies.Count;
                accounts[profile.Sid]["Proxy"] = proxies;
            }

            result.Add("reseau.proxy_configure", count, "");
        });

        result.Try("dns", () =>
        {
            using var interfaces = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces");
            var servers = new List<string>();

            // Une carte débranchée ou virtuelle garde ses anciens réglages : seules les cartes en service comptent.
            var active = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .Select(n => n.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in (interfaces?.GetSubKeyNames() ?? []).Where(active.Contains))
            {
                using var adapter = interfaces!.OpenSubKey(name);
                if (adapter?.GetValue("NameServer") is string configured && configured.Length > 0)
                {
                    servers.AddRange(configured.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries));
                }
            }

            var unknown = DnsServers.Unknown(servers);
            result.Add("reseau.dns_inconnus", unknown.Count, "");
            findings["DnsManuels"] = servers.Distinct().ToList();
        });

        result.Try("wifi_ouverts", () =>
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Wlansvc", "Profiles", "Interfaces");
            if (!Directory.Exists(folder))
            {
                return;
            }

            var open = Directory.EnumerateFiles(folder, "*.xml", SearchOption.AllDirectories)
                .Select(f => WifiProfile.OpenNetworkName(XDocument.Load(f)))
                .OfType<string>()
                .Distinct()
                .ToList();
            result.Add("reseau.wifi_ouverts_enregistres", open.Count, "");
            findings["WifiOuverts"] = open;
        });

        result.Try("demarrage_suspects", () =>
        {
            var suspicious = new List<(string? Sid, string Text)>();
            foreach (var entry in StartupInventory.List().Where(e => e.Enabled))
            {
                // Un raccourci du dossier Démarrage n'est jamais signé : c'est le programme visé qui compte.
                var command = entry.Command.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ProgramPaths.ShortcutTarget(entry.Command) ?? ""
                    : entry.Command;
                if (ProgramPaths.Executable(command) is { } exe
                    && ProgramPaths.SuspicionOf(exe, ProgramPaths.Arguments(command, exe), ProgramPaths.CheckSignature) is { } reason)
                {
                    suspicious.Add((entry.UserSid, Describe(entry.Name, exe, reason)));
                }
            }

            result.Add("securite.demarrage_suspects", suspicious.Count, "");
            findings["DemarrageSuspects"] = suspicious.Where(s => s.Sid is null).Select(s => s.Text).ToList();
            foreach (var (sid, account) in accounts)
            {
                account["DemarrageSuspects"] = suspicious.Where(s => string.Equals(s.Sid, sid, StringComparison.OrdinalIgnoreCase)).Select(s => s.Text).ToList();
            }
        });

        result.Try("taches_suspectes", () =>
        {
            var folder = Path.Combine(Environment.SystemDirectory, "Tasks");
            var suspicious = new List<(string? Sid, string Text)>();
            foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                if (file.Contains(@"\Tasks\Microsoft\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                XDocument xml;
                try
                {
                    xml = XDocument.Load(file);
                }
                catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var exec in xml.Descendants().Where(e => e.Name.LocalName == "Exec"))
                {
                    var command = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value ?? "";
                    var arguments = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value ?? "";
                    if (ScheduledTasks.SuspicionOf(command, arguments) is { } reason)
                    {
                        suspicious.Add((ProcessActivityCollector.OwnerOf(command.Trim('"', ' '), profiles), Describe(Path.GetRelativePath(folder, file), command, reason)));
                    }
                }
            }

            result.Add("securite.taches_suspectes", suspicious.Count, "");

            // Comme dans Windows, un compte standard ne voit que les tâches qui lancent un programme de son dossier.
            restricted["TachesSuspectes"] = suspicious.Select(s => s.Text).Take(20).ToList();
            foreach (var group in suspicious.Where(s => s.Sid is not null).GroupBy(s => s.Sid!, StringComparer.OrdinalIgnoreCase))
            {
                accounts[group.Key]["TachesSuspectes"] = group.Select(s => s.Text).Take(20).ToList();
            }
        });

        result.Try("logiciels_vulnerables", () =>
        {
            var programs = InstalledPrograms.All();
            result.Add("securite.logiciels_vulnerables", VulnerableSoftware.Find(programs).Count, "");
            findings["LogicielsVulnerables"] = VulnerableSoftware.Find(programs.Where(p => p.UserSid is null));
            foreach (var (sid, account) in accounts)
            {
                account["LogicielsVulnerables"] = VulnerableSoftware.Find(programs.Where(p => string.Equals(p.UserSid, sid, StringComparison.OrdinalIgnoreCase)));
            }
        });

        result.Try("navigateurs", () =>
        {
            var allNotifications = new HashSet<string>(StringComparer.Ordinal);
            var allExtensions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var profile in profiles)
            {
                var notifications = new List<string>();
                var extensions = new List<string>();
                foreach (var browser in Browsers.ProfileFolders(profile.LocalAppData))
                {
                    notifications.AddRange(Browsers.NotificationSites(ReadJson(Path.Combine(browser, "Preferences"))));
                    extensions.AddRange(Browsers.SuspiciousExtensions(ReadJson(Path.Combine(browser, "Secure Preferences"))));
                    extensions.AddRange(Browsers.SuspiciousExtensions(ReadJson(Path.Combine(browser, "Preferences"))));
                }

                allNotifications.UnionWith(notifications);
                allExtensions.UnionWith(extensions);
                accounts[profile.Sid]["SitesNotifications"] = notifications.Distinct().Take(30).Select(Short).ToList();
                accounts[profile.Sid]["ExtensionsSuspectes"] = extensions.Distinct().Take(30).Select(Short).ToList();
            }

            result.Add("navigateur.sites_notifications", allNotifications.Count, "");
            result.Add("navigateur.extensions_suspectes", allExtensions.Count, "");
        });

        result.Snapshot("menaces", new PersonalSnapshot
        {
            Machine = findings,
            Administrateurs = restricted,
            Comptes = accounts.ToDictionary(a => a.Key, a => (object)a.Value),
        });
        return Task.FromResult(result.Build());
    }

    /// <summary>
    /// Ce qui est enregistré d'un lancement suspect : son nom, le programme et la raison. Les arguments n'y sont
    /// jamais : ils contiennent parfois un mot de passe ou une clé.
    /// </summary>
    internal static string Describe(string name, string executable, string reason) =>
        $"{Short(name)} : {ProgramPaths.Display(executable)} ({reason})";

    private static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    /// <summary>Un réglage de navigateur, écrit par l'utilisateur : fichier de taille limitée, liens refusés.</summary>
    internal static JsonDocument? ReadJson(string path)
    {
        try
        {
            return SafeFiles.Read(path, MaxPreferences) is { } bytes ? JsonDocument.Parse(bytes) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Exclusions de Defender qui retirent de l'analyse une grande partie du disque ou des types de fichiers dangereux.</summary>
public static class DefenderExclusions
{
    private static readonly string[] DangerousExtensions = ["exe", "dll", "scr", "ps1", "bat", "cmd", "vbs", "vbe", "js", "jse", "wsf", "hta", "msi", "lnk", "com", "pif"];
    private static readonly string[] DangerousProcesses = ["powershell.exe", "pwsh.exe", "cmd.exe", "rundll32.exe", "regsvr32.exe", "wscript.exe", "cscript.exe", "mshta.exe", "explorer.exe", "svchost.exe"];
    private static readonly string[] DangerousFolders = [@"\Windows", @"\Users", @"\AppData", @"\Temp", @"\Downloads", @"\ProgramData", @"\Users\Public", @"\Program Files", @"\Program Files (x86)"];

    public static IReadOnlyList<string> Dangerous(IEnumerable<string> paths, IEnumerable<string> extensions, IEnumerable<string> processes)
    {
        var found = new List<string>();
        foreach (var path in paths)
        {
            var normalized = path.Trim().TrimEnd('\\', '*');
            var isRoot = normalized.Length <= 2 && normalized.EndsWith(':');
            var isBroadFolder = DangerousFolders.Any(f => normalized.EndsWith(f, StringComparison.OrdinalIgnoreCase))
                || normalized.EndsWith(@"\AppData\Local", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(@"\AppData\Roaming", StringComparison.OrdinalIgnoreCase)
                || (normalized.Contains(@"\Users\", StringComparison.OrdinalIgnoreCase) && normalized.Split('\\').Length == 3);
            if (isRoot || isBroadFolder || normalized is "*" or "")
            {
                found.Add($"Dossier : {path}");
            }
        }

        found.AddRange(extensions.Where(e => DangerousExtensions.Contains(e.Trim().TrimStart('*', '.'), StringComparer.OrdinalIgnoreCase)).Select(e => $"Extension : {e}"));
        found.AddRange(processes.Where(p => DangerousProcesses.Contains(Path.GetFileName(p.Trim()), StringComparer.OrdinalIgnoreCase)).Select(p => $"Programme : {p}"));
        return found;
    }
}

/// <summary>
/// Fichier hosts : une entrée qui envoie un site connu vers une autre adresse (faux site), ou qui bloque
/// un éditeur d'antivirus ou Windows Update. Bloquer la publicité ou la télémétrie (adresse 0.0.0.0 ou
/// 127.0.0.1), comme le font les listes de blocage, n'est pas un détournement.
/// </summary>
public static class HostsFile
{
    private static readonly string[] Redirected =
    [
        "google.", "gstatic.", "youtube.", "facebook.", "whatsapp.", "instagram.", "microsoft.", "windowsupdate.", "live.com", "office.com",
        "outlook.", "apple.", "paypal.", "bing.", "yahoo.", "orange.", "mtn.", "gmail.", "twitter.", "tiktok.", "afrilandfirstbank.",
        "ecobank.", "sgcameroun.", "ubagroup.", "bicec.",
    ];

    private static readonly string[] Blocked =
    [
        "kaspersky.", "avast.", "avg.", "eset.", "bitdefender.", "malwarebytes.", "mcafee.", "norton.", "symantec.", "virustotal.",
        "sophos.", "trendmicro.", "drweb.", "f-secure.", "pandasecurity.", "windowsupdate.", "update.microsoft.", "wdcp.microsoft.",
        "definitionupdates.microsoft.", "go.microsoft.com",
    ];

    public static IReadOnlyList<string> Suspicious(IEnumerable<string> lines)
    {
        var found = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Split('#')[0].Trim();
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out var address))
            {
                continue;
            }

            var blocking = IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
            foreach (var host in parts.Skip(1))
            {
                var name = host.ToLowerInvariant();
                var watched = blocking ? Blocked : Redirected;
                if (watched.Any(w => name.Contains(w, StringComparison.Ordinal)))
                {
                    found.Add($"{parts[0]} {host}");
                }
            }
        }

        return found;
    }
}

/// <summary>Serveurs DNS saisis à la main : ceux des grands résolveurs publics et les adresses locales sont connus.</summary>
public static class DnsServers
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "1.1.1.1", "1.0.0.1", "1.1.1.2", "1.0.0.2", "1.1.1.3", "1.0.0.3", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112",
        "9.9.9.10", "149.112.112.10", "9.9.9.11", "149.112.112.11", "208.67.222.222", "208.67.220.220", "208.67.222.123", "208.67.220.123",
        "94.140.14.14", "94.140.15.15", "94.140.14.15", "94.140.15.16", "185.228.168.9", "185.228.169.9", "185.228.168.168", "185.228.169.168",
        "76.76.2.0", "76.76.10.0", "64.6.64.6", "64.6.65.6", "8.26.56.26", "8.20.247.20", "84.200.69.80", "84.200.70.40",
        "2606:4700:4700::1111", "2606:4700:4700::1001", "2001:4860:4860::8888", "2001:4860:4860::8844", "2620:fe::fe", "2620:fe::9",
        "2620:119:35::35", "2620:119:53::53", "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff",
        "45.90.28.0", "45.90.30.0", "194.242.2.2", "194.242.2.3", "194.242.2.4", "194.242.2.9", "77.88.8.8", "77.88.8.1", "77.88.8.88",
        "4.2.2.1", "4.2.2.2", "4.2.2.3", "4.2.2.4", "4.2.2.5", "4.2.2.6", "156.154.70.1", "156.154.71.1", "195.46.39.39", "195.46.39.40",
        "80.80.80.80", "80.80.81.81", "91.239.100.100", "89.233.43.71", "9.9.9.9", "2a07:a8c0::", "2a07:a8c1::",
    };

    public static IReadOnlyList<string> Unknown(IEnumerable<string> servers) => servers
        .Select(s => s.Trim())
        .Where(s => IPAddress.TryParse(s, out var address) && !Known.Contains(s) && !IsLocal(address))
        .Distinct()
        .ToList();

    private static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254) || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127));
    }
}

/// <summary>Profil Wi-Fi enregistré par Windows (fichier XML du service WLAN).</summary>
public static class WifiProfile
{
    /// <summary>
    /// Le nom du réseau s'il est ouvert (ni authentification ni chiffrement) et rejoint automatiquement :
    /// un faux point d'accès portant le même nom serait rejoint sans rien demander.
    /// </summary>
    public static string? OpenNetworkName(XDocument xml)
    {
        string? Value(string name) => xml.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        return string.Equals(Value("authentication"), "open", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Value("encryption"), "none", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Value("connectionMode"), "manual", StringComparison.OrdinalIgnoreCase)
            ? Value("name")
            : null;
    }
}

/// <summary>Tâches planifiées qui lancent un script caché, un téléchargement ou un programme depuis un dossier utilisateur.</summary>
public static class ScheduledTasks
{
    /// <summary>
    /// Un interpréteur avec un script encodé ou téléchargé, ou qui lance un fichier caché dans Temp,
    /// Téléchargements ou à la racine d'AppData ; ou un programme non signé rangé dans une telle
    /// cachette. Une tâche de maintenance qui lance PowerShell en fenêtre cachée sur un script de
    /// Program Files n'est pas suspecte.
    /// </summary>
    public static bool IsSuspicious(string command, string arguments) => SuspicionOf(command, arguments) is not null;

    /// <summary>La raison, sans les arguments ; <c>null</c> si la tâche n'est pas suspecte.</summary>
    public static string? SuspicionOf(string command, string arguments) =>
        ProgramPaths.SuspicionOf(command, arguments, ProgramPaths.CheckSignature);
}

/// <summary>
/// Logiciels courants dont des versions anciennes ont des failles exploitées. Liste courte, à tenir à
/// jour : WinRAR (CVE-2025-8088, corrigée en 7.13), 7-Zip (CVE-2025-11001, corrigée en 25.00),
/// VLC (CVE-2024-46461, corrigée en 3.0.21).
/// </summary>
public static class VulnerableSoftware
{
    /// <summary>La liste en service (intégrée, ou téléchargée et signée : voir <see cref="ThreatLists"/>).</summary>
    private static IEnumerable<(string Name, Version Fixed, string Flaw)> Rules =>
        ThreatLists.Current.Software.Select(s => (s.Name, Version.Parse(s.FixedVersion), s.Flaw));

    public static IReadOnlyList<string> Find(IEnumerable<InstalledPrograms.Program> programs)
    {
        var found = new List<string>();
        foreach (var program in programs)
        {
            foreach (var (name, fixedVersion, flaw) in Rules)
            {
                if (program.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) && Parse(program.Version) is { } version && version < fixedVersion)
                {
                    found.Add($"{program.Name} {program.Version} : {flaw}. Installez la version {fixedVersion} ou plus récente.");
                }
            }
        }

        return found.Distinct().ToList();
    }

    internal static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Trim().Split('.', ' ', '-').TakeWhile(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).Take(4).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList();
        return parts.Count switch
        {
            0 => null,
            1 => new Version(parts[0], 0),
            2 => new Version(parts[0], parts[1]),
            3 => new Version(parts[0], parts[1], parts[2]),
            _ => new Version(parts[0], parts[1], parts[2], parts[3]),
        };
    }
}

/// <summary>Navigateurs basés sur Chromium (Chrome, Edge, Brave) : sites autorisés à notifier, extensions installées hors boutique.</summary>
public static class Browsers
{
    private const int MaxProfiles = 200;

    private static readonly string[] UserDataFolders =
    [
        Path.Combine("Google", "Chrome", "User Data"),
        Path.Combine("Microsoft", "Edge", "User Data"),
        Path.Combine("BraveSoftware", "Brave-Browser", "User Data"),
    ];

    public static IEnumerable<string> ProfileFolders(string localAppData)
    {
        foreach (var folder in UserDataFolders.Select(f => Path.Combine(localAppData, f)))
        {
            foreach (var profile in LocalPaths.List(folder, "*", MaxProfiles, directories: true))
            {
                var name = Path.GetFileName(profile);
                if (name == "Default" || name.StartsWith("Profile ", StringComparison.Ordinal))
                {
                    yield return profile;
                }
            }
        }
    }

    /// <summary>« profile.content_settings.exceptions.notifications » : un réglage à 1 autorise le site.</summary>
    public static IEnumerable<string> NotificationSites(JsonDocument? preferences)
    {
        using (preferences)
        {
            if (preferences is null || !TryGet(preferences.RootElement, out var sites, "profile", "content_settings", "exceptions", "notifications") || sites.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return sites.EnumerateObject()
                .Where(s => TryGet(s.Value, out var setting, "setting") && Number(setting) == 1)
                .Select(s => Text(() => s.Name))
                .OfType<string>()
                .Select(name => name.Split(',')[0])
                .ToList();
        }
    }

    /// <summary>
    /// Extensions imposées hors de la boutique : passées en ligne de commande (8), la méthode des
    /// logiciels publicitaires, ou installées par un programme sans venir de la boutique (2, 3, 6). Les
    /// extensions décompressées (4) sont celles d'un développeur qui les charge lui-même : ignorées,
    /// comme celles de l'entreprise (stratégie) et du navigateur.
    /// </summary>
    public static IEnumerable<string> SuspiciousExtensions(JsonDocument? preferences)
    {
        using (preferences)
        {
            if (preferences is null || !TryGet(preferences.RootElement, out var settings, "extensions", "settings") || settings.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var found = new List<string>();
            foreach (var extension in settings.EnumerateObject())
            {
                var value = extension.Value;
                var location = TryGet(value, out var l, "location") ? Number(l) : 0;
                var fromStore = TryGet(value, out var w, "from_webstore") && w.ValueKind == JsonValueKind.True;
                var name = TryGet(value, out var n, "manifest", "name") && n.ValueKind == JsonValueKind.String ? Text(() => n.GetString()) : null;
                if (location == 8 || (location is 2 or 3 or 6 && !fromStore))
                {
                    found.Add(name ?? Text(() => extension.Name) ?? "?");
                }
            }

            return found;
        }
    }

    private static int Number(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) ? value : 0;

    /// <summary>Un texte mal codé dans un fichier modifié à la main est ignoré, sans perdre les autres.</summary>
    private static string? Text(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool TryGet(JsonElement element, out JsonElement value, params string[] path)
    {
        value = element;
        foreach (var segment in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
            {
                return false;
            }
        }

        return true;
    }
}
