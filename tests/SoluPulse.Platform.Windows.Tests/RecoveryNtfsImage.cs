using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>
/// Fabrique un petit volume NTFS en mémoire : 8 Mo, clusters de 4 Ko, table des fichiers en deux morceaux. Seules les
/// structures lues par l'analyseur existent.
/// </summary>
internal sealed class NtfsImage
{
    public const int Cluster = 4096;
    public const int RecordSize = 1024;
    public const int Clusters = 2048;
    public const int RootIndex = 5;
    public const int FirstDataCluster = 200;

    private const int Records = 256;
    private const int BitmapCluster = 100;
    private const int MirrorCluster = 2;

    /// <summary>Deux morceaux de 32 clusters : un analyseur qui suppose la table d'un seul tenant échoue.</summary>
    private static readonly (long Lcn, long Count)[] MftRuns = [(4, 32), (120, 32)];

    public static readonly DateTimeOffset Modified = new(2026, 5, 4, 10, 30, 0, TimeSpan.Zero);

    public NtfsImage()
    {
        var boot = Data.AsSpan(0, 512);
        "NTFS    "u8.CopyTo(boot[3..]);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[0x0B..], 512);
        boot[0x0D] = Cluster / 512;
        BinaryPrimitives.WriteInt64LittleEndian(boot[0x28..], (long)Clusters * Cluster / 512);
        BinaryPrimitives.WriteInt64LittleEndian(boot[0x30..], MftRuns[0].Lcn);
        BinaryPrimitives.WriteInt64LittleEndian(boot[0x38..], MirrorCluster);
        boot[0x40] = unchecked((byte)-10);
        boot[510] = 0x55;
        boot[511] = 0xAA;

        var mft = Build(1, inUse: true, directory: false, 0, Content(MftRuns, Records * RecordSize));
        mft.CopyTo(Data, Offset(0));
        mft.CopyTo(Data, MirrorCluster * Cluster);
        Put(6, 6, inUse: true, directory: false, FileName(Reference(RootIndex, 5), "$Bitmap"), Content([(BitmapCluster, 1)], Clusters / 8));
        Folder(RootIndex, ".", Reference(RootIndex, 5), sequence: 5);
        Use(0, FirstDataCluster);
    }

    public byte[] Data { get; } = new byte[Clusters * Cluster];

    /// <summary>Un volume un peu plus grand que le système de fichiers, comme une vraie partition : la copie du premier secteur est à la fin.</summary>
    public byte[] WithBackupBoot()
    {
        var data = new byte[Data.Length + 512];
        Data.CopyTo(data, 0);
        Data.AsSpan(0, 512).CopyTo(data.AsSpan(Data.Length));
        return data;
    }

    public static ulong Reference(long index, ushort sequence) => (ulong)index | ((ulong)sequence << 48);

    public static long Offset(long index)
    {
        var position = index * RecordSize;
        var first = MftRuns[0].Count * Cluster;
        return position < first ? (MftRuns[0].Lcn * Cluster) + position : (MftRuns[1].Lcn * Cluster) + position - first;
    }

    /// <summary>Marque des clusters comme occupés par un fichier présent.</summary>
    public void Use(long first, long count)
    {
        for (var i = first; i < first + count; i++)
        {
            Data[(BitmapCluster * Cluster) + (i / 8)] |= (byte)(1 << (int)(i % 8));
        }
    }

    public byte[] Fill(long cluster, int length, int seed)
    {
        var content = Random(length, seed);
        content.CopyTo(Data, cluster * Cluster);
        return content;
    }

    public static byte[] Random(int length, int seed)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    public void Folder(long index, string name, ulong parent, ushort sequence, bool inUse = true) =>
        Put(index, sequence, inUse, directory: true, FileName(parent, name));

    /// <summary>Un fichier supprimé, avec sa date et son nom long.</summary>
    public void Deleted(long index, string name, ulong parent, params byte[][] attributes) =>
        Put(index, 2, inUse: false, directory: false, [StandardInformation(), FileName(parent, name), .. attributes]);

    public void Put(long index, ushort sequence, bool inUse, bool directory, params byte[][] attributes) =>
        PutExtension(index, sequence, inUse, directory, 0, attributes);

    public void PutExtension(long index, ushort sequence, bool inUse, bool directory, ulong baseReference, params byte[][] attributes) =>
        Build(sequence, inUse, directory, baseReference, attributes).CopyTo(Data, Offset(index));

    public static byte[] StandardInformation()
    {
        var value = new byte[0x30];
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(8), Modified.ToFileTime());
        return Resident(0x10, value);
    }

    public static byte[] FileName(ulong parent, string name, byte space = 1)
    {
        var value = new byte[0x42 + (name.Length * 2)];
        BinaryPrimitives.WriteUInt64LittleEndian(value, parent);
        value[0x40] = (byte)name.Length;
        value[0x41] = space;
        Encoding.Unicode.GetBytes(name).CopyTo(value, 0x42);
        return Resident(0x30, value);
    }

    public static byte[] Resident(uint type, byte[] value, string name = "")
    {
        var valueOffset = Align(0x18 + (name.Length * 2));
        var attribute = new byte[Align(valueOffset + value.Length)];
        Header(attribute, type, nonResident: false, name, 0x18, 0);
        BinaryPrimitives.WriteInt32LittleEndian(attribute.AsSpan(0x10), value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x14), (ushort)valueOffset);
        value.CopyTo(attribute, valueOffset);
        return attribute;
    }

    public static byte[] Content(byte[] content, string name = "") => Resident(0x80, content, name);

    /// <param name="runs">Numéro de cluster (-1 pour un trou) et nombre de clusters.</param>
    public static byte[] Content((long Lcn, long Count)[] runs, long size, long? written = null, ushort flags = 0, long firstVcn = 0, string name = "", uint type = 0x80)
    {
        var encoded = new List<byte>();
        long previous = 0;
        foreach (var (lcn, count) in runs)
        {
            encoded.Add(lcn < 0 ? (byte)0x04 : (byte)0x44);
            encoded.AddRange(BitConverter.GetBytes((int)count));
            if (lcn >= 0)
            {
                encoded.AddRange(BitConverter.GetBytes((int)(lcn - previous)));
                previous = lcn;
            }
        }

        encoded.Add(0);
        var runOffset = Align(0x40 + (name.Length * 2));
        var attribute = new byte[Align(runOffset + encoded.Count)];
        Header(attribute, type, nonResident: true, name, 0x40, flags);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x10), firstVcn);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x18), firstVcn + runs.Sum(r => r.Count) - 1);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x20), (ushort)runOffset);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x28), runs.Sum(r => r.Count) * Cluster);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x30), size);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x38), written ?? size);
        CollectionsMarshal.AsSpan(encoded).CopyTo(attribute.AsSpan(runOffset));
        return attribute;
    }

    public static byte[] ListEntry(uint type, long firstVcn, ulong reference)
    {
        var entry = new byte[0x20];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, type);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), (ushort)entry.Length);
        entry[7] = 0x1A;
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(8), firstVcn);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), reference);
        return entry;
    }

    private static byte[] Build(ushort sequence, bool inUse, bool directory, ulong baseReference, params byte[][] attributes)
    {
        const int firstAttribute = 0x38;
        var record = new byte[RecordSize];
        "FILE"u8.CopyTo(record);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x10), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x14), firstAttribute);
        record[0x16] = (byte)((inUse ? 1 : 0) | (directory ? 2 : 0));
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x20), baseReference);
        var position = firstAttribute;
        foreach (var attribute in attributes)
        {
            attribute.CopyTo(record, position);
            position += attribute.Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(position), 0xFFFFFFFF);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0x18), position + 8);

        // La marque 0x0101 remplace les deux derniers octets de chaque secteur ; les vrais vont dans l'en-tête.
        record[0x30] = record[0x31] = 1;
        for (var i = 1; i <= 2; i++)
        {
            var end = record.AsSpan((i * 512) - 2, 2);
            end.CopyTo(record.AsSpan(0x30 + (i * 2)));
            end.Fill(1);
        }

        return record;
    }

    private static void Header(byte[] attribute, uint type, bool nonResident, string name, int nameOffset, ushort flags)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, type);
        BinaryPrimitives.WriteInt32LittleEndian(attribute.AsSpan(4), attribute.Length);
        attribute[8] = nonResident ? (byte)1 : (byte)0;
        attribute[9] = (byte)name.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(10), (ushort)nameOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(12), flags);
        Encoding.Unicode.GetBytes(name).CopyTo(attribute, nameOffset);
    }

    private static int Align(int value) => (value + 7) / 8 * 8;
}
