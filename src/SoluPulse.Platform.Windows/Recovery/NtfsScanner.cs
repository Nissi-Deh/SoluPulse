using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Fichiers supprimés d'un volume NTFS. Supprimer un fichier marque seulement sa place comme libre dans la table
/// des fichiers (MFT) : son nom, sa date et son emplacement y restent jusqu'à ce que Windows réutilise cette place.
/// </summary>
public sealed class NtfsScanner : IDeletedFileScanner
{
    public bool Recognizes(IVolumeSource source, CancellationToken cancellationToken) => NtfsVolume.TryOpen(source, cancellationToken) is not null;

    public void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var volume = NtfsVolume.TryOpen(source, cancellationToken) ?? throw new IOException("La table des fichiers est illisible.");
        new Pass(volume, found, progress, cancellationToken).Run();
    }

    private sealed class Pass(NtfsVolume volume, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        private const int ReadSize = 1024 * 1024;
        private const int FirstUserRecord = 24;

        private readonly NtfsFolders _folders = new(volume);
        private readonly NtfsRecycleBin _bin = new();

        /// <summary>
        /// La table est lue deux fois : la corbeille d'abord, car ses fichiers sont ceux qu'on cherche le plus souvent.
        /// Rendus à la fin, ils seraient perdus dès que la limite de résultats est atteinte.
        /// </summary>
        public void Run()
        {
            ReadTable(0, (index, file) =>
            {
                _bin.Keep(index, file);
                return true;
            });
            foreach (var file in _bin.Resolve())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!found(file))
                {
                    return;
                }
            }

            ReadTable(0.5, (index, file) => _bin.Holds(index) || found(file));
        }

        /// <param name="done">Part du travail déjà faite : chaque lecture compte pour la moitié.</param>
        /// <param name="keep">Reçoit chaque fichier supprimé ; rend <c>false</c> pour arrêter.</param>
        private void ReadTable(double done, Func<long, DeletedFile, bool> keep)
        {
            var buffer = new byte[ReadSize];
            var perRead = ReadSize / volume.RecordSize;
            for (long first = 0; first < volume.RecordCount; first += perRead)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var records = buffer.AsSpan(0, (int)Math.Min(perRead, volume.RecordCount - first) * volume.RecordSize);
                var whole = TryReadAll(first, records);
                for (var i = 0; i * volume.RecordSize < records.Length; i++)
                {
                    var record = records.Slice(i * volume.RecordSize, volume.RecordSize);
                    if (whole ? NtfsVolume.TryApplyFixups(record) : ReadOne(first + i, record))
                    {
                        if (!Examine(first + i, record, keep))
                        {
                            return;
                        }
                    }
                }

                progress.Report(done + (0.5 * Math.Min(volume.RecordCount, first + perRead) / volume.RecordCount));
            }
        }

        private bool ReadOne(long index, Span<byte> record)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return volume.TryReadRecord(index, record);
        }

        private bool TryReadAll(long first, Span<byte> records)
        {
            try
            {
                return volume.TryReadRecords(first, records);
            }
            catch (IOException)
            {
                // Relus un par un, pour ne perdre que ceux qui sont illisibles.
                return false;
            }
        }

        /// <returns><c>false</c> pour arrêter la recherche.</returns>
        private bool Examine(long index, ReadOnlySpan<byte> record, Func<long, DeletedFile, bool> keep)
        {
            if (NtfsVolume.IsDirectory(record))
            {
                _folders.Remember(index, record);
                return true;
            }

            if (NtfsVolume.IsInUse(record) || index < FirstUserRecord || NtfsVolume.BaseReference(record) != 0)
            {
                return true;
            }

            var content = new NtfsContent(volume);
            if (!content.TryCollect(index, record) || content.Name is null)
            {
                return true;
            }

            return keep(index, Describe(content, _folders.PathOf(content.Parent)));
        }

        private DeletedFile Describe(NtfsContent content, string folder)
        {
            var file = new DeletedFile(folder, content.Name!, content.Size, content.ModifiedAt, RecoveryChance.Bonne, [], content.Resident);
            if (content.Lost)
            {
                return file with { Chance = RecoveryChance.Perdu, Resident = null };
            }

            if (content.Resident is not null)
            {
                return file;
            }

            var extents = volume.ToExtents(content.Pieces, content.Size, content.Written, out var complete);
            var clusters = extents?.Where(e => e.Offset >= 0).Sum(e => (e.Length + volume.ClusterSize - 1) / volume.ClusterSize) ?? 0;
            if (extents is null || clusters == 0)
            {
                return file with { Chance = RecoveryChance.Perdu };
            }

            var used = volume.CountUsed(extents);
            return file with
            {
                Extents = extents,
                Reused = used != 0,
                Chance = used >= clusters ? RecoveryChance.Perdu : used == 0 && complete ? RecoveryChance.Bonne : RecoveryChance.Partielle,
            };
        }
    }
}

/// <summary>
/// Dossiers d'origine, reconstruits de parent en parent. La mémoire est bornée ; un dossier absent du cache est
/// relu sur le support.
/// </summary>
internal sealed class NtfsFolders(NtfsVolume volume)
{
    public const string Root = @"\";
    private const string Unknown = "…";
    private const int RootIndex = 5;
    private const int MaxDepth = 64;
    private const int MaxCharacters = 8 * 1024 * 1024;

    /// <summary>Coût d'une entrée sans texte, pour que des noms vides ou courts soient comptés aussi.</summary>
    private const int EntryCost = 64;

    private readonly Dictionary<long, Folder?> _folders = [];
    private readonly Dictionary<ulong, string> _paths = [];
    private readonly byte[] _record = new byte[volume.RecordSize];
    private int _folderCharacters;
    private int _pathCharacters;

    public void Remember(long index, ReadOnlySpan<byte> record)
    {
        if (_folderCharacters < MaxCharacters && !_folders.ContainsKey(index))
        {
            Add(index, Read(index, record));
        }
    }

    /// <returns>« Photos\Vacances », « \ » pour la racine, « …\Vacances » si le début est perdu, ou vide si tout l'est.</returns>
    public string PathOf(ulong reference)
    {
        if (_paths.TryGetValue(reference, out var known))
        {
            return known;
        }

        var path = Build(reference);
        if (_pathCharacters > MaxCharacters)
        {
            _paths.Clear();
            _pathCharacters = 0;
        }

        _pathCharacters += path.Length + EntryCost;
        return _paths[reference] = path;
    }

    private string Build(ulong reference)
    {
        var names = new List<string>();
        var visited = new HashSet<long>();
        while (NtfsVolume.IndexOf(reference) != RootIndex)
        {
            // Une boucle ou une chaîne sans fin ne mène à aucun dossier : ce qui en a été lu est faux.
            if (names.Count >= MaxDepth || !visited.Add(NtfsVolume.IndexOf(reference)))
            {
                return "";
            }

            if (Find(NtfsVolume.IndexOf(reference)) is not { } folder || !folder.Matches(reference))
            {
                if (names.Count == 0)
                {
                    return "";
                }

                names.Add(Unknown);
                break;
            }

            names.Add(folder.Name);
            reference = folder.Parent;
        }

        names.Reverse();
        return names.Count == 0 ? Root : string.Join('\\', names);
    }

    private Folder? Find(long index)
    {
        if (_folders.TryGetValue(index, out var folder))
        {
            return folder;
        }

        folder = volume.TryReadRecord(index, _record) ? Read(index, _record) : null;
        if (_folderCharacters >= MaxCharacters)
        {
            _folders.Clear();
            _folderCharacters = 0;
        }

        Add(index, folder);
        return folder;
    }

    private void Add(long index, Folder? folder)
    {
        _folders[index] = folder;
        _folderCharacters += EntryCost + (folder?.Name.Length ?? 0);
    }

    private Folder? Read(long index, ReadOnlySpan<byte> record)
    {
        if (!NtfsVolume.IsDirectory(record) || NtfsVolume.BaseReference(record) != 0)
        {
            return null;
        }

        var content = new NtfsContent(volume);
        content.TryCollect(index, record);
        return content.Name is null ? null : new Folder(content.Name, content.Parent, BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]), NtfsVolume.IsInUse(record));
    }

    private sealed record Folder(string Name, ulong Parent, ushort Sequence, bool InUse)
    {
        public bool Matches(ulong reference) => NtfsVolume.Matches(Sequence, InUse, reference);
    }
}

/// <summary>
/// Fichiers passés par la corbeille : Windows les y renomme « $RA1B2C3.jpg » et range leur vrai chemin dans un petit
/// fichier « $IA1B2C3.jpg », supprimé en même temps. Les deux sont rapprochés une fois la table lue.
/// </summary>
internal sealed class NtfsRecycleBin
{
    private const string Bin = "$Recycle.Bin";
    private const int MaxMemory = 64 * 1024 * 1024;

    private readonly List<DeletedFile> _files = [];
    private readonly HashSet<long> _indexes = [];
    private readonly Dictionary<string, string> _origins = new(StringComparer.OrdinalIgnoreCase);
    private long _memory;

    public bool Holds(long index) => _indexes.Contains(index);

    /// <summary>Sans effet si le fichier ne vient pas de la corbeille, ou s'il n'y a plus de place : il est alors rendu tel quel.</summary>
    public void Keep(long index, DeletedFile file)
    {
        if (!file.Folder.StartsWith(Bin + @"\", StringComparison.OrdinalIgnoreCase) || _memory > MaxMemory)
        {
            return;
        }

        _indexes.Add(index);

        if (file.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) && file.Resident is { } content && ReadOrigin(content) is { } origin)
        {
            _origins[$@"{file.Folder}\{file.Name[2..]}"] = origin;
            _memory += 200 + ((file.Folder.Length + file.Name.Length + origin.Length) * sizeof(char));
            return;
        }

        _files.Add(file);
        _memory += file.MemoryCost();
    }

    public IEnumerable<DeletedFile> Resolve() => _files.Select(Resolve);

    /// <summary>
    /// Chemin d'origine sans la lettre du lecteur. En-tête de 24 octets (version, taille, date), puis 520 octets de
    /// texte (version 1) ou la longueur et le texte (version 2, depuis Windows 10).
    /// </summary>
    internal static string? ReadOrigin(ReadOnlySpan<byte> content)
    {
        if (content.Length < 28)
        {
            return null;
        }

        var start = BinaryPrimitives.ReadInt64LittleEndian(content) switch
        {
            1 => 24,
            2 => 28,
            _ => content.Length,
        };
        var text = MemoryMarshal.Cast<byte, char>(content[start..]);
        var end = text.IndexOf('\0');
        text = end < 0 ? text : text[..end];
        return text.Length > 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\' ? new string(text[3..]) : null;
    }

    /// <summary>« $Recycle.Bin\compte\$RA1B2C3\reste » devient « dossier d'origine\reste ».</summary>
    private DeletedFile Resolve(DeletedFile file)
    {
        var parts = $@"{file.Folder}\{file.Name}".Split('\\', 4);
        if (parts.Length < 3 || !parts[2].StartsWith("$R", StringComparison.OrdinalIgnoreCase) || !_origins.TryGetValue($@"{parts[0]}\{parts[1]}\{parts[2][2..]}", out var origin))
        {
            return file;
        }

        var path = parts.Length == 4 ? $@"{origin}\{parts[3]}" : origin;
        var separator = path.LastIndexOf('\\');
        return file with { Folder = separator < 0 ? NtfsFolders.Root : path[..separator], Name = path[(separator + 1)..] };
    }
}
