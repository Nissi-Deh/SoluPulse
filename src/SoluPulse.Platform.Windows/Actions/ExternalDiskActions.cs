using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Actions;

/// <summary>
/// Choix communs aux réparations d'un disque branché. Le volume est désigné par sa lettre, vérifiée
/// contre la liste des disques branchés : le disque du Windows qui tourne n'y figure jamais.
/// </summary>
internal static partial class ExternalTargets
{
    public const string Family = "Disques branchés";
    public const string VolumeParameter = "volume";
    public const string WindowsParameter = "windows";
    public const string DriverParameter = "pilote";

    private static readonly string[] RepairableFileSystems = ["NTFS", "FAT32", "FAT", "exFAT"];

    public static string ScratchDirectory
    {
        get
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoluPulse", "dism-travail");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    public static IReadOnlyList<ParameterChoice> RepairableVolumes() =>
        ExternalDisks.List()
            .SelectMany(d => d.Volumes.Where(v => v.Letter.Length > 0 && !v.Locked && RepairableFileSystems.Contains(v.FileSystem, StringComparer.OrdinalIgnoreCase))
                .Select(v => new ParameterChoice(v.Letter, $"{v.Letter} {(v.Label.Length > 0 ? v.Label : v.Kind)} ({v.FileSystem})",
                    $"{d.Model} · {v.Size / 1e9:0.#} Go" + (v.Dirty == true ? " · à réparer" : ""))))
            .ToList();

    public static IReadOnlyList<ParameterChoice> WindowsInstalls(Func<DiskVolume, bool>? filter = null) =>
        ExternalDisks.OfflineWindows()
            .Where(x => filter?.Invoke(x.Volume) ?? true)
            .Select(x => new ParameterChoice(x.Volume.Letter, $"{ExternalDisks.WindowsName(x.Volume.WindowsVersion!)} sur {x.Volume.Letter}", x.Disk.Model))
            .ToList();

    /// <summary>Le Windows désigné, sur un disque branché ; sinon une erreur de paramètre.</summary>
    public static (ExternalDisk Disk, DiskVolume Volume) RequireWindows(string letter)
    {
        if (!ExternalDisks.IsDriveLetter(letter) || string.Equals(letter, ExternalDisks.SystemRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ActionParameterException("Choisissez un Windows installé sur un disque branché.");
        }

        return ExternalDisks.OfflineWindows().FirstOrDefault(x => string.Equals(x.Volume.Letter, letter, StringComparison.OrdinalIgnoreCase)) is { Disk: not null } found
            ? found
            : throw new ActionParameterException($"Aucun Windows trouvé sur {letter} : le disque a peut-être été débranché.");
    }

    /// <summary>Ce qui désigne ce Windows sans ambiguïté, à garder dans une sauvegarde : la lettre peut passer à un autre disque.</summary>
    public static DiskIdentity Identify(ExternalDisk disk, DiskVolume volume, DiskVolume? boot = null) =>
        volume.VolumePath is { Length: > 0 } path
            ? new DiskIdentity(path, disk.Serial, boot?.VolumePath)
            : throw new ActionParameterException($"Le disque {volume.Letter} n'a pas pu être identifié : rien n'a été modifié.");

    /// <summary>Arrête l'opération si le disque branché n'est pas celui de la sauvegarde.</summary>
    public static void RequireSame(DiskIdentity? saved, DiskIdentity current)
    {
        if (saved is null)
        {
            throw new ActionParameterException("Cette sauvegarde date d'une version précédente, qui ne notait pas de quel disque il s'agissait : par sécurité, elle ne peut pas être remise en place. Rien n'a été modifié.");
        }

        if (!string.Equals(saved.Volume, current.Volume, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(saved.Boot, current.Boot, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(saved.Serial, current.Serial, StringComparison.Ordinal))
        {
            throw new ActionParameterException("Le disque branché n'est pas celui de la sauvegarde : rien n'a été modifié. Branchez le bon disque, puis réessayez.");
        }
    }

    public static bool SameBuildAsThisPc(string version) =>
        version.Split('.') is { Length: >= 3 } parts
        && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var build)
        && build == Environment.OSVersion.Version.Build;

    [GeneratedRegex(@"^[A-Z]:oem\d{1,4}\.inf$", RegexOptions.CultureInvariant)]
    public static partial Regex DriverValue();
}

/// <param name="Volume">Identifiant du volume de Windows (\\?\Volume{…}\).</param>
/// <param name="Serial">Numéro de série du disque ; vide si son boîtier ne le donne pas.</param>
/// <param name="Boot">Identifiant du volume de démarrage, pour une réparation du démarrage.</param>
internal sealed record DiskIdentity(string Volume, string Serial, string? Boot = null);

/// <summary>Répare le système de fichiers d'un disque branché (chkdsk /f) : clé, disque externe ou disque d'un autre PC.</summary>
public sealed class RepairExternalFileSystemAction : SystemActionBase, IActionParameterChoices
{
    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RepairExternalFileSystem, ExternalTargets.Family,
        "Réparer le système de fichiers d'un disque branché",
        "Vérifie et répare la structure du disque (dossiers et fichiers illisibles, disque « à analyser et réparer »). Le disque est déconnecté pendant la réparation : fermez les fichiers ouverts dessus. Sur un disque qui se dégrade, copiez d'abord les fichiers importants.",
        ["Déconnecter le volume choisi", "Lancer « chkdsk /f » : vérifier et réparer le système de fichiers", "Remettre le volume en service"],
        RiskLevel.Moyen, Reversible: false, RequiresReboot: false, TimeSpan.FromMinutes(30),
        ParameterNames: [ExternalTargets.VolumeParameter],
        TouchesSystem: false);

    public Task<IReadOnlyList<ParameterChoice>> GetChoicesAsync(string parameter, CallerIdentity caller, CancellationToken cancellationToken) =>
        Task.Run(ExternalTargets.RepairableVolumes, cancellationToken);

    public override async Task ValidateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        await base.ValidateAsync(context, cancellationToken).ConfigureAwait(false);
        var letter = context.Get(ExternalTargets.VolumeParameter);
        if (!ExternalDisks.IsDriveLetter(letter) || ExternalTargets.RepairableVolumes().All(c => c.Value != letter))
        {
            throw new ActionParameterException("Choisissez un volume d'un disque branché.");
        }
    }

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var letter = context.Get(ExternalTargets.VolumeParameter);
        var result = await SystemTools.RunAsync("chkdsk.exe", [letter, "/f", "/x"], TimeSpan.FromHours(12), context.Progress, cancellationToken).ConfigureAwait(false);
        return result.ExitCode switch
        {
            0 when !result.TimedOut => ActionOutcome.Ok($"{letter} vérifié : aucune erreur trouvée."),
            1 or 2 when !result.TimedOut => ActionOutcome.Ok($"{letter} réparé : les erreurs du système de fichiers ont été corrigées. Vérifiez vos fichiers ; ceux qui étaient abîmés peuvent se retrouver dans un dossier « found.000 »."),
            _ when result.TimedOut => ActionOutcome.Failed("La réparation a pris plus de 12 heures et a été arrêtée : le disque est probablement en fin de vie."),
            _ => ActionOutcome.Failed($"La réparation n'a pas pu aller au bout (code {result.ExitCode}). Si le disque fait du bruit ou est très lent, copiez ce qui peut l'être et remplacez-le."),
        };
    }
}

/// <summary>Base des réparations d'un Windows installé sur un disque branché.</summary>
public abstract class OfflineWindowsAction : SystemActionBase, IActionParameterChoices
{
    protected virtual Func<DiskVolume, bool>? Filter => null;

    public virtual Task<IReadOnlyList<ParameterChoice>> GetChoicesAsync(string parameter, CallerIdentity caller, CancellationToken cancellationToken) =>
        Task.Run(() => ExternalTargets.WindowsInstalls(Filter), cancellationToken);

    public override async Task ValidateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        await base.ValidateAsync(context, cancellationToken).ConfigureAwait(false);
        var (_, volume) = ExternalTargets.RequireWindows(context.Get(ExternalTargets.WindowsParameter));
        if (Filter is { } filter && !filter(volume))
        {
            throw new ActionParameterException("Cette réparation ne concerne pas ce Windows.");
        }
    }

    protected static string Letter(ActionContext context) => context.Get(ExternalTargets.WindowsParameter);
}

/// <summary>SFC hors ligne : compare les fichiers du Windows branché à sa propre copie de référence.</summary>
public sealed class RepairOfflineFilesAction : OfflineWindowsAction
{
    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RepairOfflineFiles, ExternalTargets.Family,
        "Réparer les fichiers d'un Windows qui ne démarre plus (SFC)",
        "Vérifie les fichiers système du Windows installé sur le disque branché et remplace ceux qui sont abîmés, à partir de sa propre copie de référence. Vos documents ne sont pas touchés.",
        ["Lancer « sfc /scannow » sur le Windows du disque branché", "Remplacer les fichiers système abîmés"],
        RiskLevel.Moyen, Reversible: false, RequiresReboot: false, TimeSpan.FromMinutes(40),
        ParameterNames: [ExternalTargets.WindowsParameter],
        TouchesSystem: false);

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var letter = Letter(context);
        var result = await SystemTools.RunAsync("sfc.exe", ["/scannow", $"/offbootdir={letter}\\", $"/offwindir={letter}\\Windows"], TimeSpan.FromHours(3), context.Progress, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? ActionOutcome.Ok($"Fichiers de Windows sur {letter} vérifiés : intacts ou réparés. Remettez le disque dans son PC et essayez de démarrer.")
            : ActionOutcome.Failed($"Des fichiers n'ont pas pu être réparés (code {result.ExitCode}). Lancez la réparation de l'image (DISM), puis relancez celle-ci.");
    }
}

/// <summary>DISM hors ligne : répare la copie de référence du Windows branché, avec ce PC comme source si la version est la même.</summary>
public sealed class RepairOfflineImageAction : OfflineWindowsAction
{
    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RepairOfflineImage, ExternalTargets.Family,
        "Réparer l'image d'un Windows qui ne démarre plus (DISM)",
        "Répare la copie de référence du Windows branché, celle que SFC utilise. Si ce PC a la même version de Windows, ses fichiers servent de source ; sinon DISM ne peut réparer qu'avec ce qui est déjà sur le disque.",
        ["Lancer « DISM /Image /Cleanup-Image /RestoreHealth » sur le Windows du disque branché", "Puis relancer la réparation des fichiers (SFC)"],
        RiskLevel.Moyen, Reversible: false, RequiresReboot: false, TimeSpan.FromMinutes(40),
        ParameterNames: [ExternalTargets.WindowsParameter],
        TouchesSystem: false);

    public override Task<ActionEstimate> EstimateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var (_, volume) = ExternalTargets.RequireWindows(Letter(context));
        return Task.FromResult(new ActionEstimate(ExternalTargets.SameBuildAsThisPc(volume.WindowsVersion!)
            ? "Source : les fichiers de Windows de ce PC (même version)."
            : "Pas de source : ce PC n'a pas la même version de Windows. La réparation peut échouer ; un média d'installation de la même version serait alors nécessaire."));
    }

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var letter = Letter(context);
        var (_, volume) = ExternalTargets.RequireWindows(letter);
        var arguments = new List<string> { $"/Image:{letter}\\", "/Cleanup-Image", "/RestoreHealth", $"/ScratchDir:{ExternalTargets.ScratchDirectory}" };
        if (ExternalTargets.SameBuildAsThisPc(volume.WindowsVersion!))
        {
            arguments.AddRange([$"/Source:{Environment.GetFolderPath(Environment.SpecialFolder.Windows)}", "/LimitAccess"]);
        }

        var result = await SystemTools.RunAsync("dism.exe", arguments, TimeSpan.FromHours(3), context.Progress, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? ActionOutcome.Ok($"Image de Windows sur {letter} réparée. Lancez maintenant la réparation des fichiers (SFC).")
            : ActionOutcome.Failed($"La réparation de l'image a échoué (code {result.ExitCode}). Il faut une source de la même version de Windows (clé d'installation).");
    }
}

/// <summary>Annule une mise à jour restée à moitié installée : cause fréquente de redémarrages en boucle.</summary>
public sealed class RevertOfflinePendingAction : OfflineWindowsAction
{
    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RevertOfflinePending, ExternalTargets.Family,
        "Annuler une mise à jour bloquée sur un Windows qui ne démarre plus",
        "Une mise à jour interrompue (coupure de courant, PC éteint pendant « Ne pas éteindre ») bloque souvent le démarrage. DISM annule les opérations en attente ; la mise à jour sera retentée plus tard par Windows.",
        ["Lancer « DISM /Image /Cleanup-Image /RevertPendingActions »", "Au prochain démarrage du PC, Windows annule la mise à jour"],
        RiskLevel.Moyen, Reversible: false, RequiresReboot: false, TimeSpan.FromMinutes(10),
        ParameterNames: [ExternalTargets.WindowsParameter],
        TouchesSystem: false);

    protected override Func<DiskVolume, bool> Filter =>
        v => LocalPaths.IsFile(Path.Combine(v.Letter + @"\", "Windows", "WinSxS", "pending.xml"));

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var letter = Letter(context);
        var result = await SystemTools.RunAsync("dism.exe", [$"/Image:{letter}\\", "/Cleanup-Image", "/RevertPendingActions", $"/ScratchDir:{ExternalTargets.ScratchDirectory}"], TimeSpan.FromHours(1), context.Progress, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? ActionOutcome.Ok($"Opérations en attente annulées sur {letter}. Remettez le disque dans son PC : le premier démarrage peut être long.")
            : ActionOutcome.Failed($"L'annulation a échoué (code {result.ExitCode}).");
    }
}

/// <summary>
/// Recrée les fichiers de démarrage (bcdboot) sur la partition de démarrage du disque branché. La
/// configuration précédente est sauvegardée : « Annuler » la remet en place.
/// </summary>
public sealed class RepairOfflineBootAction : OfflineWindowsAction
{
    /// <summary>Une configuration de démarrage pèse moins de 1 Mo ; elle est gardée dans la base de SoluPulse.</summary>
    internal const int MaxBcdSize = 16 << 20;

    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RepairOfflineBoot, ExternalTargets.Family,
        "Réparer le démarrage d'un Windows qui ne démarre plus",
        "Recrée les fichiers de démarrage de Windows sur la partition de démarrage du disque branché, quand le PC affiche « aucun système d'exploitation », « BOOTMGR is missing » ou démarre directement sur le BIOS.",
        ["Sauvegarder la configuration de démarrage actuelle", "Donner une lettre provisoire à la partition de démarrage", "Lancer « bcdboot » pour recréer les fichiers de démarrage", "Retirer la lettre provisoire"],
        RiskLevel.Moyen, Reversible: true, RequiresReboot: false, TimeSpan.FromMinutes(2),
        ParameterNames: [ExternalTargets.WindowsParameter],
        TouchesSystem: false);

    public override Task<ActionEstimate> EstimateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var (disk, volume) = ExternalTargets.RequireWindows(Letter(context));
        var target = BootTarget(disk, volume);
        return Task.FromResult(new ActionEstimate(target.Firmware == "UEFI"
            ? "Démarrage UEFI : fichiers recréés sur la partition EFI du disque."
            : "Démarrage BIOS (MBR) : fichiers recréés sur " + (target.Volume.Letter.Length > 0 ? target.Volume.Letter : "la partition réservée au système") + "."));
    }

    public override Task<string?> BackupAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var (disk, volume) = ExternalTargets.RequireWindows(Letter(context));
        var target = BootTarget(disk, volume);
        var identity = ExternalTargets.Identify(disk, volume, target.Volume);
        return Task.FromResult<string?>(JsonSerializer.Serialize(Save(target.Volume.VolumePath!, target.Firmware, identity)));
    }

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var letter = Letter(context);
        var (disk, volume) = ExternalTargets.RequireWindows(letter);
        var target = BootTarget(disk, volume);

        // Entre la sauvegarde et la réparation, un autre disque a pu prendre cette lettre.
        ExternalTargets.RequireSame(Read(context.Backup ?? "null")?.Identity, ExternalTargets.Identify(disk, volume, target.Volume));
        var temporary = target.Volume.Letter.Length == 0 ? FreeLetter() : null;
        try
        {
            if (temporary is not null)
            {
                var mount = await SystemTools.RunAsync("mountvol.exe", [temporary, target.Volume.VolumePath!], TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                if (!mount.Succeeded)
                {
                    return ActionOutcome.Failed($"Impossible d'accéder à la partition de démarrage (code {mount.ExitCode}).");
                }
            }

            var system = temporary ?? target.Volume.Letter;
            var result = await SystemTools.RunAsync("bcdboot.exe", [$"{letter}\\Windows", "/s", system, "/f", target.Firmware], TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            return result.Succeeded
                ? ActionOutcome.Ok($"Fichiers de démarrage recréés ({target.Firmware}). Remettez le disque dans son PC et démarrez-le.")
                : ActionOutcome.Failed($"bcdboot a échoué (code {result.ExitCode}) : la partition de démarrage est peut-être abîmée.");
        }
        finally
        {
            if (temporary is not null)
            {
                await SystemTools.RunAsync("mountvol.exe", [temporary, "/D"], TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public override Task<ActionOutcome> UndoAsync(ActionContext context, string backup, CancellationToken cancellationToken)
    {
        var saved = Read(backup) ?? throw new InvalidDataException("Sauvegarde illisible.");
        var (disk, volume) = ExternalTargets.RequireWindows(Letter(context));
        var target = BootTarget(disk, volume);
        return Task.FromResult(Restore(saved, target.Volume.VolumePath!, target.Firmware, ExternalTargets.Identify(disk, volume, target.Volume)));
    }

    /// <summary>
    /// Lit la configuration de démarrage actuelle. Si elle existe sans être lisible, la réparation s'arrête :
    /// elle ne pourrait pas être annulée.
    /// </summary>
    /// <param name="root">Racine de la partition de démarrage, par son identifiant et non par sa lettre.</param>
    internal static Backup Save(string root, string firmware, DiskIdentity identity)
    {
        var bcd = BcdPath(root, firmware);
        var bytes = SafeFiles.Read(bcd, MaxBcdSize);
        return bytes is not null || !File.Exists(bcd)
            ? new Backup(bytes is null ? null : Convert.ToBase64String(bytes), identity)
            : throw new IOException("La configuration de démarrage actuelle n'a pas pu être sauvegardée (illisible, trop grosse ou remplacée par un lien) : rien n'a été modifié.");
    }

    /// <summary>
    /// Remet la configuration sur le disque d'où elle vient. L'emplacement est recalculé à partir du disque
    /// branché, jamais repris de la sauvegarde.
    /// </summary>
    internal static ActionOutcome Restore(Backup saved, string root, string firmware, DiskIdentity current)
    {
        ExternalTargets.RequireSame(saved.Identity, current);
        if (saved.Content is null)
        {
            return ActionOutcome.Failed("Il n'y avait pas de configuration de démarrage avant la réparation : rien à remettre.");
        }

        var content = Convert.FromBase64String(saved.Content);
        if (content.Length is 0 or > MaxBcdSize)
        {
            throw new InvalidDataException("Sauvegarde illisible.");
        }

        SafeFiles.Write(BcdPath(root, firmware), content);
        return ActionOutcome.Ok("Configuration de démarrage précédente remise en place.");
    }

    private static Backup? Read(string backup) => JsonSerializer.Deserialize<Backup>(backup);

    private static (DiskVolume Volume, string Firmware) BootTarget(ExternalDisk disk, DiskVolume windows)
    {
        if (disk.Gpt)
        {
            var efi = disk.Volumes.FirstOrDefault(v => v.Kind == "Démarrage (EFI)" && v.VolumePath is not null)
                ?? throw new ActionParameterException("Ce disque n'a pas de partition de démarrage EFI : la réparation du démarrage n'est pas possible ici.");
            return (efi, "UEFI");
        }

        var reserved = disk.Volumes.FirstOrDefault(v => v.VolumePath is not null && v.Letter.Length == 0 && v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && v.Size < 2_000_000_000);
        return (reserved ?? windows, "BIOS");
    }

    internal static string BcdPath(string root, string firmware) => firmware == "UEFI"
        ? Path.Combine(root, "EFI", "Microsoft", "Boot", "BCD")
        : Path.Combine(root, "Boot", "BCD");

    private static string FreeLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (var c = 'S'; c <= 'Z'; c++)
        {
            if (!used.Contains(c))
            {
                return $"{c}:";
            }
        }

        throw new InvalidOperationException("Aucune lettre de lecteur libre.");
    }

    internal sealed record Backup(string? Content, DiskIdentity? Identity = null);
}

/// <summary>
/// Retire un pilote ajouté au Windows du disque branché (cause fréquente d'écran bleu au démarrage).
/// Le pilote est copié avant : « Annuler » le réinstalle.
/// </summary>
public sealed class RemoveOfflineDriverAction : SystemActionBase, IActionParameterChoices
{
    public override ActionDescriptor Descriptor { get; } = new(
        ActionIds.RemoveOfflineDriver, ExternalTargets.Family,
        "Retirer un pilote d'un Windows qui ne démarre plus",
        "Retire du Windows branché un pilote installé récemment, quand l'écran bleu est apparu juste après. Windows réinstallera un pilote standard au démarrage ; vous pourrez remettre celui du fabricant plus tard.",
        ["Copier le pilote sur ce PC (pour pouvoir annuler)", "Lancer « DISM /Image /Remove-Driver »"],
        RiskLevel.Moyen, Reversible: true, RequiresReboot: false, TimeSpan.FromMinutes(5),
        ParameterNames: [ExternalTargets.DriverParameter],
        TouchesSystem: false);

    private static string BackupRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoluPulse", "Sauvegardes", "pilotes");

    public Task<IReadOnlyList<ParameterChoice>> GetChoicesAsync(string parameter, CallerIdentity caller, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<ParameterChoice>>(() => ExternalDisks.OfflineWindows()
            .SelectMany(x => OfflineWindows.Drivers(x.Volume.Letter).Take(40).Select(d => new ParameterChoice(
                $"{x.Volume.Letter}{d.PublishedName}",
                $"{d.Provider} · {d.Class} ({d.OriginalName})",
                $"installé le {d.Installed.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.CurrentCulture)} · Windows sur {x.Volume.Letter}")))
            .ToList(), cancellationToken);

    public override async Task ValidateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        await base.ValidateAsync(context, cancellationToken).ConfigureAwait(false);
        Find(context);
    }

    public override Task<string?> BackupAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var (letter, driver, identity) = Find(context);
        if (OfflineWindows.DriverStoreFolder(letter, driver) is not { } source)
        {
            return Task.FromResult<string?>(null);
        }

        var destination = Path.Combine(BackupRoot, Guid.NewGuid().ToString("N"));
        OfflineWindows.CopyDriver(source, destination, new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace);
        return Task.FromResult<string?>(JsonSerializer.Serialize(new Backup(letter, Path.Combine(destination, driver.OriginalName), identity)));
    }

    public override async Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var (letter, driver, identity) = Find(context);

        // Sans sauvegarde (pilote absent du magasin), il n'y a rien à comparer : le pilote vient d'être retrouvé.
        if (context.Backup is { } backup)
        {
            ExternalTargets.RequireSame(JsonSerializer.Deserialize<Backup>(backup)?.Identity, identity);
        }

        var result = await SystemTools.RunAsync("dism.exe", [$"/Image:{letter}\\", "/Remove-Driver", $"/Driver:{driver.PublishedName}", $"/ScratchDir:{ExternalTargets.ScratchDirectory}"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? ActionOutcome.Ok($"Pilote {driver.Provider} ({driver.OriginalName}) retiré du Windows sur {letter}. Remettez le disque dans son PC et démarrez-le.")
            : ActionOutcome.Failed($"Le pilote n'a pas pu être retiré (code {result.ExitCode}).");
    }

    public override async Task<ActionOutcome> UndoAsync(ActionContext context, string backup, CancellationToken cancellationToken)
    {
        var saved = JsonSerializer.Deserialize<Backup>(backup) ?? throw new InvalidDataException("Sauvegarde illisible.");
        var (disk, volume) = ExternalTargets.RequireWindows(saved.Letter);
        ExternalTargets.RequireSame(saved.Identity, ExternalTargets.Identify(disk, volume));
        if (!MoveUserFolderAction.IsInside(saved.Inf, BackupRoot) || !LocalPaths.IsFile(saved.Inf))
        {
            return ActionOutcome.Failed("La copie du pilote n'est plus sur ce PC : réinstallez-le depuis le site du fabricant.");
        }

        var result = await SystemTools.RunAsync("dism.exe", [$"/Image:{saved.Letter}\\", "/Add-Driver", $"/Driver:{saved.Inf}", $"/ScratchDir:{ExternalTargets.ScratchDirectory}"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? ActionOutcome.Ok($"Pilote remis sur le Windows de {saved.Letter}.")
            : ActionOutcome.Failed($"Le pilote n'a pas pu être remis (code {result.ExitCode}).");
    }

    private static (string Letter, OfflineDriver Driver, DiskIdentity Identity) Find(ActionContext context)
    {
        var value = context.Get(ExternalTargets.DriverParameter);
        if (!ExternalTargets.DriverValue().IsMatch(value))
        {
            throw new ActionParameterException("Pilote invalide.");
        }

        var letter = value[..2];
        var (disk, volume) = ExternalTargets.RequireWindows(letter);
        var driver = OfflineWindows.Drivers(letter).FirstOrDefault(d => string.Equals(d.PublishedName, value[2..], StringComparison.OrdinalIgnoreCase))
            ?? throw new ActionParameterException("Ce pilote n'est plus sur ce Windows.");
        return (letter, driver, ExternalTargets.Identify(disk, volume));
    }

    private sealed record Backup(string Letter, string Inf, DiskIdentity? Identity = null);
}

/// <summary>Recommandations pour un disque branché : récupérer les fichiers, déverrouiller BitLocker.</summary>
public static class ExternalDiskGuides
{
    public static IReadOnlyList<GuidanceAction> All { get; } =
    [
        new(new ActionDescriptor(
            ActionIds.GuideExternalRescue, ExternalTargets.Family,
            "Récupérer les fichiers avant de réparer",
            "Un disque qui se dégrade peut cesser de répondre à tout moment, et une réparation peut déplacer des fichiers abîmés. Copiez d'abord ce qui compte.",
            [
                "Ouvrez le disque branché dans l'Explorateur, puis le dossier Utilisateurs et le dossier au nom de la personne.",
                "Copiez sur ce PC les dossiers Bureau, Documents, Images, Vidéos, Musique et Téléchargements. Si Windows demande l'autorisation d'accéder au dossier, acceptez.",
                "Pensez aussi aux dossiers hors du profil : comptabilité, logiciels de caisse, sauvegardes de téléphone.",
                "Vérifiez que les copies s'ouvrent, puis seulement lancez les réparations.",
                "Si le disque fait du bruit (clics), chauffe ou se déconnecte : arrêtez tout et confiez-le à un service de récupération de données.",
            ],
            RiskLevel.Faible, false, false, TimeSpan.FromMinutes(30), TouchesSystem: false)),
        new(new ActionDescriptor(
            ActionIds.GuideExternalBitLocker, ExternalTargets.Family,
            "Déverrouiller un disque chiffré par BitLocker",
            "Le Windows de ce disque est chiffré : rien n'est lisible ni réparable sans sa clé de récupération (48 chiffres).",
            [
                "Retrouvez la clé : sur le compte Microsoft du propriétaire (aka.ms/myrecoverykey), imprimée, sur une clé USB, ou auprès de l'administrateur de l'entreprise.",
                "Ouvrez l'Explorateur et double-cliquez sur le disque verrouillé (icône de cadenas).",
                "Cliquez sur « Plus d'options », puis « Entrer la clé de récupération », et tapez les 48 chiffres.",
                "Une fois le disque ouvert, cliquez sur « Actualiser » dans SoluPulse pour l'analyser.",
            ],
            RiskLevel.Faible, false, false, TimeSpan.FromMinutes(5), TouchesSystem: false)),
    ];
}
