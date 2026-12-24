using System.Buffers.Binary;
using System.Text;
using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class RecoverySignatureTests
{
    private static byte[] Around(int length, params (int Sector, byte[] Content)[] files)
    {
        var image = SampleFiles.Noise(length, 77);
        foreach (var (sector, content) in files)
        {
            content.CopyTo(image, sector * 512);
        }

        return image;
    }

    private static List<DeletedFile> Scan(byte[] image, params long[] badSectors)
    {
        using var volume = new MemoryVolume(image, badSectors);
        Assert.True(new SignatureScanner().Recognizes(volume, default));
        return RecoveryRun.Scan(new SignatureScanner(), volume);
    }

    [Fact]
    public void FilesAreCutOutOfRandomDataExactly()
    {
        byte[] jpeg = SampleFiles.Jpeg(300_000, 3), pdf = SampleFiles.Pdf(90_000, 4), docx = SampleFiles.Docx(5), streamed = SampleFiles.Docx(6, streamed: true);
        // Le premier passe la limite entre deux blocs de lecture (4 Mo).
        var image = Around(9_000_000, (8000, jpeg), (10_000, pdf), (12_000, docx), (14_001, streamed));

        var files = Scan(image);

        Assert.Equal(["Photo 0001.jpg", "Document 0002.pdf", "Document 0003.docx", "Document 0004.docx"], files.Select(f => f.Name));
        Assert.All(files, f => Assert.Equal(RecoveryChance.Bonne, f.Chance));
        Assert.All(files, f => Assert.Equal("", f.Folder));
        Assert.Equal(jpeg, RecoveryRun.Content(files[0], image));
        Assert.Equal(pdf, RecoveryRun.Content(files[1], image));
        Assert.Equal(docx, RecoveryRun.Content(files[2], image));
        Assert.Equal(streamed, RecoveryRun.Content(files[3], image));
    }

    public static TheoryData<string, byte[]> Formats()
    {
        var noise = SampleFiles.Noise(30_000, 9);
        byte[] png =
        [
            0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, .. new byte[13], 1, 2, 3, 4,
            0, 0, 0x75, 0x30, .. "IDAT"u8, .. noise, 5, 6, 7, 8, 0, 0, 0, 0, .. "IEND"u8, 0xAE, 0x42, 0x60, 0x82,
        ];
        byte[] gif = [.. "GIF89a"u8, 10, 0, 10, 0, 0x80, 0, 0, 1, 2, 3, 4, 5, 6, 0x21, 0xF9, 4, 0, 0, 0, 0, 0, 0x2C, 0, 0, 0, 0, 10, 0, 10, 0, 0, 2, 200, .. noise[..200], 3, 1, 2, 3, 0, 0x3B];
        var moov = SampleFiles.Box("moov", SampleFiles.Box("mvhd", new byte[100]), SampleFiles.Box("trak", noise[..300]));
        byte[] mp4 = [.. SampleFiles.Box("ftyp", "isom\0\0\0\u0001isom"u8.ToArray()), .. SampleFiles.Box("mdat", noise), .. moov];
        byte[] m4a = [.. SampleFiles.Box("ftyp", "M4A \0\0\0\u0001M4A "u8.ToArray()), .. moov, .. SampleFiles.Box("free", new byte[20]), .. SampleFiles.Box("mdat", noise)];
        byte[] mov = [.. SampleFiles.Box("ftyp", "qt  \0\0\0\u0001qt  "u8.ToArray()), .. SampleFiles.Box("wide"), .. SampleFiles.Box("mdat", noise), .. moov];
        byte[] heic = [.. SampleFiles.Box("ftyp", "heic\0\0\0\u0001mif1"u8.ToArray()), .. SampleFiles.Box("meta", new byte[4], SampleFiles.Box("hdlr", new byte[24])), .. SampleFiles.Box("mdat", noise)];
        var wav = SampleFiles.Riff("WAVE", ("fmt ", new byte[16]), ("data", noise[..2001]));
        var avi = SampleFiles.Riff("AVI ", ("LIST", [.. "hdrl"u8, .. new byte[60]]), ("LIST", [.. "movi"u8, .. noise]), ("idx1", new byte[32]));
        var odt = SampleFiles.Zip(false, ("mimetype", "application/vnd.oasis.opendocument.text"u8.ToArray()), ("content.xml", noise));
        var xlsx = SampleFiles.Zip(false, ("[Content_Types].xml", noise[..50]), ("xl/workbook.xml", noise));
        var pptx = SampleFiles.Zip(false, ("[Content_Types].xml", noise[..50]), ("ppt/presentation.xml", noise));
        var zip = SampleFiles.Zip(true, ("divers.bin", noise), ("vide.txt", []));
        return new TheoryData<string, byte[]>
        {
            { "Image 0001.png", png },
            { "Image 0001.gif", gif },
            { "Vidéo 0001.mp4", mp4 },
            { "Musique 0001.m4a", m4a },
            { "Vidéo 0001.mov", mov },
            { "Photo 0001.heic", heic },
            { "Musique 0001.wav", wav },
            { "Vidéo 0001.avi", avi },
            { "Document 0001.odt", odt },
            { "Classeur 0001.xlsx", xlsx },
            { "Présentation 0001.pptx", pptx },
            { "Archive 0001.zip", zip },
            { "Musique 0001.mp3", Mp3(noise) },
            { "Document 0001.doc", Doc(noise) },
            { "Archive 0001.7z", SevenZip(noise) },
            { "Archive 0001.rar", Rar4(noise) },
            { "Archive 0001.rar", Rar5(noise) },
        };
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void EachFormatGivesItsNameAndExactSize(string name, byte[] content)
    {
        var image = Around(200_000, (33, content));

        var file = Assert.Single(Scan(image));

        Assert.Equal(name, file.Name);
        Assert.Equal(name.StartsWith("Vidéo", StringComparison.Ordinal) ? RecoveryChance.Partielle : RecoveryChance.Bonne, file.Chance);
        Assert.Equal(content, RecoveryRun.Content(file, image));
        // Coupé par la fin du support : rien n'est inventé au-delà.
        Assert.All(Scan(image[..((33 * 512) + (content.Length / 2))]), f => Assert.NotEqual(RecoveryChance.Bonne, f.Chance));
    }

    [Fact]
    public void ACutPhotoIsOnlyPartial()
    {
        var jpeg = SampleFiles.Jpeg(60_000, 8);
        var image = Around(400_000, (10, jpeg));
        SampleFiles.Noise(50_000, 12).CopyTo(image, (10 * 512) + 40_960);

        var file = Assert.Single(Scan(image));

        Assert.Equal(RecoveryChance.Partielle, file.Chance);
        Assert.InRange(file.Size, 40_960, 45_000);
        Assert.Equal(jpeg[..40_960], RecoveryRun.Content(file, image)[..40_960]);
    }

    [Fact]
    public void IncoherentStructuresAreNotReported()
    {
        var lying = SampleFiles.Riff("WAVE", ("fmt ", new byte[16]), ("data", new byte[100]));
        BinaryPrimitives.WriteUInt32LittleEndian(lying.AsSpan(4), 0xFFFFFFF0);
        var image = Around(
            300_000,
            (10, [0xFF, 0xD8, 0xFF, 0xE0, 0, 16]),
            (20, "%PDF-1.4\n"u8.ToArray()),
            (30, "PK\u0003\u0004"u8.ToArray()),
            (40, lying),
            (50, SampleFiles.Box("ftyp", "isom\0\0\0\u0001"u8.ToArray())),
            (60, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4]),
            (70, "ID3\u0003\0\0\u007F\u007F\u007F\u007F"u8.ToArray()));

        Assert.Empty(Scan(image));
    }

    [Fact]
    public void AnUnreadableSectorIsSkipped()
    {
        byte[] first = SampleFiles.Jpeg(20_000, 1), second = SampleFiles.Jpeg(20_000, 2);
        var image = Around(6_000_000, (10, first), (100, second));

        // Le premier secteur du second fichier reste lisible, juste après la panne ; puis une panne au milieu du premier.
        Assert.Equal(first, RecoveryRun.Content(Scan(image, 99)[0], image));
        Assert.Equal(second, RecoveryRun.Content(Scan(image, 99)[1], image));
        var damaged = Scan(image, 20);
        Assert.Equal([RecoveryChance.Partielle, RecoveryChance.Bonne], damaged.Select(f => f.Chance));
        Assert.Equal(first.Length, damaged[0].Size);
    }

    /// <summary>Un faux début de photo à chaque secteur : le travail doit rester proportionnel à la taille du support.</summary>
    [Fact]
    public void AForgedImageCannotMultiplyTheWork()
    {
        var header = SampleFiles.Jpeg(0, 0)[..^2];
        var image = new byte[12 * 1024 * 1024];
        Array.Fill(image, (byte)1);
        for (var at = 0; at < image.Length; at += 512)
        {
            // Un commentaire à cheval sur le secteur suivant cache son en-tête : chaque photo semble continuer jusqu'au bout du support.
            header.CopyTo(image, at);
            var hidden = header.Length - 14;
            ((byte[])[0xFF, 0xFE, 0, (byte)(hidden + 2)]).CopyTo(image, at + 508);
        }

        var photo = SampleFiles.Jpeg(100_000, 11);
        SampleFiles.Noise(4 * 1024 * 1024, 13).CopyTo(image, 8 * 1024 * 1024);
        photo.CopyTo(image, (8 * 1024 * 1024) + 51_200);
        using var volume = new MemoryVolume(image);
        var files = RecoveryRun.Scan(new SignatureScanner(), volume);

        // Sans limite, chacun des 16 384 faux débuts ferait relire tout ce qui le suit. La vraie photo, dans le bloc suivant, est retrouvée.
        Assert.InRange(files.Count, 1, 20);
        Assert.Contains(files, f => f.Size == photo.Length && f.Chance == RecoveryChance.Bonne);
        Assert.InRange(volume.BytesRead, image.Length, image.Length * 12L);
    }

    private static byte[] Mp3(byte[] noise)
    {
        // MPEG 1 couche III, 128 kbit/s, 44,1 kHz : 417 octets par trame.
        var mp3 = new List<byte>([.. "ID3"u8, 3, 0, 0, 0, 0, 1, 0, .. new byte[128]]);
        for (var i = 0; i <= 40; i++)
        {
            byte[] frame = [0xFF, 0xFB, 0x90, 0, .. noise[(i * 400)..((i * 400) + 413)]];
            if (i == 0)
            {
                ((byte[])[.. "Xing"u8, 0, 0, 0, 1, 0, 0, 0, 40]).CopyTo(frame, 36);
            }

            mp3.AddRange(frame);
        }

        return [.. mp3];
    }

    private static byte[] Doc(byte[] noise)
    {
        // En-tête, table (secteur 0), répertoire (secteur 1), puis dix secteurs de contenu.
        var doc = new byte[512 * 13];
        ((byte[])[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]).CopyTo(doc, 0);
        (doc[24], doc[26], doc[28], doc[29], doc[30], doc[32]) = (0x3E, 3, 0xFE, 0xFF, 9, 6);
        doc[44] = 1;
        doc[48] = 1;
        doc.AsSpan(68, 4).Fill(0xFF);
        doc.AsSpan(76, 436).Fill(0xFF);
        doc.AsSpan(76, 4).Clear();
        doc.AsSpan(512, 512).Fill(0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(doc.AsSpan(512), 0xFFFFFFFD);
        BinaryPrimitives.WriteUInt32LittleEndian(doc.AsSpan(516), 0xFFFFFFFE);
        for (var i = 2; i < 12; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(doc.AsSpan(512 + (i * 4)), i == 11 ? 0xFFFFFFFE : (uint)i + 1);
        }

        var slot = 1024;
        foreach (var (name, type) in new[] { ("Root Entry", 5), ("WordDocument", 2) })
        {
            Encoding.Unicode.GetBytes(name, doc.AsSpan(slot));
            doc[slot + 64] = (byte)((name.Length + 1) * 2);
            doc[slot + 66] = (byte)type;
            slot += 128;
        }

        noise.AsSpan(0, 5120).CopyTo(doc.AsSpan(1536));
        return doc;
    }

    private static byte[] SevenZip(byte[] noise)
    {
        var start = new byte[20];
        BinaryPrimitives.WriteUInt64LittleEndian(start, 5000);
        BinaryPrimitives.WriteUInt64LittleEndian(start.AsSpan(8), 100);
        return [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, .. BitConverter.GetBytes(Crc(start)), .. start, .. noise[..5000], 1, .. noise[..99]];
    }

    private static byte[] Rar4(byte[] noise)
    {
        static byte[] Block(byte type, ushort flags, byte[] rest)
        {
            byte[] body = [type, .. BitConverter.GetBytes(flags), .. BitConverter.GetBytes((ushort)(7 + rest.Length)), .. rest];
            return [.. BitConverter.GetBytes((ushort)Crc(body)), .. body];
        }

        return
        [
            .. "Rar!"u8, 0x1A, 7, 0, .. Block(0x73, 0, new byte[6]),
            .. Block(0x74, 0x8000, [.. BitConverter.GetBytes(4000), .. BitConverter.GetBytes(9000), .. new byte[17], .. "a.txt"u8]), .. noise[..4000],
            .. Block(0x7B, 0, []),
        ];
    }

    private static byte[] Rar5(byte[] noise)
    {
        static byte[] Block(params byte[] body)
        {
            byte[] sized = [(byte)body.Length, .. body];
            return [.. BitConverter.GetBytes(Crc(sized)), .. sized];
        }

        // 4000 = 0xA0 0x1F en nombre variable.
        return [.. "Rar!"u8, 0x1A, 7, 1, 0, .. Block(1, 0, 0), .. Block(2, 2, 0xA0, 0x1F, 0, 0, 0), .. noise[..4000], .. Block(5, 0, 0)];
    }

    private static uint Crc(byte[] data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
