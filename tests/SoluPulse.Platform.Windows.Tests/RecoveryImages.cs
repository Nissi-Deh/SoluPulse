using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Support en mémoire, avec des secteurs illisibles au besoin.</summary>
internal sealed class MemoryVolume(byte[] data, params long[] badSectors) : IVolumeSource
{
    public long Length => data.Length;

    public long BytesRead { get; private set; }

    public int Read(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var count = (int)Math.Min(buffer.Length, Math.Max(0, Length - offset));
        foreach (var bad in badSectors)
        {
            if (offset < (bad + 1) * 512 && offset + count > bad * 512)
            {
                throw new IOException("Secteur illisible.");
            }
        }

        BytesRead += count;
        data.AsSpan((int)Math.Min(offset, Length), count).CopyTo(buffer);
        return count;
    }

    public void Dispose()
    {
    }
}

/// <summary>Avancement retenu tel quel, pour vérifier qu'il reste entre 0 et 1 sans reculer.</summary>
internal sealed class ProgressLog : IProgress<double>
{
    public List<double> Values { get; } = [];

    public void Report(double value) => Values.Add(value);
}

internal static class RecoveryRun
{
    public static List<DeletedFile> Scan(IDeletedFileScanner scanner, IVolumeSource volume)
    {
        var files = new List<DeletedFile>();
        var progress = new ProgressLog();
        scanner.Scan(volume, f => { files.Add(f); return true; }, progress, CancellationToken.None);

        Assert.Equal(1, progress.Values[^1]);
        Assert.All(progress.Values, v => Assert.InRange(v, 0, 1));
        Assert.Equal(progress.Values.Order(), progress.Values);
        foreach (var file in files)
        {
            CheckIsSafe(file, volume.Length, scanner is not NtfsScanner);
        }

        return files;
    }

    /// <summary>Ce que tout fichier rendu doit respecter, quel que soit le contenu du support.</summary>
    private static void CheckIsSafe(DeletedFile file, long length, bool cleanNames)
    {
        Assert.True(file.Size > 0);
        if (cleanNames)
        {
            // Les noms NTFS sont nettoyés plus tard, par le service.
            Assert.DoesNotContain(file.Name, c => c is '\\' or '/' or ':' || char.IsControl(c));
            Assert.All((file.Folder.Length == 0 ? [] : file.Folder.Split('\\')).Append(file.Name), part => Assert.True(part.Trim('.').Length > 0));
        }

        if (file.Resident is not null)
        {
            Assert.Equal(file.Size, file.Resident.Length);
        }
        else if (file.Extents.Count > 0)
        {
            Assert.Equal(file.Size, file.Extents.Sum(e => e.Length));
        }
        else
        {
            Assert.Equal(RecoveryChance.Perdu, file.Chance);
        }

        Assert.All(file.Extents, e => Assert.True(e.Length > 0 && (e.Offset == -1 || (e.Offset >= 0 && e.Offset <= length - e.Length))));
    }

    public static byte[] Content(DeletedFile file, byte[] image)
    {
        var content = new List<byte>();
        foreach (var extent in file.Extents)
        {
            content.AddRange(extent.Offset < 0 ? new byte[extent.Length] : image.AsSpan((int)extent.Offset, (int)extent.Length).ToArray());
        }

        return [.. content];
    }
}

/// <summary>Volume FAT fabriqué octet par octet.</summary>
internal sealed class FatImage
{
    private const int Reserved = 32;
    private const int RootEntries = 512;

    private readonly int _bits;
    private readonly int _tableSectors;
    private readonly Dictionary<uint, int> _used = [];

    public FatImage(int bits, int clusters, int sectorsPerCluster = 1)
    {
        _bits = bits;
        ClusterSize = sectorsPerCluster * 512;
        _tableSectors = ((((clusters + 2) * bits) + 7) / 8 + 511) / 512;
        DataOffset = ((Reserved + (2 * _tableSectors)) * 512) + (bits == 32 ? 0 : RootEntries * 32);
        Bytes = new byte[DataOffset + (clusters * ClusterSize)];
        var boot = Bytes.AsSpan();
        boot[0] = 0xEB;
        boot[1] = 0x58;
        boot[2] = 0x90;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], 512);
        boot[13] = (byte)sectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], Reserved);
        boot[16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[17..], (ushort)(bits == 32 ? 0 : RootEntries));
        boot[21] = 0xF8;
        BinaryPrimitives.WriteUInt32LittleEndian(boot[32..], (uint)(Bytes.Length / 512));
        if (bits == 32)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(boot[36..], (uint)_tableSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[44..], 2);
            Link(2, 0x0FFFFFFF);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(boot[22..], (ushort)_tableSectors);
        }

        boot[510] = 0x55;
        boot[511] = 0xAA;
    }

    public byte[] Bytes { get; }

    public int ClusterSize { get; }

    public int DataOffset { get; }

    public static int TableOffset => Reserved * 512;

    public uint Root => _bits == 32 ? 2u : 0;

    public int Offset(uint cluster) => cluster == 0 ? DataOffset - (RootEntries * 32) : DataOffset + (int)((cluster - 2) * ClusterSize);

    public void Link(uint cluster, uint value)
    {
        for (var copy = 0; copy < 2; copy++)
        {
            var table = Bytes.AsSpan(TableOffset + (copy * _tableSectors * 512));
            if (_bits == 32)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(table[(int)(cluster * 4)..], value);
            }
            else if (_bits == 16)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(table[(int)(cluster * 2)..], (ushort)value);
            }
            else
            {
                var at = table[(int)(cluster + (cluster / 2))..];
                int pair = BinaryPrimitives.ReadUInt16LittleEndian(at);
                pair = (cluster & 1) != 0 ? (pair & 0x000F) | ((int)(value & 0xFFF) << 4) : (pair & 0xF000) | (int)(value & 0xFFF);
                BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)pair);
            }
        }
    }

    /// <summary>Écrit un contenu dans ces clusters ; chaînés si le fichier existe encore.</summary>
    public void Write(byte[] content, bool live, params uint[] clusters)
    {
        for (var i = 0; i < clusters.Length; i++)
        {
            var part = content.AsSpan(Math.Min(content.Length, i * ClusterSize));
            part[..Math.Min(part.Length, ClusterSize)].CopyTo(Bytes.AsSpan(Offset(clusters[i])));
            if (live)
            {
                Link(clusters[i], i + 1 < clusters.Length ? clusters[i + 1] : 0x0FFFFFFF);
            }
        }
    }

    public void MakeDirectory(uint cluster, uint parent, bool live)
    {
        Entry(cluster, ".          ", 0x10, cluster, 0, false);
        Entry(cluster, "..         ", 0x10, parent == Root ? 0 : parent, 0, false);
        if (live)
        {
            Link(cluster, 0x0FFFFFFF);
        }
    }

    public void Add(uint directory, string shortName, uint first, int size, bool deleted, string? longName = null, byte attributes = 0x20, bool highLost = false)
    {
        var raw = Encoding.Latin1.GetBytes(shortName);
        if (longName is not null)
        {
            byte sum = 0;
            foreach (var b in raw)
            {
                sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
            }

            var pieces = (longName.Length + 12) / 13;
            for (var p = pieces; p > 0; p--)
            {
                var entry = Next(directory);
                entry.Fill(0xFF);
                entry[0] = deleted ? (byte)0xE5 : (byte)(p | (p == pieces ? 0x40 : 0));
                entry[11] = 0x0F;
                entry[12] = 0;
                entry[13] = sum;
                entry[26] = entry[27] = 0;
                for (var i = 0; i < 13; i++)
                {
                    var index = ((p - 1) * 13) + i;
                    var at = i < 5 ? 1 + (i * 2) : i < 11 ? 14 + ((i - 5) * 2) : 28 + ((i - 11) * 2);
                    if (index <= longName.Length)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(entry[at..], index == longName.Length ? (ushort)0 : longName[index]);
                    }
                }
            }
        }

        Entry(directory, shortName, attributes, highLost ? first & 0xFFFF : first, size, deleted);
    }

    private void Entry(uint directory, string shortName, byte attributes, uint first, int size, bool deleted)
    {
        var entry = Next(directory);
        Encoding.Latin1.GetBytes(shortName, entry);
        entry[0] = deleted ? (byte)0xE5 : entry[0];
        entry[11] = attributes;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], (ushort)(first >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry[22..], (14 << 11) | (30 << 5) | 5);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], (46 << 9) | (12 << 5) | 23);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)first);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], (uint)size);
    }

    private Span<byte> Next(uint directory)
    {
        var slot = _used.GetValueOrDefault(directory);
        _used[directory] = slot + 1;
        return Bytes.AsSpan(Offset(directory) + (slot * 32), 32);
    }
}

/// <summary>Volume exFAT fabriqué octet par octet : table d'occupation au cluster 2, racine au cluster 3.</summary>
internal sealed class ExFatImage
{
    public const uint Root = 3;

    private const int TableOffset = 128 * 512;

    private readonly Dictionary<uint, int> _used = [];

    public ExFatImage(int clusters = 2000)
    {
        var tableSectors = (((clusters + 2) * 4) + 511) / 512;
        DataOffset = TableOffset + (tableSectors * 512);
        Bytes = new byte[DataOffset + (clusters * ClusterSize)];
        var boot = Bytes.AsSpan();
        boot[0] = 0xEB;
        "EXFAT   "u8.CopyTo(boot[3..]);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[80..], TableOffset / 512);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[84..], (uint)tableSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[88..], (uint)(DataOffset / 512));
        BinaryPrimitives.WriteUInt32LittleEndian(boot[92..], (uint)clusters);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[96..], Root);
        boot[108] = 9;
        boot[109] = 1;
        boot[110] = 1;
        boot[510] = 0x55;
        boot[511] = 0xAA;

        var bitmap = Next(Root);
        bitmap[0] = 0x81;
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap[20..], 2);
        BinaryPrimitives.WriteUInt64LittleEndian(bitmap[24..], (ulong)((clusters + 7) / 8));
        Link(2, uint.MaxValue);
        Link(Root, uint.MaxValue);
        Use(2, Root);
    }

    public static int ClusterSize => 1024;

    public byte[] Bytes { get; }

    public int DataOffset { get; }

    public int Offset(uint cluster) => DataOffset + (int)((cluster - 2) * ClusterSize);

    public void Link(uint cluster, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(TableOffset + (int)(cluster * 4)), value);

    public void Use(params uint[] clusters)
    {
        foreach (var cluster in clusters)
        {
            Bytes[Offset(2) + ((cluster - 2) / 8)] |= (byte)(1 << (int)((cluster - 2) % 8));
        }
    }

    public void Write(byte[] content, bool chain, params uint[] clusters)
    {
        for (var i = 0; i < clusters.Length; i++)
        {
            var part = content.AsSpan(Math.Min(content.Length, i * ClusterSize));
            part[..Math.Min(part.Length, ClusterSize)].CopyTo(Bytes.AsSpan(Offset(clusters[i])));
            if (chain)
            {
                Link(clusters[i], i + 1 < clusters.Length ? clusters[i + 1] : uint.MaxValue);
            }
        }
    }

    public void Add(uint directory, string name, uint first, ulong size, bool deleted, bool contiguous, bool isDirectory = false, ulong? valid = null, bool wrongChecksum = false)
    {
        var names = (name.Length + 14) / 15;
        var set = new byte[(2 + names) * 32];
        set[0] = 0x85;
        set[1] = (byte)(1 + names);
        set[4] = (byte)(isDirectory ? 0x10 : 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(12), (14 << 11) | (30 << 5) | 5);
        BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(14), (46 << 9) | (12 << 5) | 23);
        set[21] = 100;
        set[23] = 0x80 | 4;
        set[32] = 0xC0;
        set[33] = (byte)(contiguous ? 3 : 1);
        set[35] = (byte)name.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(set.AsSpan(40), valid ?? size);
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(52), first);
        BinaryPrimitives.WriteUInt64LittleEndian(set.AsSpan(56), size);
        for (var i = 0; i < name.Length; i++)
        {
            set[64 + (i / 15 * 32)] = 0xC1;
            BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(66 + (i / 15 * 32) + (i % 15 * 2)), name[i]);
        }

        ushort sum = 0;
        for (var i = 0; i < set.Length; i++)
        {
            sum = i is 2 or 3 ? sum : (ushort)(((sum & 1) << 15) + (sum >> 1) + set[i]);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(set.AsSpan(2), (ushort)(wrongChecksum ? sum + 1 : sum));
        for (var i = 0; i < set.Length; i += 32)
        {
            set[i] &= (byte)(deleted ? 0x7F : 0xFF);
            set.AsSpan(i, 32).CopyTo(Next(directory));
        }
    }

    private Span<byte> Next(uint directory)
    {
        var slot = _used.GetValueOrDefault(directory);
        _used[directory] = slot + 1;
        return Bytes.AsSpan(Offset(directory) + (slot * 32), 32);
    }
}

/// <summary>Petits fichiers valables, fabriqués par les tests.</summary>
internal static class SampleFiles
{
    public static byte[] Noise(int length, int seed)
    {
        var noise = new byte[length];
#pragma warning disable CA5394 // Données d'essai reproductibles.
        new Random(seed).NextBytes(noise);
#pragma warning restore CA5394
        return noise;
    }

    public static byte[] Jpeg(int dataLength, int seed)
    {
        var jpeg = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16 };
        jpeg.AddRange("JFIF\0"u8);
        jpeg.AddRange([1, 1, 0, 0, 1, 0, 1, 0, 0]);
        // Vignette dans l'en-tête : sa propre fin ne doit pas être prise pour celle de la photo.
        jpeg.AddRange([0xFF, 0xE1, 0, 12, 0xFF, 0xD8, 0xFF, 0xDB, 1, 2, 3, 4, 0xFF, 0xD9]);
        jpeg.AddRange([0xFF, 0xDB, 0, 67, 0, .. Enumerable.Repeat((byte)16, 64)]);
        jpeg.AddRange([0xFF, 0xC0, 0, 17, 8, 0, 100, 0, 100, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        jpeg.AddRange([0xFF, 0xDA, 0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0]);
        foreach (var b in Noise(dataLength, seed))
        {
            jpeg.Add(b);
            if (b == 0xFF)
            {
                jpeg.Add((byte)(jpeg.Count % 3 == 0 ? 0xD0 : 0));
            }
        }

        jpeg.AddRange([0xFF, 0xD9]);
        return [.. jpeg];
    }

    /// <summary>PDF avec une mise à jour ajoutée à la fin, donc deux « %%EOF ».</summary>
    public static byte[] Pdf(int streamLength, int seed)
    {
        using var pdf = new MemoryStream();
        void Text(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        Text($"%PDF-1.7\n1 0 obj\n<< /Length {streamLength} >>\nstream\n");
        pdf.Write(Noise(streamLength, seed));
        Text("\nendstream\nendobj\n");
        for (var update = 0; update < 2; update++)
        {
            Text($"{update + 2} 0 obj\n<< /Type /Catalog >>\nendobj\n");
            var xref = pdf.Position;
            Text($"xref\n0 1\n0000000000 65535 f \ntrailer\n<< /Size 3 >>\nstartxref\n{xref}\n%%EOF\n");
        }

        return pdf.ToArray();
    }

    public static byte[] Zip(bool streamed, params (string Name, byte[] Content)[] entries)
    {
        using var memory = new MemoryStream();
        using (var target = streamed ? new ForwardOnlyStream(memory) : (Stream)memory)
        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name, name == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Fastest).Open();
                stream.Write(content);
            }

            zip.Dispose();
            return memory.ToArray();
        }
    }

    public static byte[] Docx(int seed, bool streamed = false) => Zip(
        streamed,
        ("[Content_Types].xml", "<Types/>"u8.ToArray()),
        ("word/document.xml", Encoding.UTF8.GetBytes("<w:document>" + string.Concat(Enumerable.Range(0, 500).Select(i => $"<w:t>été {i * seed}</w:t>")) + "</w:document>")),
        ("word/media/image1.jpg", Jpeg(20_000, seed)));

    public static byte[] Box(string type, params byte[][] parts)
    {
        var size = 8 + parts.Sum(p => p.Length);
        var box = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(box, size);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        return [.. box, .. parts.SelectMany(p => p)];
    }

    public static byte[] Riff(string form, params (string Id, byte[] Content)[] chunks)
    {
        var body = new List<byte>(Encoding.ASCII.GetBytes(form));
        foreach (var (id, content) in chunks)
        {
            body.AddRange(Encoding.ASCII.GetBytes(id));
            body.AddRange(BitConverter.GetBytes(content.Length));
            body.AddRange(content);
            if (content.Length % 2 != 0)
            {
                body.Add(0);
            }
        }

        return [.. "RIFF"u8, .. BitConverter.GetBytes(body.Count), .. body];
    }

    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
