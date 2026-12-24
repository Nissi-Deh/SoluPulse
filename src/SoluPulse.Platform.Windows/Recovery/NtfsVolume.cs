using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>En-tête d'un attribut dans un enregistrement NTFS ; tout ce qu'il désigne reste dans l'enregistrement.</summary>
internal readonly record struct NtfsAttribute(uint Type, int Offset, int Length, bool NonResident, int NameLength, int NameOffset, ushort Flags)
{
    public const uint StandardInformation = 0x10;
    public const uint List = 0x20;
    public const uint FileName = 0x30;
    public const uint Data = 0x80;
    public const uint ReparsePoint = 0xC0;

    private const int ResidentHeader = 0x18;
    private const int NonResidentHeader = 0x40;

    public bool Named => NameLength > 0;

    /// <summary>Compressé (octet bas) ou chiffré par EFS : les octets du disque ne sont pas ceux du fichier.</summary>
    public bool Encoded => (Flags & 0x40FF) != 0;

    /// <summary>L'attribut suivant ; <c>false</c> à la fin de la liste, ou dès qu'une longueur est impossible.</summary>
    public static bool TryNext(ReadOnlySpan<byte> record, ref int position, out NtfsAttribute attribute)
    {
        attribute = default;
        if (position < 0 || position > record.Length - ResidentHeader)
        {
            return false;
        }

        var span = record[position..];
        var type = BinaryPrimitives.ReadUInt32LittleEndian(span);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
        var nonResident = span[8] != 0;
        if (type is 0 or 0xFFFFFFFF || length < (nonResident ? NonResidentHeader : ResidentHeader) || length > span.Length || length % 8 != 0)
        {
            return false;
        }

        int nameLength = span[9];
        int nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);
        if (nameLength > 0 && nameOffset + (nameLength * 2) > length)
        {
            return false;
        }

        attribute = new NtfsAttribute(type, position, (int)length, nonResident, nameLength, nameOffset, BinaryPrimitives.ReadUInt16LittleEndian(span[12..]));
        position += (int)length;
        return true;
    }

    public ReadOnlySpan<char> Name(ReadOnlySpan<byte> record) =>
        MemoryMarshal.Cast<byte, char>(record.Slice(Offset + NameOffset, NameLength * 2));

    /// <summary>Contenu rangé dans l'enregistrement ; <c>false</c> si l'attribut ment sur sa longueur.</summary>
    public bool TryValue(ReadOnlySpan<byte> record, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (NonResident)
        {
            return false;
        }

        var span = record.Slice(Offset, Length);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(span[0x10..]);
        int start = BinaryPrimitives.ReadUInt16LittleEndian(span[0x14..]);
        if (start < ResidentHeader || start > span.Length || length > span.Length - start)
        {
            return false;
        }

        value = span.Slice(start, (int)length);
        return true;
    }
}

/// <summary>Une partie du contenu d'un fichier : <paramref name="Clusters"/> donne sa place sur le support, -1 pour un trou.</summary>
internal sealed record NtfsPiece(long FirstVcn, long Count, IReadOnlyList<(long Lcn, long Count)> Clusters);

/// <summary>
/// Lecture d'un volume NTFS sans passer par Windows. Le support n'est pas de confiance : chaque valeur est
/// comparée à la taille réelle du support avant de servir, et aucune ne décide seule d'une allocation.
/// </summary>
internal sealed class NtfsVolume
{
    private const int MftIndex = 0;
    private const int BitmapIndex = 6;
    private const int MaxListBytes = 256 * 1024;

    /// <summary>Un disque très fragmenté en a quelques milliers ; au-delà, la suite de la table est ignorée.</summary>
    private const int MaxMftFragments = 100_000;
    private const int BitmapPage = 64 * 1024;
    private const int MaxBitmapPages = 64;

    private readonly IVolumeSource _source;
    private readonly long _mftCluster;
    private readonly long _mirrorCluster;
    private readonly Dictionary<long, byte[]?> _bitmapPages = [];
    private ExtentMap _mft = new([], 0);
    private ExtentMap? _bitmap;
    private long _bitmapBudget;
    private long _extensionBudget;

    /// <summary>Octets de $ATTRIBUTE_LIST encore permis pour tout le support : chaque fichier peut en citer une de 256 Ko.</summary>
    private long _listBudget = 4 * MaxListBytes;

    private NtfsVolume(IVolumeSource source, long clusterSize, long clusterCount, int recordSize, long mftCluster, long mirrorCluster)
    {
        _source = source;
        ClusterSize = clusterSize;
        ClusterCount = clusterCount;
        RecordSize = recordSize;
        _mftCluster = mftCluster;
        _mirrorCluster = mirrorCluster;
    }

    public long ClusterSize { get; }

    public long ClusterCount { get; }

    public int RecordSize { get; }

    public long RecordCount { get; private set; }

    /// <summary>$Bitmap dit quels clusters appartiennent à un fichier présent.</summary>
    public bool HasBitmap => _bitmap is not null;

    /// <returns><c>null</c> si ce n'est pas un volume NTFS dont la table des fichiers est lisible.</returns>
    public static NtfsVolume? TryOpen(IVolumeSource source, CancellationToken cancellationToken, int maxMftFragments = MaxMftFragments)
    {
        var boot = new byte[512];
        var volume = TryReadSector(source, 0, boot) ? Parse(source, boot) : null;
        if (volume is null && !HasBootMark(boot))
        {
            // Premier secteur abîmé : NTFS en garde une copie dans le dernier secteur. Elle n'est pas lue si le premier est
            // valable, car un support formaté depuis dans un autre système la garde aussi.
            foreach (var sector in (ReadOnlySpan<int>)[512, 4096])
            {
                if (volume is null && TryReadSector(source, source.Length - sector, boot))
                {
                    volume = Parse(source, boot);
                }
            }
        }

        return volume is not null && volume.TryLoadMft(maxMftFragments, cancellationToken) ? volume : null;
    }

    /// <summary>Lit un enregistrement et vérifie ses marques de contrôle.</summary>
    public bool TryReadRecord(long index, Span<byte> record)
    {
        if (index < 0 || index >= RecordCount)
        {
            return false;
        }

        try
        {
            return _mft.TryRead(_source, index * RecordSize, record[..RecordSize]) && TryApplyFixups(record[..RecordSize]);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Lit un enregistrement qui complète celui d'un fichier. Le total est borné : un support piégé peut citer le
    /// même enregistrement dans chaque fichier.
    /// </summary>
    public bool TryReadExtension(ulong reference, long owner, ReadOnlySpan<byte> ownerRecord, Span<byte> record) =>
        _extensionBudget-- > 0
        && TryReadRecord(IndexOf(reference), record)
        && Matches(record, reference)
        && IndexOf(BaseReference(record)) == owner
        && IsInUse(record) == IsInUse(ownerRecord)
        && Matches(ownerRecord, BaseReference(record));

    /// <summary>Lit plusieurs enregistrements d'un coup, sans les vérifier.</summary>
    /// <exception cref="IOException">Secteur illisible.</exception>
    public bool TryReadRecords(long first, Span<byte> records) => _mft.TryRead(_source, first * RecordSize, records);

    /// <summary>
    /// Les deux derniers octets de chaque secteur sont remplacés par une marque ; les vrais sont rangés à part.
    /// Une marque différente signale un enregistrement à moitié écrit, ou inventé.
    /// </summary>
    public static bool TryApplyFixups(Span<byte> record)
    {
        const int stride = 512;
        if (!record.StartsWith("FILE"u8))
        {
            return false;
        }

        int offset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (count != (record.Length / stride) + 1 || offset < 0x28 || offset + (count * 2) > stride - 2)
        {
            return false;
        }

        var mark = BinaryPrimitives.ReadUInt16LittleEndian(record[offset..]);
        for (var i = 1; i < count; i++)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[((i * stride) - 2)..]) != mark)
            {
                return false;
            }
        }

        for (var i = 1; i < count; i++)
        {
            record.Slice(offset + (i * 2), 2).CopyTo(record[((i * stride) - 2)..]);
        }

        return true;
    }

    /// <summary>La partie utile d'un enregistrement et la place de son premier attribut.</summary>
    public static ReadOnlySpan<byte> Attributes(ReadOnlySpan<byte> record, out int position)
    {
        position = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        var used = BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]);
        return used <= record.Length ? record[..(int)used] : [];
    }

    /// <summary>L'emplacement d'un attribut rangé hors de l'enregistrement ; <c>null</c> si une valeur est impossible.</summary>
    public NtfsPiece? ReadPiece(ReadOnlySpan<byte> record, NtfsAttribute attribute)
    {
        var span = record.Slice(attribute.Offset, attribute.Length);
        var first = BinaryPrimitives.ReadInt64LittleEndian(span[0x10..]);
        var last = BinaryPrimitives.ReadInt64LittleEndian(span[0x18..]);
        int runs = BinaryPrimitives.ReadUInt16LittleEndian(span[0x20..]);
        if (first < 0 || first > ClusterCount || last < first - 1 || last >= ClusterCount || runs > span.Length)
        {
            return null;
        }

        var expected = last - first + 1;
        return DecodeRuns(span[runs..], expected) is { } clusters ? new NtfsPiece(first, expected, clusters) : null;
    }

    /// <summary>
    /// Assemble les parties dans l'ordre. <paramref name="written"/> : au-delà, NTFS rend des zéros, car ces
    /// clusters gardent l'ancien contenu d'un autre fichier.
    /// </summary>
    /// <param name="complete">Faux si une partie manque : elle est remplacée par un trou.</param>
    public List<Extent>? ToExtents(List<NtfsPiece> pieces, long size, long written, out bool complete)
    {
        complete = true;
        var extents = new List<Extent>();
        long vcn = 0;
        foreach (var piece in pieces.OrderBy(p => p.FirstVcn))
        {
            if (piece.FirstVcn < vcn)
            {
                return null;
            }

            if (piece.FirstVcn > vcn)
            {
                complete = false;
                Add(vcn, -1, piece.FirstVcn - vcn);
            }

            vcn = piece.FirstVcn;
            foreach (var (lcn, count) in piece.Clusters)
            {
                Add(vcn, lcn, count);
                vcn += count;
            }
        }

        if (vcn * ClusterSize < size)
        {
            complete = false;
            Append(-1, size - (vcn * ClusterSize));
        }

        return extents;

        void Add(long at, long lcn, long count)
        {
            var start = at * ClusterSize;
            var length = Math.Min(count * ClusterSize, size - start);
            var valid = lcn < 0 ? 0 : Math.Clamp(written - start, 0, Math.Max(0, length));
            Append(lcn * ClusterSize, valid);
            Append(-1, length - valid);
        }

        void Append(long offset, long length)
        {
            if (length <= 0)
            {
                return;
            }

            if (extents.Count > 0 && extents[^1] is var previous && (offset < 0 ? previous.Offset < 0 : previous.Offset >= 0 && previous.Offset + previous.Length == offset))
            {
                extents[^1] = previous with { Length = previous.Length + length };
            }
            else
            {
                extents.Add(new Extent(offset, length));
            }
        }
    }

    /// <summary>Contenu de $ATTRIBUTE_LIST : où sont rangés les attributs qui ne tiennent pas dans l'enregistrement.</summary>
    public byte[]? ReadList(ReadOnlySpan<byte> record, NtfsAttribute attribute)
    {
        if (!attribute.NonResident)
        {
            return attribute.TryValue(record, out var value) ? value.ToArray() : null;
        }

        var size = BinaryPrimitives.ReadInt64LittleEndian(record[(attribute.Offset + 0x30)..]);
        if (size is <= 0 or > MaxListBytes || (_listBudget -= Math.Max(size, ClusterSize)) < 0 || ReadPiece(record, attribute) is not { } piece || ToExtents([piece], size, size, out _) is not { } extents)
        {
            return null;
        }

        var content = new byte[size];
        try
        {
            return new ExtentMap(extents, size).TryRead(_source, 0, content) ? content : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Une entrée de $ATTRIBUTE_LIST ; la position avance toujours, ou la lecture s'arrête.</summary>
    public static bool TryNextEntry(ReadOnlySpan<byte> list, ref int position, out (uint Type, bool Named, long FirstVcn, ulong Reference) entry)
    {
        const int header = 0x1A;
        entry = default;
        if (position > list.Length - header)
        {
            return false;
        }

        var span = list[position..];
        int length = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
        if (length < header || length > span.Length)
        {
            return false;
        }

        entry = (BinaryPrimitives.ReadUInt32LittleEndian(span), span[6] != 0, BinaryPrimitives.ReadInt64LittleEndian(span[8..]), BinaryPrimitives.ReadUInt64LittleEndian(span[0x10..]));
        position += length;
        return true;
    }

    /// <summary>
    /// La référence désigne-t-elle bien cet enregistrement ? Le numéro de séquence augmente quand un enregistrement
    /// est libéré : réutilisé depuis, il ne correspond plus.
    /// </summary>
    public static bool Matches(ushort sequence, bool inUse, ulong reference)
    {
        var expected = (ushort)(reference >> 48);
        var next = expected == ushort.MaxValue ? (ushort)1 : (ushort)(expected + 1);
        return sequence == expected || (!inUse && sequence == next);
    }

    public static long IndexOf(ulong reference) => (long)(reference & 0xFFFF_FFFF_FFFF);

    public static bool IsInUse(ReadOnlySpan<byte> record) => (record[0x16] & 1) != 0;

    public static bool IsDirectory(ReadOnlySpan<byte> record) => (record[0x16] & 2) != 0;

    public static ulong BaseReference(ReadOnlySpan<byte> record) => BinaryPrimitives.ReadUInt64LittleEndian(record[0x20..]);

    /// <summary>
    /// Clusters réutilisés depuis par un autre fichier ; <c>null</c> si $Bitmap ne peut pas répondre. Le travail total
    /// est borné : des milliers de faux fichiers occupant chacun tout le support ne bloquent pas la recherche.
    /// </summary>
    public long? CountUsed(IReadOnlyList<Extent> extents)
    {
        long used = 0;
        foreach (var extent in extents.Where(e => e.Offset >= 0))
        {
            var first = extent.Offset / ClusterSize;
            var end = (extent.Offset + extent.Length + ClusterSize - 1) / ClusterSize;
            _bitmapBudget -= end - first;
            if (_bitmap is null || _bitmapBudget < 0)
            {
                return null;
            }

            while (first < end)
            {
                var number = first / (BitmapPage * 8);
                if (ReadBitmapPage(number) is not { } page)
                {
                    return null;
                }

                var start = (int)(first % (BitmapPage * 8));
                var count = (int)Math.Min(end - first, (BitmapPage * 8) - start);
                used += CountBits(page, start, count);
                first += count;
            }
        }

        return used;
    }

    /// <summary>Lit une partie de $Bitmap, un bit par cluster ; <c>false</c> si elle est illisible.</summary>
    public bool TryReadBitmap(long offset, Span<byte> bits)
    {
        try
        {
            return _bitmap is not null && _bitmap.TryRead(_source, offset, bits);
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static long CountBits(ReadOnlySpan<byte> bits, int start, int count)
    {
        long total = 0;
        for (; count > 0 && start % 64 != 0; start++, count--)
        {
            total += (bits[start / 8] >> (start % 8)) & 1;
        }

        for (; count >= 64; start += 64, count -= 64)
        {
            total += BitOperations.PopCount(BinaryPrimitives.ReadUInt64LittleEndian(bits[(start / 8)..]));
        }

        for (; count > 0; start++, count--)
        {
            total += (bits[start / 8] >> (start % 8)) & 1;
        }

        return total;
    }

    private static bool Matches(ReadOnlySpan<byte> record, ulong reference) =>
        Matches(BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]), IsInUse(record), reference);

    private static bool HasBootMark(ReadOnlySpan<byte> sector) => sector[510] == 0x55 && sector[511] == 0xAA;

    private static bool TryReadSector(IVolumeSource source, long offset, Span<byte> sector)
    {
        try
        {
            if (offset >= 0 && source.Read(offset, sector) == sector.Length)
            {
                return true;
            }
        }
        catch (IOException)
        {
        }

        sector.Clear();
        return false;
    }

    private static NtfsVolume? Parse(IVolumeSource source, ReadOnlySpan<byte> boot)
    {
        // Comme Windows, sans exiger la marque de fin 55 AA : les valeurs et la table des fichiers sont vérifiées ensuite.
        if (!boot[3..].StartsWith("NTFS    "u8))
        {
            return null;
        }

        int sector = BinaryPrimitives.ReadUInt16LittleEndian(boot[0x0B..]);
        if (sector is not (512 or 1024 or 2048 or 4096))
        {
            return null;
        }

        // Au-delà de 128 secteurs, l'octet est l'opposé d'une puissance de 2.
        int raw = boot[0x0D];
        var sectorsPerCluster = raw <= 128 ? raw : raw >= 256 - 12 ? 1 << (256 - raw) : 0;
        var clusterSize = (long)sector * sectorsPerCluster;
        if (sectorsPerCluster == 0 || !int.IsPow2(sectorsPerCluster) || clusterSize > 2 * 1024 * 1024)
        {
            return null;
        }

        int rawRecord = (sbyte)boot[0x40];
        var recordSize = rawRecord > 0 ? rawRecord * clusterSize : rawRecord is <= -9 and >= -12 ? 1L << -rawRecord : 0;
        if (recordSize is not (1024 or 2048 or 4096))
        {
            return null;
        }

        var sectors = BinaryPrimitives.ReadInt64LittleEndian(boot[0x28..]);
        var clusterCount = Math.Min(sectors / sectorsPerCluster, source.Length / clusterSize);
        var mft = BinaryPrimitives.ReadInt64LittleEndian(boot[0x30..]);
        var mirror = BinaryPrimitives.ReadInt64LittleEndian(boot[0x38..]);
        return clusterCount > 0 ? new NtfsVolume(source, clusterSize, clusterCount, (int)recordSize, mft, mirror) : null;
    }

    private bool TryLoadMft(int maxFragments, CancellationToken cancellationToken)
    {
        var record = new byte[RecordSize];
        foreach (var cluster in (ReadOnlySpan<long>)[_mftCluster, _mirrorCluster])
        {
            if (cluster <= 0 || cluster >= ClusterCount)
            {
                continue;
            }

            try
            {
                if (_source.Read(cluster * ClusterSize, record) == RecordSize && TryApplyFixups(record) && TryLoadMft(record, maxFragments, cancellationToken))
                {
                    LoadBitmap();
                    return true;
                }
            }
            catch (IOException)
            {
                // La copie des premiers enregistrements est essayée ensuite.
            }
        }

        return false;
    }

    /// <summary>La table des fichiers décrit elle-même ses morceaux : on lit la suite avec ce qui est déjà connu.</summary>
    private bool TryLoadMft(ReadOnlySpan<byte> record, int maxFragments, CancellationToken cancellationToken)
    {
        var attributes = Attributes(record, out var position);
        byte[]? list = null;
        long total = 0;
        RecordCount = 0;
        while (NtfsAttribute.TryNext(attributes, ref position, out var attribute))
        {
            if (attribute.Type == NtfsAttribute.List)
            {
                list = ReadList(attributes, attribute);
            }
            else if (attribute is { Type: NtfsAttribute.Data, Named: false, NonResident: true } && total == 0)
            {
                _mft = new ExtentMap([], BinaryPrimitives.ReadInt64LittleEndian(attributes[(attribute.Offset + 0x30)..]));
                TryAppend(ReadPiece(attributes, attribute));
            }
        }

        if (list is not null && RecordCount > 0)
        {
            var extension = new byte[RecordSize];
            var entryPosition = 0;
            while (TryNextEntry(list, ref entryPosition, out var entry))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is { Type: NtfsAttribute.Data, Named: false } && entry.FirstVcn == total)
                {
                    if (!TryReadRecord(IndexOf(entry.Reference), extension) || IndexOf(BaseReference(extension)) != MftIndex)
                    {
                        break;
                    }

                    var inside = Attributes(extension, out var insidePosition);
                    while (NtfsAttribute.TryNext(inside, ref insidePosition, out var attribute))
                    {
                        if (attribute is { Type: NtfsAttribute.Data, Named: false, NonResident: true } && TryAppend(ReadPiece(inside, attribute)))
                        {
                            break;
                        }
                    }
                }
            }
        }

        return RecordCount > 0;

        // Les morceaux ne dépassent jamais, ensemble, la taille du volume : la table est lue une seule fois au plus.
        bool TryAppend(NtfsPiece? piece)
        {
            if (piece is null || piece.Count == 0 || piece.FirstVcn != total || piece.Count > ClusterCount - total || piece.Clusters.Any(c => c.Lcn < 0)
                || piece.Clusters.Count > maxFragments - _mft.Count)
            {
                return false;
            }

            foreach (var (lcn, count) in piece.Clusters)
            {
                _mft.Append(new Extent(lcn * ClusterSize, count * ClusterSize));
            }

            total += piece.Count;
            RecordCount = _mft.Length / RecordSize;
            return true;
        }
    }

    private void LoadBitmap()
    {
        // Un enregistrement supplémentaire n'appartient qu'à un fichier, et la table est lue deux fois ; $Bitmap est relue au plus 64 fois en entier.
        _extensionBudget = RecordCount * 2;
        _bitmapBudget = ClusterCount * 64;
        _listBudget = Math.Max(16L * 1024 * 1024, RecordCount * 1024);
        var record = new byte[RecordSize];
        var content = new NtfsContent(this);
        if (TryReadRecord(BitmapIndex, record) && IsInUse(record) && content.TryCollect(BitmapIndex, record) && content.Size >= (ClusterCount + 7) / 8
            && ToExtents(content.Pieces, content.Size, content.Written, out var complete) is { } extents && complete)
        {
            _bitmap = new ExtentMap(extents, content.Size);
        }
    }

    private byte[]? ReadBitmapPage(long number)
    {
        if (_bitmapPages.TryGetValue(number, out var page))
        {
            return page;
        }

        if (_bitmapPages.Count >= MaxBitmapPages)
        {
            _bitmapPages.Clear();
        }

        var start = number * BitmapPage;
        page = new byte[BitmapPage];
        try
        {
            var length = (int)Math.Clamp(_bitmap!.Length - start, 0, BitmapPage);
            if (length == 0 || !_bitmap.TryRead(_source, start, page.AsSpan(0, length)))
            {
                page = null;
            }
        }
        catch (IOException)
        {
            page = null;
        }

        return _bitmapPages[number] = page;
    }

    private List<(long Lcn, long Count)>? DecodeRuns(ReadOnlySpan<byte> runs, long expected)
    {
        var clusters = new List<(long, long)>();
        long lcn = 0;
        while (!runs.IsEmpty && runs[0] != 0)
        {
            var countSize = runs[0] & 0xF;
            var offsetSize = runs[0] >> 4;
            if (countSize is 0 or > 8 || offsetSize > 8 || 1 + countSize + offsetSize > runs.Length)
            {
                return null;
            }

            var count = ReadSigned(runs.Slice(1, countSize));
            if (count <= 0 || count > expected)
            {
                return null;
            }

            if (offsetSize == 0)
            {
                clusters.Add((-1, count));
            }
            else
            {
                // Le décalage est relatif au morceau précédent ; ClusterCount est assez petit pour que la somme ne déborde pas.
                var delta = ReadSigned(runs.Slice(1 + countSize, offsetSize));
                if (delta < -ClusterCount || delta > ClusterCount || lcn + delta < 0 || lcn + delta > ClusterCount - count)
                {
                    return null;
                }

                lcn += delta;
                clusters.Add((lcn, count));
            }

            expected -= count;
            runs = runs[(1 + countSize + offsetSize)..];
        }

        return expected == 0 ? clusters : null;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        long value = (sbyte)bytes[^1];
        for (var i = bytes.Length - 2; i >= 0; i--)
        {
            value = (value << 8) | bytes[i];
        }

        return value;
    }
}
