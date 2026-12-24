using System.Globalization;
using System.Runtime.ExceptionServices;
using System.ServiceProcess;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Actions;

internal static class Services
{
    /// <summary>Arrête un service et indique s'il tournait, pour le relancer ensuite.</summary>
    public static async Task<bool> StopAsync(string name, CancellationToken cancellationToken)
    {
        using var service = new ServiceController(name);
        if (service.Status == ServiceControllerStatus.Stopped)
        {
            return false;
        }

        if (service.Status == ServiceControllerStatus.StopPending)
        {
            await WaitAsync(service, ServiceControllerStatus.Stopped, cancellationToken).ConfigureAwait(false);
            return false;
        }

        service.Stop();
        await WaitAsync(service, ServiceControllerStatus.Stopped, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static async Task StartAsync(string name, CancellationToken cancellationToken)
    {
        using var service = new ServiceController(name);
        if (service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
        {
            return;
        }

        // Un arrêt trop lent peut encore être en cours : Windows refuserait le démarrage.
        if (service.Status == ServiceControllerStatus.StopPending)
        {
            await WaitAsync(service, ServiceControllerStatus.Stopped, cancellationToken).ConfigureAwait(false);
        }

        service.Start();
        await WaitAsync(service, ServiceControllerStatus.Running, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Arrête les services, fait le travail, puis relance un par un ceux qui tournaient, même si un arrêt ou
    /// le travail a échoué. Un service qui ne repart pas n'empêche pas de relancer les suivants.
    /// </summary>
    /// <returns>Vide, ou la phrase à ajouter au message quand des services n'ont pas pu être relancés.</returns>
    public static async Task<string> WhileStoppedAsync(
        IReadOnlyList<string> names, Action work, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<bool>>? stop = null, Func<string, CancellationToken, Task>? start = null)
    {
        var toRestart = new Stack<string>();
        ExceptionDispatchInfo? failure = null;
        try
        {
            foreach (var name in names)
            {
                // Noté avant l'arrêt : un arrêt qui échoue en route laisse aussi le service à relancer.
                toRestart.Push(name);
                if (!await (stop ?? StopAsync)(name, cancellationToken).ConfigureAwait(false))
                {
                    toRestart.Pop();
                }
            }

            await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        var errors = new List<string>();
        while (toRestart.TryPop(out var name))
        {
            try
            {
                await (start ?? StartAsync)(name, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"{name} ({ex.Message.TrimEnd('.', ' ')})");
            }
        }

        var warning = errors.Count == 0 ? "" : $" Services non relancés : {string.Join(", ", errors)}. Redémarrez le PC pour les relancer.";
        if (failure is not null)
        {
            if (warning.Length > 0 && failure.SourceException is not OperationCanceledException)
            {
                throw new InvalidOperationException(failure.SourceException.Message + warning, failure.SourceException);
            }

            failure.Throw();
        }

        return warning;
    }

    private static Task WaitAsync(ServiceController service, ServiceControllerStatus status, CancellationToken cancellationToken) =>
        Task.Run(() => service.WaitForStatus(status, TimeSpan.FromSeconds(60)), cancellationToken);
}

internal static class Files
{
    public static (int Count, long Bytes) Measure(IEnumerable<string> folders, TimeSpan? olderThan = null)
    {
        var limit = olderThan is { } age ? DateTime.UtcNow - age : DateTime.MaxValue;
        var count = 0;
        long bytes = 0;
        foreach (var file in Enumerate(folders))
        {
            if (file.LastWriteTimeUtc <= limit)
            {
                count++;
                bytes += file.Length;
            }
        }

        return (count, bytes);
    }

    /// <summary>
    /// Supprime les fichiers ; ceux qui sont en cours d'utilisation sont ignorés, comme ceux dont le dossier
    /// a été remplacé par un lien depuis le parcours (<see cref="SafeFiles"/>).
    /// </summary>
    public static (int Count, long Bytes, int Skipped) Delete(IEnumerable<string> folders, TimeSpan? olderThan = null)
    {
        var limit = olderThan is { } age ? DateTime.UtcNow - age : DateTime.MaxValue;
        int count = 0, skipped = 0;
        long bytes = 0;
        foreach (var file in Enumerate(folders).Where(f => f.LastWriteTimeUtc <= limit).ToList())
        {
            // La taille vient du parcours : la relire suivrait de nouveau le chemin.
            var length = file.Length;
            if (SafeFiles.Delete(file.FullName))
            {
                count++;
                bytes += length;
            }
            else
            {
                skipped++;
            }
        }

        foreach (var folder in folders.Where(LocalPaths.IsDirectory))
        {
            DeleteEmptyDirectories(folder);
        }

        return (count, bytes, skipped);
    }

    /// <summary>
    /// Déplace l'arborescence fichier par fichier, pour libérer la source au fur et à mesure. Un fichier
    /// utilisé par un programme reste à sa place ; s'il a déjà été copié, la copie est retirée pour ne
    /// jamais laisser de doublon. Un fichier déjà présent à la destination n'est pas écrasé.
    /// </summary>
    /// <remarks>
    /// Toujours appelé sous l'identité de l'utilisateur (<see cref="UserSession"/>). Un dossier qui est un lien
    /// est ignoré, au départ comme à l'arrivée : rien n'est créé derrière lui.
    /// </remarks>
    public static (int Moved, long Bytes, int Skipped) MoveTree(string source, string target)
    {
        int moved = 0, skipped = 0;
        long bytes = 0;
        if (!LocalPaths.IsDirectory(source))
        {
            return (0, 0, 0);
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        SafeFiles.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", options).ToList())
        {
            // Un parent se vérifie avant chaque création : un dossier existant peut être un lien.
            var copy = Path.Combine(target, Path.GetRelativePath(source, directory));
            if (SafeFiles.IsGenuine(Path.GetDirectoryName(copy)!))
            {
                Directory.CreateDirectory(copy);
            }
        }

        foreach (var file in new DirectoryInfo(source).EnumerateFiles("*", options).ToList())
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file.FullName));
            if (File.Exists(destination) || !SafeFiles.IsGenuine(file.FullName) || !SafeFiles.IsGenuine(Path.GetDirectoryName(destination)!))
            {
                skipped++;
                continue;
            }

            var length = file.Length;
            try
            {
                File.Move(file.FullName, destination);
                moved++;
                bytes += length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Copié mais pas supprimé (fichier ouvert en lecture) : la copie est retirée.
                if (File.Exists(file.FullName) && File.Exists(destination))
                {
                    TryDelete(destination);
                }

                skipped++;
            }
        }

        DeleteEmptyDirectories(source);
        return (moved, bytes, skipped);
    }

    /// <summary>Taille totale des fichiers d'un dossier, sans suivre les liens.</summary>
    public static long SizeOf(string folder) => Measure([folder]).Bytes;

    /// <summary>Identifiant court et stable d'un chemin, envoyé à l'application à la place du chemin lui-même.</summary>
    public static string Id(string path) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..16];

    public static bool TryDelete(string path) => SafeFiles.Delete(path);

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.GetCultureInfo("fr-FR"), $"{bytes / (double)(1L << 30):0.0} Go"),
        >= 1L << 20 => string.Create(CultureInfo.GetCultureInfo("fr-FR"), $"{bytes / (double)(1L << 20):0} Mo"),
        _ => string.Create(CultureInfo.GetCultureInfo("fr-FR"), $"{bytes / 1024d:0} Ko"),
    };

    /// <summary>Dossiers Temp de chaque profil utilisateur, plus celui de Windows.</summary>
    public static IEnumerable<string> TempFolders()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        foreach (var profile in StartupInventory.UserProfilePaths())
        {
            var temp = Path.Combine(profile, "AppData", "Local", "Temp");
            if (LocalPaths.IsDirectory(temp))
            {
                yield return temp;
            }
        }
    }

    private static IEnumerable<FileInfo> Enumerate(IEnumerable<string> folders)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var folder in folders.Where(LocalPaths.IsDirectory))
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                yield return file;
            }
        }
    }

    internal static void DeleteEmptyDirectories(string root)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var directory in Directory.EnumerateDirectories(root, "*", options).OrderByDescending(d => d.Length).ToList())
        {
            // Windows refuse de supprimer un dossier qui n'est pas vide : inutile de le vérifier avant.
            SafeFiles.Delete(directory);
        }
    }
}

internal static class Drives
{
    public static string SystemRoot => Path.GetPathRoot(Environment.SystemDirectory)!;

    public static bool IsOnSystemDrive(string path) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(path)), SystemRoot, StringComparison.OrdinalIgnoreCase);

    public static long FreeBytes(string root) => new DriveInfo(root).AvailableFreeSpace;

    /// <summary>
    /// Les autres disques fixes du PC, au format NTFS ou ReFS : ces formats gardent les droits d'accès
    /// de l'utilisateur et acceptent les fichiers de plus de 4 Go.
    /// </summary>
    public static IReadOnlyList<DriveInfo> OtherFixedDrives(long minimumFree) => DriveInfo.GetDrives()
        .Where(d =>
        {
            try
            {
                return d.DriveType == DriveType.Fixed
                    && d.IsReady
                    && !string.Equals(d.RootDirectory.FullName, SystemRoot, StringComparison.OrdinalIgnoreCase)
                    && d.DriveFormat is "NTFS" or "ReFS"
                    && d.AvailableFreeSpace >= minimumFree;
            }
            catch (IOException)
            {
                return false;
            }
        })
        .ToList();
}
