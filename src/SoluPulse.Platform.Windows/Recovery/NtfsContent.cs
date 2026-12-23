using System.Buffers.Binary;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>Ce que la table des fichiers dit d'un fichier : nom, dossier parent, date et emplacement du contenu.</summary>
internal sealed class NtfsContent(NtfsVolume volume)
{
    private const int MaxExtensions = 1024;
    private const int MaxFragments = 100_000;
    private const uint WofReparseTag = 0x80000017;
    private const uint DeduplicationReparseTag = 0x80000013;

    private int _nameRank;
    private int _fragments;

    public string? Name { get; private set; }

    public ulong Parent { get; private set; }

    public DateTimeOffset? ModifiedAt { get; private set; }

    public long Size { get; private set; }

    /// <summary>Partie réellement écrite ; la suite se lit comme des zéros.</summary>
    public long Written { get; private set; }

    public byte[]? Resident { get; private set; }

    public List<NtfsPiece> Pieces { get; } = [];

    /// <summary>
    /// Contenu impossible à rendre : compressé, chiffré, rangé ailleurs, ou emplacement incohérent. Le fichier est
    /// montré comme perdu, plutôt que rendu avec des octets qui ne sont pas les siens.
    /// </summary>
    public bool Lost { get; private set; }

    /// <returns><c>false</c> si l'enregistrement n'a pas de contenu.</returns>
    public bool TryCollect(long index, ReadOnlySpan<byte> record)
    {
        var list = Collect(record);
        if (list is not null)
        {
            var extension = new byte[volume.RecordSize];
            var visited = new HashSet<long> { index };
            var position = 0;
            while (NtfsVolume.TryNextEntry(list, ref position, out var entry))
            {
                if (entry.Type is NtfsAttribute.FileName or NtfsAttribute.Data or NtfsAttribute.ReparsePoint && visited.Add(NtfsVolume.IndexOf(entry.Reference)))
                {
                    if (visited.Count > MaxExtensions)
                    {
                        Lost = true;
                        break;
                    }

                    if (volume.TryReadExtension(entry.Reference, index, record, extension))
                    {
                        Collect(extension);
                    }
                }
            }
        }

        return Size > 0;
    }

    /// <summary>Date d'un fichier NTFS ; <c>null</c> si elle est absente ou impossible.</summary>
    public static DateTimeOffset? ReadTime(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        return value > 0 && value <= DateTimeOffset.MaxValue.ToFileTime() ? DateTimeOffset.FromFileTime(value).ToUniversalTime() : null;
    }

    private byte[]? Collect(ReadOnlySpan<byte> record)
    {
        byte[]? list = null;
        var attributes = NtfsVolume.Attributes(record, out var position);
        while (NtfsAttribute.TryNext(attributes, ref position, out var attribute))
        {
            switch (attribute.Type)
            {
                case NtfsAttribute.StandardInformation when attribute.TryValue(attributes, out var value) && value.Length >= 0x10:
                    ModifiedAt = ReadTime(value[8..]) ?? ModifiedAt;
                    break;
                case NtfsAttribute.List:
                    list ??= volume.ReadList(attributes, attribute);
                    break;
                case NtfsAttribute.FileName when attribute.TryValue(attributes, out var value):
                    ReadName(value);
                    break;
                case NtfsAttribute.ReparsePoint when attribute.TryValue(attributes, out var value) && value.Length >= 4:
                    Lost |= BinaryPrimitives.ReadUInt32LittleEndian(value) is WofReparseTag or DeduplicationReparseTag;
                    break;
                case NtfsAttribute.Data when attribute.Named:
                    // Les autres flux sont ignorés ; celui-ci dit que Windows a compressé le fichier (CompactOS).
                    Lost |= attribute.Name(attributes).SequenceEqual("WofCompressedData");
                    break;
                case NtfsAttribute.Data:
                    ReadData(attributes, attribute);
                    break;
            }
        }

        return list;
    }

    private void ReadName(ReadOnlySpan<byte> value)
    {
        const int header = 0x42;
        if (value.Length < header || value[0x40] == 0 || header + (value[0x40] * 2) > value.Length)
        {
            return;
        }

        // Nom long de Windows d'abord, puis nom POSIX, puis nom court « PHOTO~1.JPG ».
        var rank = value[0x41] switch
        {
            1 or 3 => 3,
            0 => 2,
            2 => 1,
            _ => 0,
        };
        if (rank > _nameRank)
        {
            _nameRank = rank;
            Name = new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(value.Slice(header, value[0x40] * 2)));
            Parent = BinaryPrimitives.ReadUInt64LittleEndian(value);
            ModifiedAt ??= ReadTime(value[0x10..]);
        }
    }

    private void ReadData(ReadOnlySpan<byte> record, NtfsAttribute attribute)
    {
        if (!attribute.NonResident)
        {
            if (Resident is null && Pieces.Count == 0 && attribute.TryValue(record, out var value))
            {
                Resident = value.ToArray();
                Size = value.Length;
            }

            return;
        }

        var span = record.Slice(attribute.Offset, attribute.Length);
        var first = BinaryPrimitives.ReadInt64LittleEndian(span[0x10..]);
        if (first == 0)
        {
            Size = BinaryPrimitives.ReadInt64LittleEndian(span[0x30..]);
            Written = BinaryPrimitives.ReadInt64LittleEndian(span[0x38..]);
            if (Size < 0 || Size > volume.ClusterCount * volume.ClusterSize || Written < 0)
            {
                Size = Math.Max(0, Size);
                Lost = true;
            }
        }

        if (attribute.Encoded || Resident is not null || volume.ReadPiece(record, attribute) is not { } piece || (_fragments += piece.Clusters.Count) > MaxFragments)
        {
            Lost = true;
            return;
        }

        Pieces.Add(piece);
    }
}
