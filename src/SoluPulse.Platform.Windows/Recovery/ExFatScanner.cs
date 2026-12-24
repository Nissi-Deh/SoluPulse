using System.Buffers.Binary;
using System.Text;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Fichiers supprimés d'une clé ou d'une carte exFAT. La suppression n'efface qu'un bit par entrée : nom, taille
/// et premier cluster restent, protégés par une somme de contrôle, et la chaîne d'un fichier fragmenté survit souvent.
/// </summary>
public sealed class ExFatScanner : IDeletedFileScanner
{
    public bool Recognizes(IVolumeSource source, CancellationToken cancellationToken) => ExFatVolume.Open(source) is not null;

    public void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var steady = new SteadyProgress(progress);
        if (ExFatVolume.Open(source) is { } volume)
        {
            new ExFatWalk(source, volume, found, steady, cancellationToken).Run();
        }

        steady.Report(1);
    }
}

/// <summary>Disposition d'un volume exFAT, bornée par la taille réelle du support.</summary>
internal sealed record ExFatVolume(long TableOffset, long TableBytes, bool SecondTable, long DataOffset, int ClusterSize, uint LastCluster, uint RootCluster)
{
    /// <summary>Un bit par cluster : 128 Mo de mémoire au plus.</summary>
    private const long MaxClusters = 1L << 30;
    private const long BitmapSearchBytes = 16L * 1024 * 1024;
    private const int EntrySize = 32;

    /// <summary>Taille de la table d'occupation, en octets.</summary>
    public long BitmapBytes => (LastCluster + 6L) / 8;

    public static ExFatVolume? Open(IVolumeSource source)
    {
        Span<byte> boot = stackalloc byte[512];
        if (!RawRead.Try(source, 0, boot) || boot[510] != 0x55 || boot[511] != 0xAA || !boot[3..11].SequenceEqual("EXFAT   "u8))
        {
            return null;
        }

        int sectorShift = boot[108], clusterShift = boot[109], tables = boot[110];
        if (sectorShift is < 9 or > 12 || clusterShift > 25 - sectorShift || tables is not (1 or 2))
        {
            return null;
        }

        var tableOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot[80..]) << sectorShift;
        var tableBytes = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot[84..]) << sectorShift;
        var dataOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot[88..]) << sectorShift;
        long clusters = BinaryPrimitives.ReadUInt32LittleEndian(boot[92..]);
        var root = BinaryPrimitives.ReadUInt32LittleEndian(boot[96..]);
        var clusterSize = 1 << (sectorShift + clusterShift);
        clusters = Math.Min(clusters, (source.Length - dataOffset) / clusterSize);
        clusters = Math.Min(clusters, (tableBytes / 4) - 2);
        if (tableOffset == 0 || dataOffset < tableOffset + tableBytes || clusters < 1 || clusters > MaxClusters || root < 2 || root > clusters + 1)
        {
            return null;
        }

        var second = tables == 2 && (boot[106] & 1) != 0;
        return new ExFatVolume(tableOffset + (second ? tableBytes : 0), tableBytes, second, dataOffset, clusterSize, (uint)(clusters + 1), root);
    }

    public ClusterTable OpenTable(IVolumeSource source) => new(source, TableOffset, TableBytes, 1);

    /// <summary>Cluster suivant ; 0 quand la table est illisible.</summary>
    public static uint Next(ClusterTable table, uint cluster)
    {
        Span<byte> raw = stackalloc byte[4];
        return table.TryRead(cluster * 4L, raw) ? BinaryPrimitives.ReadUInt32LittleEndian(raw) : 0;
    }

    /// <summary>Table d'occupation, un bit par cluster ; plus courte que prévu si sa chaîne est coupée, <c>null</c> si elle est introuvable.</summary>
    public ExtentMap? FindBitmap(IVolumeSource source, ClusterTable table, CancellationToken token)
    {
        if (FirstBitmapCluster(source, table, token) is not { } cluster)
        {
            return null;
        }

        var bitmap = new ExtentMap([], BitmapBytes);
        for (; bitmap.Length < BitmapBytes && Contains(cluster); cluster = Next(table, cluster))
        {
            token.ThrowIfCancellationRequested();
            bitmap.Append(new Extent(Offset(cluster), ClusterSize));
        }

        return bitmap;
    }

    /// <summary>Annoncé par une entrée de la racine.</summary>
    private uint? FirstBitmapCluster(IVolumeSource source, ClusterTable table, CancellationToken token)
    {
        Span<byte> sector = stackalloc byte[RawRead.Sector];
        var cluster = RootCluster;
        for (long read = 0; read < BitmapSearchBytes && Contains(cluster); cluster = Next(table, cluster))
        {
            for (var at = 0; at < ClusterSize && read < BitmapSearchBytes; at += sector.Length, read += sector.Length)
            {
                token.ThrowIfCancellationRequested();
                if (!RawRead.Try(source, Offset(cluster) + at, sector))
                {
                    continue;
                }

                for (var i = 0; i < sector.Length; i += EntrySize)
                {
                    if (sector[i] == 0)
                    {
                        return null;
                    }

                    if (sector[i] == 0x81 && (sector[i + 1] & 1) != 0 == SecondTable)
                    {
                        return BinaryPrimitives.ReadUInt32LittleEndian(sector[(i + 20)..]);
                    }
                }
            }
        }

        return null;
    }

    private bool Contains(uint cluster) => cluster >= 2 && cluster <= LastCluster;

    private long Offset(uint cluster) => DataOffset + ((cluster - 2L) * ClusterSize);
}

internal sealed class ExFatWalk : CardWalk
{
    private const int EntrySize = 32;
    private const int NameChars = 15;
    private const long MaxDirectoryBytes = 256L * 1024 * 1024;

    /// <summary>Au-delà, la chaîne d'un fichier n'est plus crédible.</summary>
    private const int MaxChainExtents = 1_000_000;

    private readonly ExFatVolume _volume;
    private readonly byte[] _set = new byte[256 * EntrySize];
    private int _have;
    private int _need;

    /// <summary>Pas de chaîne autorisés pour toute la recherche : des milliers d'entrées peuvent désigner la même chaîne.</summary>
    private long _steps;

    public ExFatWalk(IVolumeSource source, ExFatVolume volume, Func<DeletedFile, bool> found, SteadyProgress progress, CancellationToken token)
        : base(source, new ClusterHeap(volume.DataOffset, volume.ClusterSize, volume.LastCluster), volume.OpenTable(source), found, progress, token)
    {
        _volume = volume;
        _steps = (4L * volume.LastCluster) + 1_000_000;
    }

    protected override CardDirectory Root => new(_volume.RootCluster, false, CardFolder.Root, Length: MaxDirectoryBytes);

    protected override void LoadMap()
    {
        if (_volume.FindBitmap(Source, Table, Token) is not { } bitmap)
        {
            Heap.Uncertain = true;
            return;
        }

        Heap.Uncertain = bitmap.Length < _volume.BitmapBytes;
        var chunk = new byte[(int)Math.Min(64 * 1024, Heap.ClusterSize)];
        for (long done = 0; done < bitmap.Length;)
        {
            Token.ThrowIfCancellationRequested();
            var part = chunk.AsSpan(0, (int)Math.Min(chunk.Length, bitmap.Length - done));
            try
            {
                bitmap.TryRead(Source, done, part);
                MarkUsed(part, done);
            }
            catch (IOException)
            {
                Heap.Uncertain = true;
            }

            done += part.Length;
            Progress.Report(0.3 * done / bitmap.Length);
        }
    }

    private void MarkUsed(ReadOnlySpan<byte> bitmap, long firstByte)
    {
        for (var i = 0; i < bitmap.Length; i++)
        {
            for (int bits = bitmap[i], bit = 0; bits != 0; bits >>= 1, bit++)
            {
                if ((bits & 1) != 0)
                {
                    Heap.MarkUsed((uint)(((firstByte + i) * 8) + bit + 2));
                }
            }
        }
    }

    protected override void ReadDirectory(CardDirectory directory)
    {
        Interrupted();
        var left = Math.Min(directory.Length, MaxDirectoryBytes);
        for (var cluster = directory.Cluster; left > 0 && Heap.Contains(cluster); left -= Heap.ClusterSize)
        {
            if ((directory.Deleted && !Heap.IsFree(cluster)) || !Visit(cluster) || !ReadArea(Heap.Offset(cluster), Heap.ClusterSize, directory))
            {
                return;
            }

            cluster = directory.Contiguous ? cluster + 1 : Entry(cluster);
        }
    }

    protected override void Interrupted() => _need = 0;

    protected override bool Parse(ReadOnlySpan<byte> area, CardDirectory directory)
    {
        for (var i = 0; i + EntrySize <= area.Length && !Stopped; i += EntrySize)
        {
            var entry = area.Slice(i, EntrySize);
            var type = entry[0];
            if (type == 0)
            {
                return false;
            }

            if (_need > 0)
            {
                // Entrées secondaires du même ensemble : bit 0x40, et le même état (en usage ou supprimé) que la première.
                if ((type & 0x40) != 0 && ((type ^ _set[0]) & 0x80) == 0)
                {
                    entry.CopyTo(_set.AsSpan(_have++ * EntrySize));
                    if (_have == _need)
                    {
                        _need = 0;
                        Handle(_set.AsSpan(0, _have * EntrySize), directory);
                    }

                    continue;
                }

                _need = 0;
            }

            if ((type & 0x7F) == 0x05 && entry[1] >= 2)
            {
                entry.CopyTo(_set);
                _have = 1;
                _need = entry[1] + 1;
            }
        }

        return !Stopped;
    }

    private void Handle(ReadOnlySpan<byte> set, CardDirectory directory)
    {
        var lost = directory.Deleted || (set[0] & 0x80) == 0;
        var isDirectory = (set[4] & 0x10) != 0;
        if ((!lost && !isDirectory) || (set[32] & 0x7F) != 0x40 || !ChecksumMatches(set) || Name(set) is not { } name)
        {
            return;
        }

        var stream = set.Slice(EntrySize, EntrySize);
        var contiguous = (stream[1] & 2) != 0;
        var valid = BinaryPrimitives.ReadUInt64LittleEndian(stream[8..]);
        var cluster = BinaryPrimitives.ReadUInt32LittleEndian(stream[20..]);
        var length = BinaryPrimitives.ReadUInt64LittleEndian(stream[24..]);
        if (length == 0 || length > (ulong)Heap.Bytes || valid > length)
        {
            return;
        }

        var size = (long)length;
        if (isDirectory)
        {
            if (lost ? Heap.IsFree(cluster) : Heap.Contains(cluster))
            {
                Enqueue(directory.Folder, name, new CardDirectory(cluster, lost, CardFolder.Root, contiguous, size));
            }

            return;
        }

        var (extents, chance, reused) = Locate(cluster, size, contiguous);
        Emit(directory, name, size, Timestamp(set), chance, extents is null ? null : Written(extents, (long)valid), reused);
    }

    /// <summary>Somme calculée avant la suppression, donc avec le bit « en usage » de chaque entrée.</summary>
    private static bool ChecksumMatches(ReadOnlySpan<byte> set)
    {
        ushort original = 0, current = 0;
        for (var i = 0; i < set.Length; i++)
        {
            if (i is not (2 or 3))
            {
                original = (ushort)(((original << 15) | (original >> 1)) + (i % EntrySize == 0 ? set[i] | 0x80 : set[i]));
                current = (ushort)(((current << 15) | (current >> 1)) + set[i]);
            }
        }

        var stored = BinaryPrimitives.ReadUInt16LittleEndian(set[2..]);
        return stored == original || stored == current;
    }

    private static string? Name(ReadOnlySpan<byte> set)
    {
        int length = set[EntrySize + 3];
        if (length == 0 || ((length + NameChars - 1) / NameChars) + 2 > set.Length / EntrySize)
        {
            return null;
        }

        var name = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            var piece = set[((2 + (i / NameChars)) * EntrySize)..];
            if ((piece[0] & 0x7F) != 0x41)
            {
                return null;
            }

            name.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(piece[(2 + (i % NameChars * 2))..]));
        }

        return CardNames.Safe(name.ToString());
    }

    private (List<Extent>? Extents, RecoveryChance Chance, bool Reused) Locate(uint first, long size, bool contiguous)
    {
        if (!Heap.IsFree(first))
        {
            return (null, RecoveryChance.Perdu, true);
        }

        var clusters = (size + Heap.ClusterSize - 1) / Heap.ClusterSize;
        if (contiguous || clusters == 1)
        {
            var reused = Heap.NextUsed(first) < first + clusters;
            return first + clusters - 1 > Heap.Last ? (null, RecoveryChance.Perdu, true)
                : ([new Extent(Heap.Offset(first), size)], reused ? RecoveryChance.Partielle : RecoveryChance.Bonne, reused);
        }

        return Follow(first, size) is { } chain
            ? (chain.Extents, chain.Free ? RecoveryChance.Bonne : RecoveryChance.Partielle, !chain.Free)
            : (Heap.Suppose(first, size), RecoveryChance.Partielle, false);
    }

    /// <summary>La chaîne restée dans la table, si elle a encore exactement la longueur du fichier.</summary>
    private (List<Extent> Extents, bool Free)? Follow(uint first, long size)
    {
        var extents = new List<Extent>();
        var free = true;
        var cluster = first;
        // Repère de Brent : une chaîne qui y repasse tourne en rond.
        uint mark = 0;
        for (long step = 0, next = 1; ; step++)
        {
            if (!Heap.Contains(cluster) || cluster == mark || _steps-- <= 0)
            {
                return null;
            }

            if (step == next)
            {
                mark = cluster;
                next *= 2;
            }

            if ((step & 0xFFF) == 0)
            {
                Token.ThrowIfCancellationRequested();
            }

            free &= Heap.IsFree(cluster);
            var length = Math.Min(size, Heap.ClusterSize);
            var offset = Heap.Offset(cluster);
            if (extents.Count > 0 && extents[^1].Offset + extents[^1].Length == offset)
            {
                extents[^1] = extents[^1] with { Length = extents[^1].Length + length };
            }
            else if (extents.Count == MaxChainExtents)
            {
                return null;
            }
            else
            {
                extents.Add(new Extent(offset, length));
            }

            size -= length;
            cluster = Entry(cluster);
            if (size == 0)
            {
                return cluster == uint.MaxValue ? (extents, free) : null;
            }
        }
    }

    /// <summary>Au-delà de la partie réellement écrite, exFAT rend des zéros quel que soit le contenu du support.</summary>
    private static List<Extent> Written(List<Extent> extents, long valid)
    {
        var written = new List<Extent>(extents.Count);
        long hole = 0;
        foreach (var extent in extents)
        {
            var kept = Math.Min(extent.Length, valid);
            valid -= kept;
            hole += extent.Length - kept;
            if (kept > 0)
            {
                written.Add(extent with { Length = kept });
            }
        }

        if (hole > 0)
        {
            written.Add(new Extent(-1, hole));
        }

        return written;
    }

    private uint Entry(uint cluster) => ExFatVolume.Next(Table, cluster);

    private static DateTimeOffset? Timestamp(ReadOnlySpan<byte> set)
    {
        if (CardNames.DosTime(BinaryPrimitives.ReadUInt16LittleEndian(set[14..]), BinaryPrimitives.ReadUInt16LittleEndian(set[12..])) is not { } time)
        {
            return null;
        }

        time = time.AddMilliseconds(Math.Min(set[21], (byte)199) * 10.0);
        // Décalage signé sur 7 bits, en quarts d'heure ; le bit de poids fort dit s'il est renseigné.
        var quarters = (sbyte)(set[23] << 1) >> 1;
        return (set[23] & 0x80) != 0 && Math.Abs(quarters) <= 14 * 4
            ? new DateTimeOffset(time, TimeSpan.FromMinutes(quarters * 15))
            : new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local));
    }
}
