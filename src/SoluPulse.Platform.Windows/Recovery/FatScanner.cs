using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Fichiers supprimés d'une clé ou d'une carte en FAT12, FAT16 ou FAT32. L'entrée du dossier survit à la
/// suppression, mais pas la chaîne des clusters : au-delà du premier, l'emplacement est supposé.
/// </summary>
public sealed class FatScanner : IDeletedFileScanner
{
    public bool Recognizes(IVolumeSource source, CancellationToken cancellationToken) => FatVolume.Open(source) is not null;

    public void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var steady = new SteadyProgress(progress);
        if (FatVolume.Open(source) is { } volume)
        {
            new FatWalk(source, volume, found, steady, cancellationToken).Run();
        }

        steady.Report(1);
    }
}

/// <summary>Disposition d'un volume FAT, bornée par la taille réelle du support et non par ce qu'il annonce.</summary>
internal sealed record FatVolume(int Bits, long TableOffset, long TableBytes, int Tables, long RootOffset, int RootBytes, uint RootCluster, long DataOffset, int ClusterSize, uint LastCluster)
{
    public static FatVolume? Open(IVolumeSource source)
    {
        Span<byte> boot = stackalloc byte[512];
        if (!RawRead.Try(source, 0, boot) || boot[510] != 0x55 || boot[511] != 0xAA || boot[0] is not (0xEB or 0xE9))
        {
            return null;
        }

        int sector = BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]);
        int perCluster = boot[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]);
        int tables = boot[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot[17..]);
        long sectors = BinaryPrimitives.ReadUInt16LittleEndian(boot[19..]);
        long tableSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot[22..]);
        if (sector is not (512 or 1024 or 2048 or 4096) || !BitOperations.IsPow2(perCluster) || sector * perCluster > 256 * 1024
            || reserved == 0 || tables is not (1 or 2) || boot[21] is not (0xF0 or >= 0xF8))
        {
            return null;
        }

        if (sectors == 0)
        {
            sectors = BinaryPrimitives.ReadUInt32LittleEndian(boot[32..]);
        }

        var fat32 = tableSectors == 0;
        if (fat32)
        {
            tableSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot[36..]);
        }

        if (tableSectors == 0 || fat32 != (rootEntries == 0))
        {
            return null;
        }

        var tableOffset = (long)reserved * sector;
        var tableBytes = tableSectors * sector;
        var rootOffset = tableOffset + (tables * tableBytes);
        var rootBytes = ((rootEntries * 32) + sector - 1) / sector * sector;
        var dataOffset = rootOffset + rootBytes;
        var clusterSize = sector * perCluster;
        var clusters = (Math.Min(sectors * sector, source.Length) - dataOffset) / clusterSize;
        if (clusters < 1)
        {
            return null;
        }

        var bits = fat32 ? 32 : clusters < 4085 ? 12 : 16;
        clusters = Math.Min(clusters, (tableBytes * 8 / bits) - 2);
        clusters = Math.Min(clusters, bits switch { 12 => 4084, 16 => 65524, _ => 0x0FFFFFF4 });
        var root = fat32 ? BinaryPrimitives.ReadUInt32LittleEndian(boot[44..]) & 0x0FFFFFFF : 0;
        if (clusters < 1 || (fat32 && (root < 2 || root > clusters + 1)))
        {
            return null;
        }

        return new FatVolume(bits, tableOffset, tableBytes, tables, rootOffset, rootBytes, root, dataOffset, clusterSize, (uint)(clusters + 1));
    }
}

internal sealed class FatWalk : CardWalk
{
    private const int EntrySize = 32;
    private const int LongPieces = 20;
    private const int LongPieceChars = 13;

    private readonly FatVolume _volume;
    private readonly byte[] _pieces = new byte[LongPieces * EntrySize];
    private readonly byte[] _cluster;
    private int _pieceCount;

    /// <summary>Lectures au hasard autorisées pour retrouver les premiers clusters tronqués.</summary>
    private int _probes = 200_000;

    public FatWalk(IVolumeSource source, FatVolume volume, Func<DeletedFile, bool> found, SteadyProgress progress, CancellationToken token)
        : base(source, new ClusterHeap(volume.DataOffset, volume.ClusterSize, volume.LastCluster), new ClusterTable(source, volume.TableOffset, volume.TableBytes, volume.Tables), found, progress, token)
    {
        _volume = volume;
        _cluster = new byte[volume.ClusterSize];
    }

    protected override CardDirectory Root => new(_volume.RootCluster, false, CardFolder.Root);

    protected override void LoadMap()
    {
        if (_volume.Bits == 12)
        {
            for (uint c = 2; c <= Heap.Last; c++)
            {
                if (Entry(c) is not { } value)
                {
                    Heap.Uncertain = true;
                }
                else if (value != 0)
                {
                    Heap.MarkUsed(c);
                }
            }

            return;
        }

        var width = _volume.Bits / 8;
        var total = ((long)Heap.Last + 1) * width;
        var chunk = new byte[(int)Math.Min(64 * 1024, total)];
        for (long at = 0; at < total; at += chunk.Length)
        {
            Token.ThrowIfCancellationRequested();
            var part = chunk.AsSpan(0, (int)Math.Min(chunk.Length, total - at));
            if (!Table.TryReadRaw(at, part))
            {
                Heap.Uncertain = true;
                continue;
            }

            var cluster = (uint)(at / width);
            for (var i = 0; i < part.Length; i += width, cluster++)
            {
                var used = width == 2
                    ? BinaryPrimitives.ReadUInt16LittleEndian(part[i..]) != 0
                    : (BinaryPrimitives.ReadUInt32LittleEndian(part[i..]) & 0x0FFFFFFF) != 0;
                if (used)
                {
                    Heap.MarkUsed(cluster);
                }
            }

            Progress.Report(0.3 * at / total);
        }
    }

    protected override void ReadDirectory(CardDirectory directory)
    {
        ForgetPieces();
        if (directory.Cluster == 0)
        {
            ReadArea(_volume.RootOffset, _volume.RootBytes, directory);
        }
        else if (directory.Deleted)
        {
            ReadDeletedDirectory(directory);
        }
        else
        {
            for (var cluster = directory.Cluster; Heap.Contains(cluster) && Visit(cluster); cluster = Entry(cluster) ?? 0)
            {
                if (!ReadArea(Heap.Offset(cluster), Heap.ClusterSize, directory))
                {
                    return;
                }
            }
        }
    }

    /// <summary>Un dossier supprimé n'a plus de chaîne : on continue dans les clusters libres suivants tant qu'ils contiennent des entrées.</summary>
    private void ReadDeletedDirectory(CardDirectory directory)
    {
        for (var cluster = directory.Cluster; Heap.IsFree(cluster); cluster = Heap.NextFree(cluster + 1))
        {
            if (!RawRead.Try(Source, Heap.Offset(cluster), _cluster)
                || !(cluster == directory.Cluster ? StartsDirectory(_cluster, cluster) : ContinuesDirectory(_cluster))
                || !Visit(cluster)
                || !Parse(_cluster, directory))
            {
                return;
            }
        }
    }

    protected override void Interrupted() => ForgetPieces();

    protected override bool Parse(ReadOnlySpan<byte> area, CardDirectory directory)
    {
        for (var i = 0; i + EntrySize <= area.Length && !Stopped; i += EntrySize)
        {
            var entry = area.Slice(i, EntrySize);
            if (entry[0] == 0)
            {
                return false;
            }

            if ((entry[11] & 0x3F) == 0x0F)
            {
                KeepPiece(entry);
                continue;
            }

            if ((entry[11] & 0x08) == 0 && entry[0] != (byte)'.' && PlausibleShortEntry(entry))
            {
                Handle(entry, directory);
            }

            ForgetPieces();
        }

        return !Stopped;
    }

    private void Handle(ReadOnlySpan<byte> entry, CardDirectory directory)
    {
        var erased = entry[0] == 0xE5;
        var lost = erased || directory.Deleted;
        var cluster = FirstCluster(entry);
        // Windows efface souvent les 16 bits hauts : au-delà de 65 535 clusters, un numéro sans eux est douteux.
        var doubtful = lost && _volume.Bits == 32 && cluster <= 0xFFFF && Heap.Last > 0xFFFF;
        if ((entry[11] & 0x10) != 0)
        {
            if (lost)
            {
                cluster = FindDirectory(cluster, doubtful);
            }

            if (Heap.Contains(cluster))
            {
                Enqueue(directory.Folder, Name(entry, erased), new CardDirectory(cluster, lost, CardFolder.Root));
            }

            return;
        }

        long size = BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]);
        if (!lost || size == 0 || size > Heap.Bytes)
        {
            return;
        }

        var name = Name(entry, erased);
        var certain = true;
        if (doubtful)
        {
            (cluster, certain) = FindFile(cluster, name);
        }

        var extents = Heap.IsFree(cluster) ? Heap.Suppose(cluster, size) : null;
        var chance = extents is null ? RecoveryChance.Perdu
            : certain && extents.Count == 1 && (size <= Heap.ClusterSize || IsWhole(cluster, size, name)) ? RecoveryChance.Bonne
            : RecoveryChance.Partielle;
        Emit(directory, name, size, Timestamp(entry), chance, extents);
    }

    private uint FirstCluster(ReadOnlySpan<byte> entry)
    {
        uint low = BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]);
        return _volume.Bits == 32 ? low | ((BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) & 0x0FFFu) << 16) : low;
    }

    /// <summary>Un dossier porte son propre numéro de cluster dans son entrée « . » : il se retrouve sans rien supposer.</summary>
    private uint FindDirectory(uint cluster, bool doubtful)
    {
        Span<byte> head = stackalloc byte[2 * EntrySize];
        foreach (var candidate in Candidates(cluster, doubtful))
        {
            if (Probe(candidate, head) && StartsDirectory(head, candidate))
            {
                return candidate;
            }
        }

        return 0;
    }

    /// <summary>Le seul emplacement libre dont le contenu correspond à l'extension ; à défaut de pouvoir vérifier, le numéro tel qu'il est écrit.</summary>
    private (uint Cluster, bool Certain) FindFile(uint cluster, string name)
    {
        var extension = Path.GetExtension(name);
        Span<byte> head = stackalloc byte[16];
        if (SignatureScanner.MatchesExtension(extension, head) is null)
        {
            return (cluster, false);
        }

        uint match = 0;
        var matches = 0;
        foreach (var candidate in Candidates(cluster, true))
        {
            if (Probe(candidate, head) && SignatureScanner.MatchesExtension(extension, head) == true)
            {
                matches++;
                if (match != cluster || matches == 1)
                {
                    match = candidate;
                }
            }
        }

        return matches == 1 ? (match, match == cluster)
            : matches > 1 && match == cluster ? (cluster, false)
            : (0, false);
    }

    /// <summary>
    /// Au-delà du premier cluster, l'emplacement n'est que supposé. Un début et une fin conformes au format, à la bonne
    /// distance l'un de l'autre, confirment que le fichier est d'un seul tenant.
    /// </summary>
    private bool IsWhole(uint cluster, long size, string name)
    {
        var extension = Path.GetExtension(name);
        Span<byte> head = stackalloc byte[16];
        Span<byte> tail = stackalloc byte[(int)Math.Min(64, size)];
        return SignatureScanner.MatchesExtension(extension, head) is not null
            && Probe(cluster, head) && SignatureScanner.MatchesExtension(extension, head) == true
            && _probes-- > 0 && RawRead.Try(Source, Heap.Offset(cluster) + size - tail.Length, tail) && SignatureScanner.MatchesEnd(extension, tail);
    }

    private IEnumerable<uint> Candidates(uint cluster, bool doubtful)
    {
        for (long candidate = cluster; candidate <= Heap.Last; candidate += 0x10000)
        {
            if (Heap.IsFree((uint)candidate))
            {
                yield return (uint)candidate;
            }

            if (!doubtful)
            {
                yield break;
            }
        }
    }

    private bool Probe(uint cluster, Span<byte> head)
    {
        Token.ThrowIfCancellationRequested();
        return _probes-- > 0 && RawRead.Try(Source, Heap.Offset(cluster), head);
    }

    private bool StartsDirectory(ReadOnlySpan<byte> area, uint cluster) =>
        area[0] is (byte)'.' or 0xE5 && !area[1..11].ContainsAnyExcept((byte)' ') && (area[11] & 0x18) == 0x10
        && FirstCluster(area) == cluster
        && area[32] is (byte)'.' or 0xE5 && area[33] == (byte)'.' && !area[34..43].ContainsAnyExcept((byte)' ') && (area[43] & 0x18) == 0x10;

    private static bool ContinuesDirectory(ReadOnlySpan<byte> area)
    {
        for (var i = 0; i < area.Length; i += EntrySize)
        {
            var entry = area.Slice(i, EntrySize);
            if (entry[0] == 0)
            {
                return i > 0;
            }

            var piece = (entry[11] & 0x3F) == 0x0F && entry[12] == 0 && entry[26] == 0 && entry[27] == 0;
            if (!piece && (entry[0] == (byte)'.' || !PlausibleShortEntry(entry)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool PlausibleShortEntry(ReadOnlySpan<byte> entry) =>
        (entry[11] & 0xC0) == 0 && entry[1..11].IndexOfAnyInRange((byte)0, (byte)0x1F) < 0 && (entry[0] >= 0x20 || entry[0] == 0x05);

    private uint? Entry(uint cluster)
    {
        Span<byte> raw = stackalloc byte[4];
        raw.Clear();
        long at = _volume.Bits switch { 12 => cluster + (cluster / 2), 16 => cluster * 2L, _ => cluster * 4L };
        if (!Table.TryRead(at, raw[..(_volume.Bits == 32 ? 4 : 2)]))
        {
            return null;
        }

        var value = BinaryPrimitives.ReadUInt32LittleEndian(raw);
        return _volume.Bits switch
        {
            12 => (cluster & 1) != 0 ? value >> 4 : value & 0xFFF,
            16 => value,
            _ => value & 0x0FFFFFFF,
        };
    }

    private void ForgetPieces() => _pieceCount = 0;

    private void KeepPiece(ReadOnlySpan<byte> entry)
    {
        if (_pieceCount > 0 && (_pieces[(_pieceCount - 1) * EntrySize] == 0xE5) != (entry[0] == 0xE5))
        {
            ForgetPieces();
        }

        if (_pieceCount == LongPieces)
        {
            _pieces.AsSpan(EntrySize).CopyTo(_pieces);
            _pieceCount--;
        }

        entry.CopyTo(_pieces.AsSpan(_pieceCount++ * EntrySize));
    }

    private string Name(ReadOnlySpan<byte> entry, bool erased) =>
        CardNames.Safe(LongName(entry, erased) ?? ShortName(entry, erased));

    /// <summary>
    /// Nom long formé par les morceaux qui précèdent l'entrée courte. Leur somme de contrôle couvre le nom court
    /// d'origine : elle redonne la première lettre effacée, qui doit être celle du nom long.
    /// </summary>
    private string? LongName(ReadOnlySpan<byte> entry, bool erased)
    {
        if (_pieceCount == 0 || (_pieces[(_pieceCount - 1) * EntrySize] == 0xE5) != erased)
        {
            return null;
        }

        var checksum = _pieces[((_pieceCount - 1) * EntrySize) + 13];
        var first = FirstShortByte(entry, checksum);
        if (erased ? first < 0x20 && first != 0x05 : first != entry[0])
        {
            return null;
        }

        var name = new StringBuilder(LongPieces * LongPieceChars);
        var ended = false;
        for (var p = _pieceCount - 1; p >= 0 && !ended; p--)
        {
            var piece = _pieces.AsSpan(p * EntrySize, EntrySize);
            if (piece[13] != checksum)
            {
                // Morceau d'un autre fichier : le nom doit s'être terminé avant.
                break;
            }

            for (var i = 0; i < LongPieceChars; i++)
            {
                var at = i < 5 ? 1 + (i * 2) : i < 11 ? 14 + ((i - 5) * 2) : 28 + ((i - 11) * 2);
                var c = (char)BinaryPrimitives.ReadUInt16LittleEndian(piece[at..]);
                if (c == 0)
                {
                    ended = true;
                    break;
                }

                name.Append(c);
            }
        }

        var text = name.ToString();
        var letter = text.AsSpan().TrimStart(" .");
        if (letter.IsEmpty || text.Length > 255)
        {
            return null;
        }

        return erased && char.IsAsciiLetterOrDigit(letter[0]) && char.ToUpperInvariant(letter[0]) != first ? null : text;
    }

    /// <summary>Déroule à l'envers la somme de contrôle du nom court pour retrouver son premier octet.</summary>
    private static byte FirstShortByte(ReadOnlySpan<byte> entry, byte checksum)
    {
        for (var i = 10; i > 0; i--)
        {
            checksum = RotateLeft((byte)(checksum - entry[i]));
        }

        return checksum;
    }

    private static byte RotateLeft(byte value) => (byte)((value << 1) | (value >> 7));

    private static string ShortName(ReadOnlySpan<byte> entry, bool erased)
    {
        Span<byte> raw = stackalloc byte[11];
        entry[..11].CopyTo(raw);
        raw[0] = erased ? (byte)'_' : raw[0] == 0x05 ? (byte)0xE5 : raw[0];
        var stem = CardNames.Oem.GetString(raw[..8]).TrimEnd(' ');
        var extension = CardNames.Oem.GetString(raw[8..]).TrimEnd(' ');
        stem = (entry[12] & 0x08) != 0 ? stem.ToLowerInvariant() : stem;
        extension = (entry[12] & 0x10) != 0 ? extension.ToLowerInvariant() : extension;
        return extension.Length == 0 ? stem : $"{stem}.{extension}";
    }

    private static DateTimeOffset? Timestamp(ReadOnlySpan<byte> entry) =>
        CardNames.DosTime(BinaryPrimitives.ReadUInt16LittleEndian(entry[24..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[22..])) is { } time
            ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local))
            : null;
}

/// <summary>Dossier à lire. <paramref name="Contiguous"/> et <paramref name="Length"/> ne servent qu'à exFAT.</summary>
internal sealed record CardDirectory(uint Cluster, bool Deleted, CardFolder Folder, bool Contiguous = false, long Length = 0);

/// <summary>Place d'un dossier dans l'arborescence. Le chemin n'est composé qu'à la demande : la file d'attente reste légère.</summary>
internal sealed class CardFolder(CardFolder? parent, string name)
{
    public const string Unknown = "…";

    /// <summary>64 dossiers de 255 lettres donneraient des chemins de 16 000 lettres, un par fichier.</summary>
    public const int MaxPath = 1024;

    public static readonly CardFolder Root = new(null, "");

    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

    public CardFolder Child(string childName) => new(this, childName);

    /// <returns>« Photos\Vacances », ou « …\Vacances » si le chemin est trop long : les derniers dossiers sont les plus utiles.</returns>
    public string Compose()
    {
        var names = new Stack<string>();
        var left = MaxPath - Unknown.Length;
        for (var folder = this; folder.Up is { } up; folder = up)
        {
            left -= folder.Label.Length + 1;
            if (left < 0)
            {
                names.Push(Unknown);
                break;
            }

            names.Push(folder.Label);
        }

        return string.Join('\\', names);
    }

    private CardFolder? Up => parent;

    private string Label => name;
}

/// <summary>
/// Parcours d'une arborescence FAT ou exFAT venue d'un support qui n'est pas de confiance : sans récursion,
/// chaque cluster de dossier lu une seule fois, profondeur et volumes bornés.
/// </summary>
internal abstract class CardWalk(IVolumeSource source, ClusterHeap heap, ClusterTable table, Func<DeletedFile, bool> found, SteadyProgress progress, CancellationToken token)
{
    private const int MaxDepth = 64;
    private const int MaxPending = 100_000;
    private const int MaxDirectoryClusters = 1_000_000;
    private const int ErasedCheck = 64 * 1024;

    /// <summary>Lettres des noms de dossiers gardés pendant le parcours, tous dossiers confondus.</summary>
    private const int MaxNameCharacters = 32 * 1024 * 1024;

    private readonly Queue<CardDirectory> _pending = new();
    private readonly HashSet<uint> _visited = [];
    private readonly byte[] _area = new byte[64 * 1024];

    /// <summary>Morceaux de fichiers rendus au total : une table trafiquée ne doit pas remplir la mémoire.</summary>
    private int _extentBudget = 4_000_000;
    private int _nameBudget = MaxNameCharacters;

    /// <summary>Chemin du dossier en cours, le seul gardé composé.</summary>
    private (CardFolder Folder, string Path) _path = (CardFolder.Root, "");

    protected IVolumeSource Source { get; } = source;

    protected ClusterHeap Heap { get; } = heap;

    protected ClusterTable Table { get; } = table;

    protected SteadyProgress Progress { get; } = progress;

    protected CancellationToken Token { get; } = token;

    protected bool Stopped { get; private set; }

    protected abstract CardDirectory Root { get; }

    /// <summary>Relève les clusters occupés.</summary>
    protected abstract void LoadMap();

    protected abstract void ReadDirectory(CardDirectory directory);

    /// <summary>Lit des entrées ; rend <c>false</c> à la fin du dossier.</summary>
    protected abstract bool Parse(ReadOnlySpan<byte> area, CardDirectory directory);

    /// <summary>Un secteur manque : les entrées en cours de lecture ne se suivent plus.</summary>
    protected abstract void Interrupted();

    public void Run()
    {
        LoadMap();
        Heap.CountFree();
        Progress.Report(0.3);
        _pending.Enqueue(Root);
        for (long done = 1; !Stopped && _pending.TryDequeue(out var directory); done++)
        {
            Token.ThrowIfCancellationRequested();
            ReadDirectory(directory);
            Progress.Report(0.3 + (0.7 * done / (done + _pending.Count)));
        }
    }

    /// <param name="directory">Dossier à lire plus tard ; sa place dans l'arborescence est remplie ici.</param>
    protected void Enqueue(CardFolder parent, string name, CardDirectory directory)
    {
        if (parent.Depth < MaxDepth && _pending.Count < MaxPending && !_visited.Contains(directory.Cluster))
        {
            _nameBudget = Math.Max(-1, _nameBudget - name.Length);
            _pending.Enqueue(directory with { Folder = parent.Child(_nameBudget >= 0 ? name : CardFolder.Unknown) });
        }
    }

    /// <summary>Faux si ce cluster a déjà été lu : chaîne en boucle ou dossiers croisés.</summary>
    protected bool Visit(uint cluster)
    {
        Token.ThrowIfCancellationRequested();
        return _visited.Count < MaxDirectoryClusters && _visited.Add(cluster);
    }

    protected bool ReadArea(long offset, long length, CardDirectory directory)
    {
        for (long at = 0; at < length; at += _area.Length)
        {
            Token.ThrowIfCancellationRequested();
            var part = _area.AsSpan(0, (int)Math.Min(_area.Length, length - at));
            if (RawRead.Try(Source, offset + at, part))
            {
                if (!Parse(part, directory))
                {
                    return false;
                }

                continue;
            }

            for (var s = 0; s < part.Length; s += RawRead.Sector)
            {
                Token.ThrowIfCancellationRequested();
                var sector = part.Slice(s, RawRead.Sector);
                if (!RawRead.Try(Source, offset + at + s, sector))
                {
                    Interrupted();
                }
                else if (!Parse(sector, directory))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <param name="extents">Emplacement complet du fichier, ou <c>null</c> s'il est perdu.</param>
    protected void Emit(CardDirectory directory, string name, long size, DateTimeOffset? modified, RecoveryChance chance, List<Extent>? extents, bool reused = false)
    {
        Token.ThrowIfCancellationRequested();
        if (extents is not null && (_extentBudget -= extents.Count - 1) < 0)
        {
            _extentBudget = 0;
            extents = null;
        }

        if (extents is not null && !extents.Exists(e => e.Offset >= 0))
        {
            extents = null; // Place réservée mais jamais écrite : il n'y a aucun contenu à rendre.
        }

        if (extents is null || IsErased(extents[0]))
        {
            chance = RecoveryChance.Perdu;
        }
        else if (Heap.Uncertain && chance == RecoveryChance.Bonne)
        {
            chance = RecoveryChance.Partielle;
        }

        if (_path.Folder != directory.Folder)
        {
            _path = (directory.Folder, directory.Folder.Compose());
        }

        if (!found(new DeletedFile(_path.Path, name, size, modified, chance, extents ?? (IReadOnlyList<Extent>)[]) { Reused = reused || Heap.Uncertain }))
        {
            Stopped = true;
        }
    }

    /// <summary>Début entièrement à zéro : effacé par le support. 64 Ko, car une image ISO commence par 32 Ko de zéros.</summary>
    private bool IsErased(Extent first)
    {
        if (first.Offset < 0)
        {
            return false;
        }

        var length = (int)Math.Min(ErasedCheck, first.Length);
        Span<byte> head = stackalloc byte[Math.Min(512, length)];
        if (!RawRead.Try(Source, first.Offset, head) || head.ContainsAnyExcept((byte)0))
        {
            return false;
        }

        var rest = new byte[length];
        return RawRead.Try(Source, first.Offset, rest) && !rest.AsSpan().ContainsAnyExcept((byte)0);
    }
}

/// <summary>Clusters du support et leur occupation : un bit chacun.</summary>
internal sealed class ClusterHeap
{
    /// <summary>Au-delà, un emplacement supposé n'a plus de sens.</summary>
    private const int MaxFragments = 4096;

    private readonly long _start;
    private readonly ulong[] _used;
    private long _free;

    public ClusterHeap(long start, int clusterSize, uint last)
    {
        _start = start;
        ClusterSize = clusterSize;
        Last = last;
        _used = new ulong[(last / 64) + 1];
        _used[0] = 0b11;
        if (last % 64 != 63)
        {
            _used[^1] |= ulong.MaxValue << (int)((last % 64) + 1);
        }
    }

    public int ClusterSize { get; }

    public uint Last { get; }

    public long Bytes => (Last - 1L) * ClusterSize;

    /// <summary>Une partie de la table est illisible : ses clusters sont comptés libres sans certitude.</summary>
    public bool Uncertain { get; set; }

    public long Offset(uint cluster) => _start + ((cluster - 2L) * ClusterSize);

    public bool Contains(uint cluster) => cluster >= 2 && cluster <= Last;

    public bool IsFree(uint cluster) => Contains(cluster) && (_used[cluster / 64] >> (int)(cluster % 64) & 1) == 0;

    public void MarkUsed(uint cluster)
    {
        if (Contains(cluster))
        {
            _used[cluster / 64] |= 1UL << (int)(cluster % 64);
        }
    }

    public void CountFree()
    {
        _free = 0;
        foreach (var word in _used)
        {
            _free += 64 - BitOperations.PopCount(word);
        }
    }

    /// <summary>Premier cluster libre à partir de celui-ci, ou 0.</summary>
    public uint NextFree(uint from) => (uint)Next(from, ulong.MaxValue, 0);

    /// <summary>Premier cluster occupé à partir de celui-ci, ou celui qui suit le dernier.</summary>
    public long NextUsed(uint from) => Math.Min(Next(from, 0, Last + 1L), Last + 1L);

    private long Next(uint from, ulong invert, long none)
    {
        if (from > Last)
        {
            return none;
        }

        var index = (int)(from / 64);
        var word = (_used[index] ^ invert) & (ulong.MaxValue << (int)(from % 64));
        while (word == 0)
        {
            if (++index == _used.Length)
            {
                return none;
            }

            word = _used[index] ^ invert;
        }

        return (index * 64L) + BitOperations.TrailingZeroCount(word);
    }

    /// <summary>
    /// Emplacement supposé d'un fichier dont la chaîne est perdue : les clusters libres à partir du premier,
    /// en reprenant au début du support si besoin. Un seul morceau : tout est libre et contigu.
    /// </summary>
    public List<Extent>? Suppose(uint first, long size)
    {
        var clusters = (size + ClusterSize - 1) / ClusterSize;
        if (clusters > _free)
        {
            return null;
        }

        var extents = new List<Extent>(1);
        long cluster = first;
        var wrapped = false;
        while (true)
        {
            var end = NextUsed((uint)cluster);
            if (wrapped)
            {
                end = Math.Min(end, first);
            }

            var length = Math.Min((end - cluster) * ClusterSize, size);
            extents.Add(new Extent(Offset((uint)cluster), length));
            size -= length;
            if (size == 0)
            {
                return extents;
            }

            cluster = end <= Last ? NextFree((uint)end) : 0;
            if (cluster == 0 && !wrapped)
            {
                wrapped = true;
                cluster = NextFree(2);
            }

            if (cluster == 0 || (wrapped && cluster >= first) || extents.Count == MaxFragments)
            {
                return null;
            }
        }
    }
}

/// <summary>Table d'allocation lue par pages, avec la seconde copie en secours d'un secteur illisible.</summary>
internal sealed class ClusterTable(IVolumeSource source, long offset, long length, int copies)
{
    private const int PageSize = 4096;
    private const int Slots = 64;

    private readonly byte[]?[] _pages = new byte[Slots][];
    private readonly long[] _numbers = new long[Slots];

    public bool TryReadRaw(long at, Span<byte> buffer)
    {
        for (var copy = 0; copy < copies; copy++)
        {
            if (RawRead.Try(source, offset + (copy * length) + at, buffer))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryRead(long at, Span<byte> buffer)
    {
        if (at < 0 || at + buffer.Length > length)
        {
            return false;
        }

        for (var i = 0; i < buffer.Length; i++)
        {
            if (Page((at + i) / PageSize) is not { } page || (at + i) % PageSize >= page.Length)
            {
                return false;
            }

            buffer[i] = page[(at + i) % PageSize];
        }

        return true;
    }

    private byte[]? Page(long number)
    {
        var slot = (int)(number % Slots);
        if (_pages[slot] is null || _numbers[slot] != number)
        {
            var page = new byte[(int)Math.Min(PageSize, length - (number * PageSize))];
            // Une page illisible est retenue vide, pour ne pas insister sur un secteur abîmé.
            _pages[slot] = TryReadRaw(number * PageSize, page) ? page : [];
            _numbers[slot] = number;
        }

        return _pages[slot];
    }
}

internal static class RawRead
{
    public const int Sector = 512;

    /// <summary>Vrai si toute la zone a été lue. Une zone hors du support ou illisible rend <c>false</c>.</summary>
    public static bool Try(IVolumeSource source, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > source.Length - buffer.Length)
        {
            return false;
        }

        try
        {
            return source.Read(offset, buffer) == buffer.Length;
        }
        catch (IOException)
        {
            return false;
        }
    }
}

/// <summary>Avancement qui ne recule jamais, sans prévenir pour des écarts invisibles.</summary>
internal sealed class SteadyProgress(IProgress<double> progress)
{
    private double _last;

    public void Report(double value)
    {
        value = Math.Clamp(value, 0, 1);
        if (value >= _last + 0.002 || (value == 1 && _last < 1))
        {
            _last = value;
            progress.Report(value);
        }
    }
}

/// <summary>Noms et dates écrits sur le support.</summary>
internal static class CardNames
{
    public static readonly Encoding Oem = CodePagesEncodingProvider.Instance.GetEncoding(850) ?? Encoding.Latin1;

    /// <summary>Nom utilisable comme nom de fichier : jamais de séparateur, de « .. » ni de nom réservé par Windows.</summary>
    public static string Safe(string name)
    {
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (char.IsHighSurrogate(c) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
            {
                i++;
            }
            // Les marques de sens d'écriture (U+202A à U+202E, U+2066 à U+2069) servent à maquiller une extension.
            else if (char.IsControl(c) || char.IsSurrogate(c) || "\\/:*?\"<>|".Contains(c, StringComparison.Ordinal)
                || c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                chars[i] = '_';
            }
        }

        var safe = new string(chars).TrimEnd(' ', '.');
        return safe.Length == 0 ? "_" : IsReserved(safe) ? "_" + safe : safe;
    }

    private static bool IsReserved(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is (>= '0' and <= '9') or '¹' or '²' or '³');
    }

    public static DateTime? DosTime(int date, int time)
    {
        int year = 1980 + (date >> 9), month = (date >> 5) & 15, day = date & 31;
        int hour = time >> 11, minute = (time >> 5) & 63, second = (time & 31) * 2;
        return month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) && hour < 24 && minute < 60 && second < 60
            ? new DateTime(year, month, day, hour, minute, second)
            : null;
    }
}
