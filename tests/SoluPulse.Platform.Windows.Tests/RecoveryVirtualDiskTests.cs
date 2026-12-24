using System.Diagnostics;
using System.Security.Principal;
using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Créer un disque virtuel et lire un volume en brut demandent l'élévation : ailleurs, le test est signalé comme ignoré.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Skip = "Le processus n'est pas lancé en tant qu'administrateur.";
        }
    }
}

/// <summary>Le parcours complet sur un vrai volume NTFS créé par Windows, dans un petit disque virtuel temporaire.</summary>
public sealed class RecoveryVirtualDiskTests
{
    [ElevatedFact]
    public async Task FilesDeletedFromARealVolumeAreFoundWithTheirContent()
    {
        using var folder = new TestFolder();
        using var disk = new VirtualDisk(folder.At("essai.vhd"));
        var files = new Dictionary<string, byte[]>
        {
            [@"note.txt"] = NtfsImage.Random(300, 1),
            [@"Photos\Vacances à la mer, été 2026.jpg"] = NtfsImage.Random(3_000_000, 2),
            [@"Photos\Anciennes\petite.png"] = NtfsImage.Random(20_000, 3),
        };
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(disk.Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = File.Create(path);
            await stream.WriteAsync(content);
            stream.Flush(flushToDisk: true);
        }

        disk.Flush();
        File.Delete(Path.Combine(disk.Root, "note.txt"));
        Directory.Delete(Path.Combine(disk.Root, "Photos"), recursive: true);
        disk.Flush();

        using var volume = VolumeSource.Open(disk.Letter);
        var scanner = new NtfsScanner();
        Assert.True(scanner.Recognizes(volume, default));
        var found = new List<DeletedFile>();
        scanner.Scan(volume, f =>
        {
            found.Add(f);
            return true;
        }, new Progress<double>(), default);

        foreach (var (name, content) in files)
        {
            var file = Assert.Single(found, f => f.Name == Path.GetFileName(name));
            Assert.Equal(Path.GetDirectoryName(name) is { Length: > 0 } parent ? parent : NtfsFolders.Root, file.Folder);
            Assert.Equal(RecoveryChance.Bonne, file.Chance);
            using var stream = new DeletedFileStream(volume, file);
            using var recovered = new MemoryStream();
            await stream.CopyToAsync(recovered);
            Assert.Equal(content, recovered.ToArray());
        }

        using var again = VolumeSource.Open(disk.Letter);
        Assert.Equal(volume.ReadIdentity(), again.ReadIdentity());
        var listed = await disk.WaitListedAsync();
        Assert.Equal(("NTFS", false, false), (listed.FileSystem, listed.System, listed.Locked));
        Assert.Equal(listed.Fingerprint, RecoveryVolumes.Find(disk.Letter)!.Fingerprint);
    }

    private sealed class VirtualDisk : IDisposable
    {
        private readonly string _path;

        public VirtualDisk(string path)
        {
            _path = path;
            var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
            // Du début de l'alphabet : LocalPathsTests compte sur une lettre libre prise à la fin.
            Letter = $"{"GHIJKLMNOPQRSTUVWXYZ".First(c => !used.Contains(c))}:";
            try
            {
                Run(
                    $"create vdisk file=\"{path}\" maximum=64 type=fixed", $"select vdisk file=\"{path}\"", "attach vdisk",
                    "create partition primary", "format fs=ntfs quick label=ESSAI", $"assign letter={Letter[0]}");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string Letter { get; }

        public string Root => Letter + @"\";

        /// <summary>Écrit sur le support ce que Windows garde en mémoire, comme le ferait une éjection.</summary>
        public void Flush()
        {
            using var handle = File.OpenHandle($@"\\.\{Letter}", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            RandomAccess.FlushToDisk(handle);
        }

        /// <summary>Windows met quelques secondes à inscrire un disque qui vient d'apparaître.</summary>
        public async Task<RecoverableVolume> WaitListedAsync()
        {
            for (var i = 0; i < 30; i++)
            {
                if (RecoveryVolumes.Find(Letter) is { FileSystem.Length: > 0 } volume)
                {
                    return volume;
                }

                await Task.Delay(500);
            }

            throw new TimeoutException("Le disque virtuel n'apparaît pas dans la liste des volumes.");
        }

        public void Dispose()
        {
            // Jamais d'erreur ici : elle cacherait celle du test. Le dossier temporaire signale un disque resté attaché.
            if (File.Exists(_path))
            {
                try
                {
                    Run($"select vdisk file=\"{_path}\"", "detach vdisk");
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        private void Run(params string[] commands)
        {
            var script = _path + ".txt";
            File.WriteAllLines(script, commands);
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "diskpart.exe"), ["/s", script])
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"diskpart : {output}");
            }
        }
    }
}
