using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Ce qui appartient à un fichier présent, d'après le système de fichiers du support. Lu par pages, à la demande :
/// vérifier un seul fichier avant sa copie ne relit pas toute la table d'un grand disque.
/// </summary>
/// <param name="start">Position du premier cluster sur le support.</param>
internal abstract class VolumeUsage(long start, long clusterSize, long clusters)
{
    private const int PageClusters = 64 * 1024;
    private const int MaxPages = 1024;

    private readonly Dictionary<long, byte[]?> _pages = [];

    /// <returns><c>null</c> si aucun système de fichiers n'est lisible : rien ne dit alors ce qui est présent.</returns>
    public static VolumeUsage? TryOpen(IVolumeSource source, CancellationToken token)
    {
        if (NtfsVolume.TryOpen(source, token) is { } ntfs)
        {
            return ntfs.HasBitmap ? new NtfsUsage(ntfs) : null;
        }

        if (ExFatVolume.Open(source) is { } exFat)
        {
            return exFat.FindBitmap(source, exFat.OpenTable(source), token) is { } bitmap ? new ExFatUsage(source, exFat, bitmap) : null;
        }

        return FatVolume.Open(source) is { } fat ? new FatUsage(source, fat) : null;
    }

    /// <summary>
    /// État à cette position, et jusqu'où il ne change pas. <c>null</c> si la table est illisible à cet endroit.
    /// Hors des clusters, il n'y a pas de fichier présent.
    /// </summary>
    public (bool? Used, long End) RunAt(long offset)
    {
        if (offset < start)
        {
            return (false, start);
        }

        var cluster = (offset - start) / clusterSize;
        if (cluster >= clusters)
        {
            return (false, long.MaxValue);
        }

        var number = cluster / PageClusters;
        var first = number * PageClusters;
        var count = (int)Math.Min(PageClusters, clusters - first);
        if (Page(number, first, count) is not { } page)
        {
            return (null, start + ((first + count) * clusterSize));
        }

        var words = MemoryMarshal.Cast<byte, ulong>(page);
        var at = (int)(cluster - first);
        var index = at / 64;
        var used = ((words[index] >> (at % 64)) & 1) != 0;
        var different = (used ? ~words[index] : words[index]) & (ulong.MaxValue << (at % 64));
        while (different == 0 && ++index < words.Length)
        {
            different = used ? ~words[index] : words[index];
        }

        var end = different == 0 ? count : Math.Min(count, (index * 64) + BitOperations.TrailingZeroCount(different));
        return (used, start + ((first + end) * clusterSize));
    }

    /// <summary>Une partie de ce morceau appartient-elle à un fichier présent ? <c>null</c> si une partie de la réponse manque.</summary>
    public bool? AnyUsed(Extent extent, CancellationToken token)
    {
        bool? any = false;
        for (var at = extent.Offset; at < extent.Offset + extent.Length;)
        {
            token.ThrowIfCancellationRequested();
            var (used, end) = RunAt(at);
            if (used == true)
            {
                return true;
            }

            any = used is null ? null : any;
            at = end;
        }

        return any;
    }

    /// <summary>Octets de ces morceaux qui appartiennent à un fichier présent. Ce qui est illisible n'est pas compté.</summary>
    public long CountUsed(IEnumerable<Extent> extents, CancellationToken token)
    {
        long total = 0;
        foreach (var extent in extents.Where(e => e.Offset >= 0))
        {
            var stop = extent.Offset + extent.Length;
            for (var at = extent.Offset; at < stop;)
            {
                token.ThrowIfCancellationRequested();
                var (used, end) = RunAt(at);
                end = Math.Min(end, stop);
                total += used == true ? end - at : 0;
                at = end;
            }
        }

        return total;
    }

    /// <summary>Remplit un bit par cluster, 1 s'il est occupé ; <c>false</c> si la table est illisible à cet endroit.</summary>
    protected abstract bool TryFill(long first, int count, Span<byte> bits);

    private byte[]? Page(long number, long first, int count)
    {
        if (_pages.TryGetValue(number, out var page))
        {
            return page;
        }

        if (_pages.Count >= MaxPages)
        {
            _pages.Clear();
        }

        page = new byte[PageClusters / 8];
        return _pages[number] = TryFill(first, count, page) ? page : null;
    }

    private sealed class NtfsUsage(NtfsVolume volume) : VolumeUsage(0, volume.ClusterSize, volume.ClusterCount)
    {
        protected override bool TryFill(long first, int count, Span<byte> bits) => volume.TryReadBitmap(first / 8, bits[..((count + 7) / 8)]);
    }

    private sealed class ExFatUsage(IVolumeSource source, ExFatVolume volume, ExtentMap bitmap) : VolumeUsage(volume.DataOffset, volume.ClusterSize, volume.LastCluster - 1L)
    {
        protected override bool TryFill(long first, int count, Span<byte> bits)
        {
            try
            {
                return bitmap.TryRead(source, first / 8, bits[..((count + 7) / 8)]);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    private sealed class FatUsage(IVolumeSource source, FatVolume volume) : VolumeUsage(volume.DataOffset, volume.ClusterSize, volume.LastCluster - 1L)
    {
        private readonly ClusterTable _table = new(source, volume.TableOffset, volume.TableBytes, volume.Tables);

        protected override bool TryFill(long first, int count, Span<byte> bits)
        {
            // Les deux premières cases de la table ne désignent aucun cluster.
            var from = (first + 2) * volume.Bits / 8;
            var entries = new byte[((((first + count + 2) * volume.Bits) + 7) / 8) - from];
            if (!_table.TryReadRaw(from, entries))
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                var used = volume.Bits switch
                {
                    12 => (BinaryPrimitives.ReadUInt16LittleEndian(entries.AsSpan(i * 12 / 8)) & (i % 2 == 0 ? 0x0FFF : 0xFFF0)) != 0,
                    16 => BinaryPrimitives.ReadUInt16LittleEndian(entries.AsSpan(i * 2)) != 0,
                    _ => (BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 4)) & 0x0FFFFFFF) != 0,
                };
                bits[i / 8] |= (byte)(used ? 1 << (i % 8) : 0);
            }

            return true;
        }
    }
}
