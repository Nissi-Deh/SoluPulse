using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows;

public sealed record DiskTestOutcome(DiskHealth Verdict, string Result);

/// <summary>
/// Tests d'un disque branché. Le test de surface ne fait que lire. Les tests d'écriture n'écrivent
/// que dans des fichiers neufs, dans l'espace libre, et les suppriment à la fin : les fichiers
/// existants ne sont jamais touchés.
/// </summary>
public static partial class DiskTests
{
    private const string FolderPrefix = "SoluPulse-test-";
    private const int Block = 1024 * 1024;
    private const int Sector = 4096;
    private const int QuickSamples = 1024;
    private const int MaxBadBlocks = 64;
    private static readonly TimeSpan SlowBlock = TimeSpan.FromSeconds(1);
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>
    /// Lit la surface du disque bloc par bloc. Rapide : 1 024 zones réparties sur tout le disque et
    /// une lecture continue de 512 Mo pour la vitesse. Complet : tout le disque.
    /// </summary>
    public static DiskTestOutcome ScanSurface(int diskNumber, ulong size, bool full, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var path = $@"\\.\PhysicalDrive{diskNumber}";
        bool Present()
        {
            try
            {
                File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).Dispose();
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        return WhilePluggedIn(() => ScanSurface(path, size, full, Present, progress, cancellationToken), Present);
    }

    /// <summary>
    /// Un disque débranché répond par des erreurs de lecture, comme un disque défectueux : la différence est
    /// faite avant de conclure, pour ne jamais annoncer une panne après un simple débranchement.
    /// </summary>
    internal static DiskTestOutcome WhilePluggedIn(Func<DiskTestOutcome> test, Func<bool> present)
    {
        try
        {
            return test();
        }
        catch (IOException ex) when (IsUnplugged(ex, present))
        {
            throw new IOException("Le disque a été débranché pendant le test.", ex);
        }
    }

    /// <summary>
    /// Codes de Windows qui disent que l'appareil n'est plus là (55, 433, 1167, 1617) ou que le volume a changé
    /// (1006). Pour les autres erreurs, seule la présence du disque permet de trancher.
    /// </summary>
    internal static bool IsUnplugged(IOException exception, Func<bool> present) =>
        (exception.HResult & 0xFFFF) is 55 or 433 or 1006 or 1167 or 1617 || !present();

    private static DiskTestOutcome ScanSurface(string path, ulong size, bool full, Func<bool> present, IProgress<double> progress, CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var blocks = (long)(size / Block);
        if (blocks == 0)
        {
            return new(DiskHealth.Inconnu, "Disque trop petit pour être testé.");
        }

        var buffer = new byte[Block];
        int bad = 0, slow = 0;
        long read = 0;
        var speeds = new List<double>();
        var stopwatch = new Stopwatch();

        IEnumerable<long> Positions()
        {
            if (full)
            {
                for (var i = 0L; i < blocks; i++)
                {
                    yield return i;
                }

                yield break;
            }

            var sequential = Math.Min(512, blocks);
            for (var i = 0L; i < sequential; i++)
            {
                yield return i;
            }

            for (var i = 0; i < QuickSamples; i++)
            {
                yield return Math.Min(blocks - 1, (long)((double)i / (QuickSamples - 1) * (blocks - 1)));
            }
        }

        var total = full ? blocks : Math.Min(512, blocks) + QuickSamples;
        var done = 0L;
        var sequentialBytes = 0L;
        var sequentialTime = TimeSpan.Zero;
        foreach (var position in Positions())
        {
            cancellationToken.ThrowIfCancellationRequested();
            stopwatch.Restart();
            try
            {
                RandomAccess.Read(handle, buffer, position * Block);
                stopwatch.Stop();
                read += Block;
                if (stopwatch.Elapsed > SlowBlock)
                {
                    slow++;
                }

                if (full || done < 512)
                {
                    sequentialBytes += Block;
                    sequentialTime += stopwatch.Elapsed;
                    if (done % 256 == 255)
                    {
                        speeds.Add(sequentialBytes / 1e6 / Math.Max(sequentialTime.TotalSeconds, 1e-3));
                        sequentialBytes = 0;
                        sequentialTime = TimeSpan.Zero;
                    }
                }
            }
            catch (IOException ex) when (!IsUnplugged(ex, present))
            {
                bad++;
                if (bad >= MaxBadBlocks)
                {
                    return new(DiskHealth.Mauvais, $"Test arrêté : plus de {MaxBadBlocks} zones illisibles. Le disque est en fin de vie : copiez ce qui peut encore l'être et remplacez-le.");
                }
            }

            done++;
            if (done % 64 == 0)
            {
                progress.Report((double)done / total);
            }
        }

        progress.Report(1);
        var speed = speeds.Count > 0 ? speeds.Average() : 0;
        var text = $"{read / 1e9:0.#} Go lus · vitesse de lecture {speed:0} Mo/s";
        if (speeds.Count > 2)
        {
            text += $" (minimum {speeds.Min():0} Mo/s)";
        }

        var advice = UsbAdvice(speed);
        return bad > 0
            ? new(DiskHealth.Mauvais, $"{bad} zone(s) illisible(s) sur le disque. Copiez vos fichiers sans attendre. {text}.")
            : slow > 5
                ? new(DiskHealth.Attention, $"Aucune zone illisible, mais {slow} zone(s) très lente(s) à lire : signe de secteurs fragiles. {text}.{advice}")
                : new(DiskHealth.Bon, $"Aucune zone illisible. {text}.{advice}");
    }

    /// <summary>
    /// Écrit des données de contrôle dans l'espace libre puis les relit sans passer par le cache.
    /// Chaque secteur porte sa propre position : une fausse clé, qui réécrit au début quand sa vraie
    /// capacité est dépassée, est repérée au premier secteur qui ne contient pas la bonne position.
    /// </summary>
    /// <param name="limit">Octets à tester ; null pour tout l'espace libre (vérification de la capacité).</param>
    public static DiskTestOutcome VerifyWrite(string letter, long? limit, IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Un autre disque peut avoir pris la même lettre entre-temps : il ne compte pas.
        var identity = VolumeIdentity.Of(letter + @"\");
        bool Present() => identity is null ? new DriveInfo(letter).IsReady : VolumeIdentity.Of(letter + @"\") == identity;
        return WhilePluggedIn(() => VerifyWrite(letter, limit, Present, progress, cancellationToken), Present);
    }

    private static unsafe DiskTestOutcome VerifyWrite(string letter, long? limit, Func<bool> present, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var drive = new DriveInfo(letter);
        var available = drive.AvailableFreeSpace - (64L * Block);
        var target = Math.Min(limit ?? long.MaxValue, available) / Block * Block;
        if (target < 16L * Block)
        {
            return new(DiskHealth.Inconnu, "Pas assez d'espace libre pour le test (64 Mo au moins).");
        }

        // Nom imprévisible et dossier gardé ouvert : sur un disque où l'utilisateur peut écrire, personne ne
        // peut préparer ni substituer une jonction vers un dossier de Windows. Chaque fichier est en plus
        // vérifié à sa création, avant la première écriture.
        RemoveLeftovers(letter + @"\");
        var folder = Path.Combine(letter + @"\", FolderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var pin = SafeFiles.Pin(folder) ?? throw new IOException("Le dossier de test a été remplacé par un lien : test arrêté.");
        var created = new List<string>();
        var buffer = (byte*)NativeMemory.AlignedAlloc(Block, Sector);
        try
        {
            const long fileSize = 256L * Block;
            var files = new List<(string Path, long Start, long Length)>();
            for (long start = 0; start < target; start += fileSize)
            {
                files.Add((Path.Combine(folder, $"bloc-{files.Count:D5}.bin"), start, Math.Min(fileSize, target - start)));
            }

            var span = new Span<byte>(buffer, Block);
            var writeTime = Stopwatch.StartNew();
            var written = 0L;
            foreach (var (path, start, length) in files)
            {
                using var handle = SafeFiles.CreateNew(path, FileOptions.WriteThrough | NoBuffering, length);
                created.Add(path);
                for (var offset = 0L; offset < length; offset += Block)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Fill(span, start + offset);
                    try
                    {
                        RandomAccess.Write(handle, span, offset);
                    }
                    catch (IOException ex) when (!IsUnplugged(ex, present))
                    {
                        return new(DiskHealth.Mauvais, $"Écriture impossible après {written / 1e9:0.##} Go : le support refuse d'écrire plus loin. Capacité réelle probable : {written / 1e9:0.##} Go.");
                    }

                    written += Block;
                    progress.Report(written / (double)target / 2);
                }
            }

            var writeSpeed = written / 1e6 / Math.Max(writeTime.Elapsed.TotalSeconds, 1e-3);
            var readTime = Stopwatch.StartNew();
            var verified = 0L;
            foreach (var (path, start, length) in files)
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None, NoBuffering);
                for (var offset = 0L; offset < length; offset += Block)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count;
                    try
                    {
                        count = RandomAccess.Read(handle, span, offset);
                    }
                    catch (IOException ex) when (!IsUnplugged(ex, present))
                    {
                        count = 0;
                    }

                    if (count != Block || !Check(span, start + offset))
                    {
                        return verified == 0 && start + offset == 0
                            ? new(DiskHealth.Mauvais, "Les données écrites ne se relisent pas : support défectueux.")
                            : new(DiskHealth.Mauvais, limit is null
                                ? $"Les données ne se relisent plus au-delà de {verified / 1e9:0.##} Go alors que {drive.TotalSize / 1e9:0.#} Go sont annoncés : ce support est très probablement une contrefaçon. N'y gardez rien d'important au-delà de cette taille."
                                : $"Données corrompues à la relecture après {verified / 1e9:0.##} Go : support défectueux.");
                    }

                    verified += Block;
                    progress.Report(0.5 + (verified / (double)target / 2));
                }
            }

            var readSpeed = verified / 1e6 / Math.Max(readTime.Elapsed.TotalSeconds, 1e-3);
            var summary = $"{verified / 1e9:0.##} Go écrits et relus sans erreur · écriture {writeSpeed:0} Mo/s · lecture {readSpeed:0} Mo/s.";
            return new(DiskHealth.Bon, (limit is null ? "Capacité réelle vérifiée : " : "") + summary + UsbAdvice(readSpeed));
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
            created.ForEach(path => SafeFiles.Delete(path));
            pin.Dispose();
            SafeFiles.Delete(folder);
        }
    }

    /// <summary>Un test coupé par un débranchement ou un arrêt laisse ses fichiers : ils sont retirés au test suivant.</summary>
    internal static void RemoveLeftovers(string root)
    {
        foreach (var folder in Directory.EnumerateDirectories(root, FolderPrefix + "*").Where(f => LeftoverFolder().IsMatch(Path.GetFileName(f))))
        {
            using (var pin = SafeFiles.Pin(folder))
            {
                if (pin is null)
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(folder, "bloc-*.bin"))
                {
                    SafeFiles.Delete(file);
                }
            }

            SafeFiles.Delete(folder);
        }
    }

    [GeneratedRegex("^SoluPulse-test-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex LeftoverFolder();

    /// <summary>Vérification du système de fichiers en lecture seule (rien n'est corrigé).</summary>
    public static async Task<DiskTestOutcome> CheckFileSystemAsync(string letter, string fileSystem, CancellationToken cancellationToken)
    {
        string[] arguments = fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ? [letter, "/scan"] : [letter];
        var result = await SystemTools.RunAsync("chkdsk.exe", arguments, TimeSpan.FromHours(6), cancellationToken).ConfigureAwait(false);
        return result.ExitCode switch
        {
            0 when !result.TimedOut => new(DiskHealth.Bon, "Le système de fichiers ne présente aucune erreur."),
            _ when result.TimedOut => new(DiskHealth.Inconnu, "La vérification a pris trop de temps et a été arrêtée."),
            _ => new(DiskHealth.Attention, "Des erreurs ont été trouvées dans le système de fichiers : lancez la réparation du système de fichiers de ce disque."),
        };
    }

    /// <summary>Remplit un bloc : chaque secteur commence par sa position, le reste suit un motif qui en dépend.</summary>
    internal static void Fill(Span<byte> block, long position)
    {
        for (var sector = 0; sector < block.Length; sector += Sector)
        {
            var at = position + sector;
            var slice = block.Slice(sector, Sector);
            BinaryPrimitives.WriteInt64LittleEndian(slice, at);
            var state = (ulong)at * 0x9E3779B97F4A7C15UL | 1;
            for (var i = 8; i < Sector; i += 8)
            {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                BinaryPrimitives.WriteUInt64LittleEndian(slice[i..], state);
            }
        }
    }

    internal static bool Check(ReadOnlySpan<byte> block, long position)
    {
        Span<byte> expected = stackalloc byte[Sector];
        for (var sector = 0; sector < block.Length; sector += Sector)
        {
            Fill(expected, position + sector);
            if (!block.Slice(sector, Sector).SequenceEqual(expected))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sous 40 Mo/s, un disque USB récent est presque toujours branché en USB 2.</summary>
    internal static string UsbAdvice(double megabytesPerSecond) =>
        megabytesPerSecond is > 0 and < 40
            ? " Vitesse typique de l'USB 2 : branchez-le sur un port USB 3 (bleu ou marqué SS) avec un câble USB 3 si le disque le permet."
            : "";
}
