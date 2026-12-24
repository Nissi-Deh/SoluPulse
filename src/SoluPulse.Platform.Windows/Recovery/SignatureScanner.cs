using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Recherche par contenu, pour un support formaté ou abîmé : chaque secteur est comparé au début des formats connus,
/// puis la structure du fichier donne sa taille. Noms et dossiers sont perdus, et un fichier fragmenté ne se retrouve pas en entier.
/// </summary>
/// <param name="showExisting">
/// Montre aussi ce que le système de fichiers dit présent. Sinon, seuls les débuts situés dans une zone libre sont examinés,
/// quand ce système est lisible : un support formaté depuis a presque tout son contenu d'avant en zone libre.
/// </param>
public sealed class SignatureScanner(bool showExisting = false) : IDeletedFileScanner
{
    private const string Video = "Vidéo";

    private const int Sector = RawRead.Sector;
    private const int BlockSize = 4 * 1024 * 1024;
    private const int PieceSize = 64 * 1024;

    private const long Megabyte = 1024 * 1024;
    private const long PhotoLimit = 256 * Megabyte;
    private const long DocumentLimit = 1024 * Megabyte;
    private const long MusicLimit = 512 * Megabyte;
    private const long LargeLimit = 32 * 1024 * Megabyte;

    public bool Recognizes(IVolumeSource source, CancellationToken cancellationToken) => true;

    public void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var steady = new SteadyProgress(progress);
        var length = source.Length;
        var block = new byte[(int)Math.Min(BlockSize, Math.Max(0, length))];
        var probe = new Probe(source, cancellationToken);
        var usage = showExisting ? null : VolumeUsage.TryOpen(source, cancellationToken);
        (bool? Used, long End) run = (null, usage is null ? long.MaxValue : 0);
        var dead = false;
        var count = 0;
        for (long position = 0; position < length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (InUse(position))
            {
                position = Math.Min(length, run.End);
                steady.Report((double)position / length);
                continue;
            }

            var size = (int)Math.Min(block.Length, length - position);
            var clean = !dead && RawRead.Try(source, position, block.AsSpan(0, size));
            if (!clean)
            {
                dead = !ReadDamaged(source, position, block.AsSpan(0, size), dead, cancellationToken);
            }

            probe.Advance(block, position, clean ? size : 0, size);
            // Les débuts sont alignés sur un secteur : ils tiennent toujours entiers dans un bloc, et la suite est lue par Probe.
            var at = 0;
            while (at + 16 <= size)
            {
                if (InUse(position + at))
                {
                    var skipped = run.End - position;
                    if (skipped >= size)
                    {
                        position += skipped;
                        at = -1;
                        break;
                    }

                    at = (int)skipped;
                    continue;
                }

                probe.Damaged = false;
                if (Identify(probe, position + at, block.AsSpan(at, 16)) is not { } match)
                {
                    at += Sector;
                    continue;
                }

                var name = string.Create(CultureInfo.InvariantCulture, $"{match.Label} {++count:0000}.{match.Extension}");
                var extent = new Extent(position + at, match.Size);
                var reused = usage?.AnyUsed(extent, cancellationToken);
                // Seule la structure d'une vidéo est lue, pas ses images, et une vidéo est souvent rangée en plusieurs morceaux.
                var whole = match.Complete && !probe.Damaged && match.Label != Video && reused != true;
                if (!found(new DeletedFile("", name, match.Size, null, whole ? RecoveryChance.Bonne : RecoveryChance.Partielle, [extent]) { Reused = reused != false, MayExist = run.Used is null }))
                {
                    steady.Report(1);
                    return;
                }

                // La fin est prouvée : ce que contient le fichier n'est pas un autre fichier.
                var next = at + (match.EndProven ? (match.Size + Sector - 1) / Sector * Sector : Sector);
                probe.Refund(next);
                if (next >= size)
                {
                    position += next;
                    at = -1;
                    break;
                }

                at = (int)next;
            }

            if (at >= 0)
            {
                position += size;
            }

            steady.Report((double)Math.Min(position, length) / length);
        }

        steady.Report(1);

        bool InUse(long offset)
        {
            if (offset >= run.End)
            {
                run = usage!.RunAt(offset);
            }

            return run.Used == true;
        }
    }

    /// <summary>
    /// Relit par petits morceaux un bloc dont une partie est illisible ; les secteurs manquants restent à zéro.
    /// Rend <c>false</c> si rien n'est lisible : le bloc suivant ne sera alors que tâté, pour ne pas s'acharner sur un support mourant.
    /// </summary>
    private static bool ReadDamaged(IVolumeSource source, long position, Span<byte> block, bool probeFirst, CancellationToken token)
    {
        block.Clear();
        if (probeFirst && !RawRead.Try(source, position, block[..Math.Min(Sector, block.Length)]))
        {
            block.Clear();
            return false;
        }

        var any = false;
        var deadPieces = 0;
        for (var at = 0; at < block.Length && deadPieces < 8; at += PieceSize)
        {
            token.ThrowIfCancellationRequested();
            var piece = block[at..Math.Min(at + PieceSize, block.Length)];
            if (RawRead.Try(source, position + at, piece))
            {
                any = true;
                deadPieces = 0;
                continue;
            }

            var readable = false;
            var failures = 0;
            for (var s = 0; s < piece.Length && failures < 16; s += Sector)
            {
                token.ThrowIfCancellationRequested();
                var sector = piece[s..Math.Min(s + Sector, piece.Length)];
                if (RawRead.Try(source, position + at + s, sector))
                {
                    readable = true;
                    failures = 0;
                }
                else
                {
                    sector.Clear();
                    failures++;
                }
            }

            if (failures >= 16 && !readable)
            {
                piece.Clear();
            }

            any |= readable;
            deadPieces = readable ? 0 : deadPieces + 1;
        }

        return any;
    }

    /// <summary>Le début d'un fichier correspond-il à son extension ? <c>null</c> si l'extension n'est pas connue.</summary>
    internal static bool? MatchesExtension(string extension, ReadOnlySpan<byte> head)
    {
        var first = BinaryPrimitives.ReadUInt32BigEndian(head);
        return extension.ToUpperInvariant() switch
        {
            ".JPG" or ".JPEG" => first >> 8 == 0xFFD8FF,
            ".PNG" => first == 0x89504E47,
            ".GIF" => first == 0x47494638,
            ".PDF" => first == 0x25504446,
            ".ZIP" or ".DOCX" or ".XLSX" or ".PPTX" or ".ODT" or ".ODS" or ".ODP" or ".EPUB" => first == 0x504B0304,
            ".MP4" or ".MOV" or ".M4A" or ".M4V" or ".3GP" or ".HEIC" => IsMovieStart(BinaryPrimitives.ReadUInt32BigEndian(head[4..])),
            ".AVI" or ".WAV" or ".WEBP" => first == 0x52494646,
            ".MP3" => first >> 8 == 0x494433 || FrameLength(first) > 0,
            ".DOC" or ".XLS" or ".PPT" or ".MSG" => first == 0xD0CF11E0,
            ".RAR" => first == 0x52617221,
            ".7Z" => first == 0x377ABCAF,
            _ => null,
        };
    }

    /// <summary>La fin d'un fichier est-elle celle de son format ? Faux aussi pour un format dont la fin ne se reconnaît pas.</summary>
    /// <param name="tail">Les 64 derniers octets, ou tout le fichier s'il est plus petit.</param>
    internal static bool MatchesEnd(string extension, ReadOnlySpan<byte> tail) => extension.ToUpperInvariant() switch
    {
        ".JPG" or ".JPEG" => tail.EndsWith((ReadOnlySpan<byte>)[0xFF, 0xD9]),
        ".PNG" => tail.EndsWith((ReadOnlySpan<byte>)[0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82]),
        ".GIF" => tail.EndsWith((ReadOnlySpan<byte>)[0, 0x3B]),
        ".PDF" => tail.IndexOf("%%EOF"u8) >= 0,
        ".ZIP" or ".DOCX" or ".XLSX" or ".PPTX" or ".ODT" or ".ODS" or ".ODP" or ".EPUB" =>
            tail.Length >= 22 && tail[^22..].StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 5, 6]),
        _ => false,
    };

    private static Match? Identify(Probe probe, long start, ReadOnlySpan<byte> head)
    {
        var first = BinaryPrimitives.ReadUInt32BigEndian(head);
        switch (first)
        {
            case 0:
                return null;
            case 0x89504E47:
                return Png(probe, start);
            case 0x47494638:
                return Gif(probe, start);
            case 0x25504446:
                return Pdf(probe, start);
            case 0x504B0304:
                return Zip(probe, start);
            case 0x52494646:
                return Riff(probe, start);
            case 0xD0CF11E0:
                return Ole(probe, start);
            case 0x52617221:
                return Rar(probe, start);
            case 0x377ABCAF:
                return SevenZip(probe, start);
            default:
                return first >> 8 == 0xFFD8FF ? Jpeg(probe, start)
                    : first >> 8 == 0x494433 ? Mp3(probe, start)
                    : IsMovieStart(BinaryPrimitives.ReadUInt32BigEndian(head[4..])) ? Movie(probe, start)
                    : null;
        }
    }

    /// <param name="Complete">Toute la structure est présente et cohérente.</param>
    /// <param name="EndProven">La fin a été vue sur le support, pas seulement annoncée.</param>
    private readonly record struct Match(long Size, string Label, string Extension, bool Complete, bool EndProven);

    // JPEG : segments, puis données compressées où FF est toujours suivi de 00 ou d'un marqueur.
    private static Match? Jpeg(Probe probe, long start)
    {
        const int leastData = 4096;
        var limit = probe.Limit(start, PhotoLimit);
        var at = start + 2;
        long dataStart = 0, dataEnd = 0;
        var frame = false;
        while (true)
        {
            var head = probe.At(at, 4);
            var marker = head.Length >= 2 && head[0] == 0xFF ? head[1] : (byte)0;
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            if (marker == 0xD9 && dataEnd > 0)
            {
                return new Match(at + 2 - start, "Photo", "jpg", true, true);
            }

            var length = head.Length == 4 ? BinaryPrimitives.ReadUInt16BigEndian(head[2..]) : 0;
            if (marker is < 0xC0 or (>= 0xD0 and <= 0xD9) || length < 2 || at + 2 + length > limit)
            {
                break;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                var size = probe.At(at + 4, 6);
                if (size.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(size[3..]) == 0 || size[5] is 0 or > 4 || length != 8 + (3 * size[5]))
                {
                    break;
                }

                frame = true;
            }

            at += 2 + length;
            if (marker == 0xDA)
            {
                if (!frame)
                {
                    return null;
                }

                dataStart = dataStart == 0 ? at : dataStart;
                var closed = EndOfJpegData(probe, ref at, limit);
                dataEnd = at;
                if (!closed)
                {
                    break;
                }
            }
        }

        // Photo coupée : le début s'affiche encore, jusqu'au dernier endroit cohérent.
        return !probe.Exhausted && dataEnd - dataStart >= leastData ? new Match(dataEnd - start, "Photo", "jpg", false, false) : null;
    }

    private static bool EndOfJpegData(Probe probe, ref long at, long limit)
    {
        var unreadable = 0;
        while (at < limit)
        {
            var view = probe.At(at, (int)Math.Min(Probe.MaxView, limit - at));
            if (view.IsEmpty)
            {
                if (probe.Exhausted || ++unreadable > 64)
                {
                    return false;
                }

                at = (at / Sector * Sector) + Sector;
                continue;
            }

            if (view.Length >= Sector && !view.ContainsAnyExcept((byte)0))
            {
                return false;
            }

            var i = 0;
            while (true)
            {
                var next = view[i..].IndexOf((byte)0xFF);
                if (next < 0)
                {
                    i = view.Length;
                    break;
                }

                i += next;
                if (i + 1 >= view.Length)
                {
                    // FF en bout de vue : relu avec l'octet suivant, sauf s'il n'y en a pas de lisible.
                    i = view.Length == 1 ? 1 : i;
                    break;
                }

                var marker = view[i + 1];
                if (marker is 0 or (>= 0xD0 and <= 0xD7))
                {
                    i += 2;
                }
                else if (marker == 0xFF)
                {
                    i++;
                }
                else
                {
                    at += i;
                    return true;
                }
            }

            at += i;
        }

        at = Math.Min(at, limit);
        return false;
    }

    private static Match? Png(Probe probe, long start)
    {
        if (!probe.At(start, 8).SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return null;
        }

        var limit = probe.Limit(start, PhotoLimit);
        var at = start + 8;
        var data = false;
        while (true)
        {
            var head = probe.At(at, 12);
            var length = head.Length == 12 ? BinaryPrimitives.ReadUInt32BigEndian(head) : uint.MaxValue;
            if (length > int.MaxValue || !IsAsciiLetters(head.Slice(4, 4)) || at + 12 + length > limit)
            {
                break;
            }

            var type = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            if (at == start + 8 && (type != 0x49484452 || length != 13))
            {
                return null;
            }

            if (type == 0x49454E44)
            {
                return data && length == 0 && BinaryPrimitives.ReadUInt32BigEndian(head[8..]) == 0xAE426082
                    ? new Match(at + 12 - start, "Image", "png", true, true)
                    : null;
            }

            data |= type == 0x49444154;
            at += 12 + length;
        }

        return data && !probe.Exhausted ? new Match(at - start, "Image", "png", false, false) : null;
    }

    private static Match? Gif(Probe probe, long start)
    {
        var head = probe.At(start, 13);
        if (head.Length < 13 || head[4] is not ((byte)'7' or (byte)'9') || head[5] != (byte)'a')
        {
            return null;
        }

        var limit = probe.Limit(start, PhotoLimit);
        var at = start + 13 + ColorTable(head[10]);
        long images = 0;
        while (at < limit)
        {
            var block = probe.At(at, 11);
            if (block.IsEmpty)
            {
                break;
            }

            if (block[0] == 0x3B)
            {
                return images > 0 ? new Match(at + 1 - start, "Image", "gif", true, true) : null;
            }

            long data;
            if (block[0] == 0x21)
            {
                data = at + 2;
            }
            else if (block[0] == 0x2C && block.Length == 11)
            {
                data = at + 10 + ColorTable(block[9]) + 1;
            }
            else
            {
                break;
            }

            var image = block[0] == 0x2C;
            while (true)
            {
                var size = probe.At(data, 1);
                if (size.IsEmpty || data + 1 + size[0] > limit)
                {
                    return Cut(data);
                }

                data += 1 + size[0];
                if (size[0] == 0)
                {
                    break;
                }
            }

            images += image ? 1 : 0;
            at = data;
        }

        return Cut(at);

        Match? Cut(long end) => images > 0 && !probe.Exhausted ? new Match(Math.Min(end, limit) - start, "Image", "gif", false, false) : null;
    }

    private static int ColorTable(byte flags) => (flags & 0x80) != 0 ? 3 << ((flags & 7) + 1) : 0;

    // PDF : une mise à jour ajoute un nouveau « %%EOF » ; le fichier s'arrête au dernier qui n'est pas suivi d'objets.
    private static Match? Pdf(Probe probe, long start)
    {
        var head = probe.At(start, 8);
        if (head.Length < 8 || head[4] != (byte)'-' || !char.IsAsciiDigit((char)head[5]) || head[6] != (byte)'.')
        {
            return null;
        }

        var limit = probe.Limit(start, DocumentLimit);
        var at = start + 8;
        Match? match = null;
        while (true)
        {
            var eof = Find(probe, at, limit, "%%EOF"u8, "%PDF-"u8);
            if (eof < 0)
            {
                return match;
            }

            var after = probe.At(eof + 5, 64);
            var line = after.StartsWith("\r\n"u8) ? 2 : after.Length > 0 && after[0] is (byte)'\r' or (byte)'\n' ? 1 : 0;
            var more = ContinuesPdf(after);
            at = eof + 5 + line;
            match = new Match(at - start, "Document", "pdf", XrefIsRight(probe, start, eof), true);
            if (!more)
            {
                return match;
            }
        }
    }

    private static bool ContinuesPdf(ReadOnlySpan<byte> after)
    {
        after = after.TrimStart(" \r\n\t"u8);
        return after.StartsWith("xref"u8) || after.StartsWith("%"u8) || IsObject(after);
    }

    /// <summary>« 12 0 obj »</summary>
    private static bool IsObject(ReadOnlySpan<byte> text)
    {
        for (var part = 0; part < 2; part++)
        {
            var digits = text.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
            if (digits is < 1 or > 10 || text[digits] != (byte)' ')
            {
                return false;
            }

            text = text[(digits + 1)..];
        }

        return text.StartsWith("obj"u8);
    }

    private static bool XrefIsRight(Probe probe, long start, long eof)
    {
        var from = Math.Max(start, eof - 64);
        var tail = probe.At(from, (int)(eof - from));
        var keyword = tail.LastIndexOf("startxref"u8);
        if (keyword < 0)
        {
            return false;
        }

        var number = tail[(keyword + 9)..].Trim(" \r\n\t"u8);
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) || offset <= 0 || offset >= eof - start)
        {
            return false;
        }

        var target = probe.At(start + offset, 32).TrimStart(" \r\n\t"u8);
        return target.StartsWith("xref"u8) || IsObject(target);
    }

    /// <summary>Prochaine occurrence entièrement avant <paramref name="limit"/>, ou -1. Abandonne devant une longue zone vide ou trop abîmée.</summary>
    /// <param name="stop">Début d'un autre fichier : trouvé en tête de secteur avant l'occurrence, il arrête la recherche.</param>
    private static long Find(Probe probe, long from, long limit, ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> stop = default)
    {
        var unreadable = 0;
        long zeros = 0;
        while (from + pattern.Length <= limit)
        {
            var view = probe.At(from, (int)Math.Min(Probe.MaxView, limit - from));
            if (view.Length < pattern.Length)
            {
                if (probe.Exhausted || ++unreadable > 64)
                {
                    return -1;
                }

                from = (from / Sector * Sector) + Sector;
                continue;
            }

            var index = view.IndexOf(pattern);
            if (!stop.IsEmpty)
            {
                var before = index < 0 ? view.Length : index;
                for (var s = (int)((Sector - (from % Sector)) % Sector); s < before; s += Sector)
                {
                    if (view[s..].StartsWith(stop))
                    {
                        return -1;
                    }
                }
            }

            if (index >= 0)
            {
                return from + index;
            }

            zeros = view.ContainsAnyExcept((byte)0) ? 0 : zeros + view.Length;
            if (zeros > Megabyte)
            {
                return -1;
            }

            from += view.Length - pattern.Length + 1;
        }

        return -1;
    }

    // ZIP : fichiers les uns derrière les autres, puis la table des matières et sa fin.
    private static Match? Zip(Probe probe, long start)
    {
        var limit = probe.Limit(start, LargeLimit);
        var at = start;
        string? kind = null;
        long entries = 0;
        while (true)
        {
            var head = probe.At(at, 30);
            if (head.Length < 30)
            {
                return null;
            }

            var signature = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (signature == 0x504B0102 && entries > 0)
            {
                break;
            }

            if (signature != 0x504B0304)
            {
                return null;
            }

            int flags = BinaryPrimitives.ReadUInt16LittleEndian(head[6..]), method = BinaryPrimitives.ReadUInt16LittleEndian(head[8..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(head[18..]);
            var plain = BinaryPrimitives.ReadUInt32LittleEndian(head[22..]);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head[26..]), extraLength = BinaryPrimitives.ReadUInt16LittleEndian(head[28..]);
            var data = at + 30 + nameLength + extraLength;
            if (nameLength == 0 || data > limit)
            {
                return null;
            }

            var name = probe.At(at + 30, Math.Min(nameLength, 32));
            kind ??= name.StartsWith("word/"u8) ? "docx" : name.StartsWith("xl/"u8) ? "xlsx" : name.StartsWith("ppt/"u8) ? "pptx" : null;
            if (entries == 0 && method == 0 && name.SequenceEqual("mimetype"u8))
            {
                kind = OpenDocument(probe.At(data, 64));
            }

            if (size == uint.MaxValue)
            {
                size = Zip64Size(probe.At(at + 30 + nameLength, extraLength), plain == uint.MaxValue);
            }

            if (size < 0 || size > limit - data)
            {
                return null;
            }

            at = (flags & 8) == 0 ? data + size : size == 0 ? AfterUnsizedData(probe, data, limit) : AfterDescriptor(probe, data + size);
            if (at < 0)
            {
                return null;
            }

            entries++;
        }

        return ZipEnd(probe, start, at, limit, entries, kind);
    }

    private static Match? ZipEnd(Probe probe, long start, long table, long limit, long entries, string? kind)
    {
        var at = table;
        long listed = 0;
        while (true)
        {
            var head = probe.At(at, 46);
            if (head.Length < 22)
            {
                return null;
            }

            var signature = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (signature == 0x504B0102 && head.Length == 46)
            {
                at += 46 + BinaryPrimitives.ReadUInt16LittleEndian(head[28..]) + BinaryPrimitives.ReadUInt16LittleEndian(head[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(head[32..]);
                listed++;
            }
            else if (signature == 0x504B0606 && BinaryPrimitives.ReadUInt64LittleEndian(head[4..]) is var size and <= ushort.MaxValue)
            {
                at += 12 + (long)size;
            }
            else if (signature == 0x504B0607)
            {
                at += 20;
            }
            else if (signature == 0x504B0506)
            {
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]);
                var end = at + 22 + BinaryPrimitives.ReadUInt16LittleEndian(head[20..]);
                var right = listed == entries && (offset == uint.MaxValue || offset == table - start);
                var label = kind switch { null => "Archive", "xlsx" or "ods" => "Classeur", "pptx" or "odp" => "Présentation", "epub" => "Livre", _ => "Document" };
                return end > limit ? null : new Match(end - start, label, kind ?? "zip", right, true);
            }
            else
            {
                return null;
            }
        }
    }

    private static string? OpenDocument(ReadOnlySpan<byte> type) =>
        type.StartsWith("application/vnd.oasis.opendocument.text"u8) ? "odt"
        : type.StartsWith("application/vnd.oasis.opendocument.spreadsheet"u8) ? "ods"
        : type.StartsWith("application/vnd.oasis.opendocument.presentation"u8) ? "odp"
        : type.StartsWith("application/epub+zip"u8) ? "epub"
        : null;

    private static long Zip64Size(ReadOnlySpan<byte> extra, bool plainFirst)
    {
        while (extra.Length >= 4)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(extra) == 1)
            {
                var at = plainFirst ? 12 : 4;
                return length >= at + 4 && extra.Length >= at + 8 ? BinaryPrimitives.ReadInt64LittleEndian(extra[at..]) : -1;
            }

            if (4 + length > extra.Length)
            {
                break;
            }

            extra = extra[(4 + length)..];
        }

        return -1;
    }

    private static bool IsZipHeader(ReadOnlySpan<byte> view) => view.StartsWith("PK\u0003\u0004"u8) || view.StartsWith("PK\u0001\u0002"u8);

    /// <summary>Saute le descripteur qui suit des données de taille connue : 12 à 24 octets selon les variantes.</summary>
    private static long AfterDescriptor(Probe probe, long at)
    {
        var view = probe.At(at, 28);
        foreach (var length in (ReadOnlySpan<int>)[16, 12, 24, 20, 0])
        {
            if (view.Length > length && IsZipHeader(view[length..]))
            {
                return at + length;
            }
        }

        return -1;
    }

    /// <summary>Archive écrite au fil de l'eau : la taille n'est qu'après les données, dans un descripteur qui doit la confirmer.</summary>
    private static long AfterUnsizedData(Probe probe, long data, long limit)
    {
        for (var at = data; (at = Find(probe, at, limit, "PK"u8)) >= 0; at += 2)
        {
            var view = probe.At(at, 28);
            var length = at - data;
            if (view.Length >= 20 && view.StartsWith("PK\u0007\u0008"u8) && BinaryPrimitives.ReadUInt32LittleEndian(view[8..]) == (uint)length)
            {
                if (IsZipHeader(view[16..]))
                {
                    return at + 16;
                }

                if (view.Length == 28 && IsZipHeader(view[24..]))
                {
                    return at + 24;
                }
            }
            else if (length >= 12 && IsZipHeader(view))
            {
                var descriptor = probe.At(at - 12, 12);
                if (descriptor.Length == 12 && BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]) == (uint)(length - 12))
                {
                    return at;
                }
            }
        }

        return -1;
    }

    private static bool IsMovieStart(uint type) => type is 0x66747970 or 0x6D6F6F76 or 0x6D646174 or 0x77696465;

    // MP4, MOV, M4A et HEIC : des boîtes « taille, type » mises bout à bout.
    private static Match? Movie(Probe probe, long start)
    {
        var limit = probe.Limit(start, LargeLimit);
        var at = start;
        string? brand = null;
        bool index = false, picture = false, data = false, dataLast = false;
        while (at < limit)
        {
            var head = probe.At(at, 16);
            if (head.Length < 8)
            {
                break;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            var header = 8;
            if (size == 1 && head.Length == 16)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(head[8..]);
                header = 16;
            }

            // Une boîte inconnue ou une taille impossible marque la fin du fichier ; la taille 0 (« jusqu'au bout ») ne dit rien ici.
            if (size < header || size > limit - at)
            {
                break;
            }

            if (type == 0x66747970)
            {
                if (at != start || head.Length < 12 || size is < 16 or > 1024 || (size & 3) != 0)
                {
                    break;
                }

                brand = Encoding.Latin1.GetString(head.Slice(8, 4));
            }
            else if (type == 0x6D6F6F76)
            {
                if (index || !IsMovieIndex(probe, at + header, at + size))
                {
                    break;
                }

                index = true;
            }
            else if (type == 0x6D657461)
            {
                var first = probe.At(at + header, 12);
                if (first.Length < 12 || !first[8..].SequenceEqual("hdlr"u8))
                {
                    break;
                }

                picture = true;
            }
            else if (type == 0x6D646174)
            {
                data = true;
            }
            else if (!IsMovieBox(type))
            {
                break;
            }

            dataLast = type == 0x6D646174;
            at += size;
        }

        if (probe.Exhausted || !data || !(index || picture))
        {
            return null;
        }

        var (label, extension) = brand switch
        {
            null or "qt  " => (Video, "mov"),
            "M4A " or "M4B " => ("Musique", "m4a"),
            "heic" or "heix" or "heim" or "heis" or "hevc" or "hevx" or "mif1" or "msf1" => ("Photo", "heic"),
            "avif" => ("Photo", "avif"),
            "crx " => ("Photo", "cr3"),
            _ when brand.StartsWith("3g", StringComparison.Ordinal) => (Video, "3gp"),
            _ => (Video, "mp4"),
        };
        if (!index && label != "Photo")
        {
            return null;
        }

        return new Match(at - start, label, extension, true, !dataLast);
    }

    private static bool IsMovieBox(uint type) => type is 0x66726565 or 0x736B6970 or 0x77696465 or 0x75756964 or 0x6D6F6F66 or 0x6D667261
        or 0x73696478 or 0x73747970 or 0x70646174 or 0x706E6F74 or 0x75647461 or 0x656D7367 or 0x70726674;

    /// <summary>Les boîtes internes doivent remplir exactement l'index, avec son en-tête.</summary>
    private static bool IsMovieIndex(Probe probe, long at, long end)
    {
        var header = false;
        for (var children = 0; at < end && children < 1000; children++)
        {
            var head = probe.At(at, 8);
            if (head.Length < 8 || !IsPrintable(head.Slice(4, 4)))
            {
                return false;
            }

            var type = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            header |= type is 0x6D766864 or 0x636D6F76;
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (size < 8)
            {
                return false;
            }

            at += size;
        }

        return header && at == end;
    }

    private static Match? Riff(Probe probe, long start)
    {
        var limit = probe.Limit(start, LargeLimit);
        var head = probe.At(start, 12);
        if (head.Length < 12)
        {
            return null;
        }

        var form = BinaryPrimitives.ReadUInt32BigEndian(head[8..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        var (label, extension) = form switch { 0x41564920 => (Video, "avi"), 0x57415645 => ("Musique", "wav"), 0x57454250 => ("Image", "webp"), _ => ("", "") };
        var end = start + 8 + size;
        if (label.Length == 0 || size < 12 || end > limit)
        {
            return null;
        }

        var (coherent, content) = RiffChunks(probe, start + 12, end);
        if (!content || probe.Exhausted)
        {
            return null;
        }

        // Un long AVI est découpé en plusieurs « RIFF AVIX » à la suite.
        while (coherent && extension == "avi")
        {
            var next = probe.At(end, 12);
            if (next.Length < 12 || !next[..4].SequenceEqual("RIFF"u8) || !next[8..].SequenceEqual("AVIX"u8))
            {
                break;
            }

            var nextEnd = end + 8 + BinaryPrimitives.ReadUInt32LittleEndian(next[4..]);
            if (nextEnd > limit || nextEnd < end + 12)
            {
                coherent = false;
                break;
            }

            coherent = RiffChunks(probe, end + 12, nextEnd).Coherent;
            end = nextEnd;
        }

        return probe.Exhausted ? null : new Match(end - start, label, extension, coherent, coherent);
    }

    private static (bool Coherent, bool Content) RiffChunks(Probe probe, long at, long end)
    {
        var content = false;
        while (at < end)
        {
            var head = probe.At(at, 12);
            if (head.Length < 8 || !IsPrintable(head[..4]))
            {
                return (false, content);
            }

            var type = BinaryPrimitives.ReadUInt32BigEndian(head);
            // « data » et « VP8 » portent le contenu ; dans un AVI, c'est la liste « movi ».
            content |= type is 0x64617461 or 0x56503820 or 0x5650384C or 0x56503858
                || (type == 0x4C495354 && head.Length == 12 && head[8..].SequenceEqual("movi"u8));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            at += 8 + size;
            if (at == end)
            {
                break;
            }

            at += size & 1;
        }

        return (at == end, content);
    }

    // MP3 : l'étiquette ID3, puis des trames dont chacune donne la place de la suivante.
    private static Match? Mp3(Probe probe, long start)
    {
        const int leastFrames = 16;
        var head = probe.At(start, 10);
        if (head.Length < 10 || head[3] is < 2 or > 4 || ((head[6] | head[7] | head[8] | head[9]) & 0x80) != 0)
        {
            return null;
        }

        var limit = probe.Limit(start, MusicLimit);
        var at = start + 10 + ((head[6] << 21) | (head[7] << 14) | (head[8] << 7) | head[9]) + ((head[5] & 0x10) != 0 ? 10 : 0);
        var padding = probe.At(at, 4096).IndexOfAnyExcept((byte)0);
        at += Math.Max(0, padding);

        long frames = 0, announced = -1;
        while (at + 4 <= limit)
        {
            var frame = probe.At(at, 4);
            var length = frame.Length == 4 ? FrameLength(BinaryPrimitives.ReadUInt32BigEndian(frame)) : 0;
            if (length == 0 || at + length > limit)
            {
                break;
            }

            if (frames == 0)
            {
                announced = AnnouncedFrames(probe.At(at, Math.Min(length, 64)));
            }

            frames++;
            at += length;
        }

        if (frames < leastFrames || probe.Exhausted)
        {
            return null;
        }

        var tagged = probe.At(at, 3).SequenceEqual("TAG"u8) && at + 128 <= limit;
        at += tagged ? 128 : 0;
        // Rien d'autre ne dit qu'une suite de trames est entière : le nombre annoncé par la première, ou l'étiquette de fin.
        var complete = tagged || (announced > 0 && Math.Abs(frames - 1 - announced) <= 1);
        return new Match(at - start, "Musique", "mp3", complete, complete);
    }

    private static long AnnouncedFrames(ReadOnlySpan<byte> frame)
    {
        var tag = frame.IndexOf("Xing"u8);
        tag = tag < 0 ? frame.IndexOf("Info"u8) : tag;
        return tag >= 0 && tag + 12 <= frame.Length && (frame[tag + 7] & 1) != 0 ? BinaryPrimitives.ReadUInt32BigEndian(frame[(tag + 8)..]) : -1;
    }

    /// <summary>Longueur d'une trame MPEG audio de couche III, ou 0 si l'en-tête n'en est pas un.</summary>
    private static int FrameLength(uint header)
    {
        int version = (int)(header >> 19) & 3, layer = (int)(header >> 17) & 3, rate = (int)(header >> 12) & 15, sampling = (int)(header >> 10) & 3;
        if (header >> 21 != 0x7FF || version == 1 || layer != 1 || rate is 0 or 15 || sampling == 3)
        {
            return 0;
        }

        ReadOnlySpan<int> first = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> second = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        ReadOnlySpan<int> samplings = [44100, 48000, 32000];
        var hertz = samplings[sampling] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        return ((version == 3 ? 144 * first[rate] : 72 * second[rate]) * 1000 / hertz) + (int)((header >> 9) & 1);
    }

    // Anciens Office : la table des secteurs est désignée par l'en-tête ; le dernier secteur utilisé donne la taille.
    private static Match? Ole(Probe probe, long start)
    {
        var head = probe.At(start, 512);
        if (head.Length < 512 || !head[4..8].SequenceEqual((ReadOnlySpan<byte>)[0xA1, 0xB1, 0x1A, 0xE1]) || head[28] != 0xFE || head[29] != 0xFF)
        {
            return null;
        }

        int shift = BinaryPrimitives.ReadUInt16LittleEndian(head[30..]);
        var tables = BinaryPrimitives.ReadUInt32LittleEndian(head[44..]);
        var limit = probe.Limit(start, DocumentLimit);
        if (shift is not (9 or 12) || tables == 0 || tables > (DocumentLimit >> shift >> (shift - 2)) + 1)
        {
            return null;
        }

        var directory = BinaryPrimitives.ReadUInt32LittleEndian(head[48..]);
        var extension = BinaryPrimitives.ReadUInt32LittleEndian(head[68..]);
        var perTable = 1 << (shift - 2);
        var sectors = new List<uint>();
        for (var i = 0; i < 109 && sectors.Count < tables; i++)
        {
            sectors.Add(BinaryPrimitives.ReadUInt32LittleEndian(head[(76 + (i * 4))..]));
        }

        // Au-delà de 109 tables, la liste continue dans des secteurs chaînés ; chaque tour en ajoute, donc une boucle s'arrête.
        while (sectors.Count < tables)
        {
            var view = probe.At(start + ((extension + 1L) << shift), 1 << shift);
            if (view.Length < 1 << shift)
            {
                return null;
            }

            for (var i = 0; i < perTable - 1 && sectors.Count < tables; i++)
            {
                sectors.Add(BinaryPrimitives.ReadUInt32LittleEndian(view[(i * 4)..]));
            }

            extension = BinaryPrimitives.ReadUInt32LittleEndian(view[((perTable - 1) * 4)..]);
        }

        long last = -1;
        for (var t = sectors.Count - 1; t >= 0 && last < 0; t--)
        {
            var view = probe.At(start + ((sectors[t] + 1L) << shift), 1 << shift);
            if (view.Length < 1 << shift)
            {
                return null;
            }

            for (var i = perTable - 1; i >= 0 && last < 0; i--)
            {
                last = BinaryPrimitives.ReadUInt32LittleEndian(view[(i * 4)..]) != uint.MaxValue ? ((long)t * perTable) + i : -1;
            }
        }

        var end = start + ((last + 2) << shift);
        if (last < 0 || end > limit)
        {
            return null;
        }

        // Chaque secteur de table se déclare lui-même comme tel : la preuve que tout est encore en place.
        var complete = true;
        foreach (var sector in sectors)
        {
            complete &= Next(sector) == 0xFFFFFFFD;
        }

        var (label, kind) = OleKind(probe, start, shift, directory, Next);
        return kind is null || probe.Exhausted ? null : new Match(end - start, label, kind, complete, complete);

        uint Next(uint sector)
        {
            var table = sector / (uint)perTable;
            if (table >= sectors.Count)
            {
                return uint.MaxValue;
            }

            var entry = probe.At(start + ((sectors[(int)table] + 1L) << shift) + (sector % perTable * 4), 4);
            return entry.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(entry) : uint.MaxValue;
        }
    }

    private static (string Label, string? Kind) OleKind(Probe probe, long start, int shift, uint sector, Func<uint, uint> next)
    {
        for (var turn = 0; turn < 64 && sector < 0xFFFFFFFA; turn++, sector = next(sector))
        {
            var view = probe.At(start + ((sector + 1L) << shift), 1 << shift);
            for (var i = 0; i + 128 <= view.Length; i += 128)
            {
                int length = BinaryPrimitives.ReadUInt16LittleEndian(view[(i + 64)..]);
                var name = length is >= 2 and <= 64 ? Encoding.Unicode.GetString(view.Slice(i, (length - 2) & ~1)) : "";
                if (turn == 0 && i == 0 && view[66] != 5)
                {
                    return ("", null);
                }

                switch (name)
                {
                    case "WordDocument":
                        return ("Document", "doc");
                    case "Workbook" or "Book":
                        return ("Classeur", "xls");
                    case "PowerPoint Document":
                        return ("Présentation", "ppt");
                    case "__properties_version1.0":
                        return ("Message", "msg");
                }
            }
        }

        return ("", null);
    }

    private static Match? SevenZip(Probe probe, long start)
    {
        var head = probe.At(start, 32);
        if (head.Length < 32 || head[4] != 0x27 || head[5] != 0x1C || head[6] != 0 || Crc32(head[12..]) != BinaryPrimitives.ReadUInt32LittleEndian(head[8..]))
        {
            return null;
        }

        var offset = BinaryPrimitives.ReadUInt64LittleEndian(head[12..]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(head[20..]);
        var room = (ulong)(probe.Limit(start, LargeLimit) - start - 32);
        if (size == 0 || offset > room || size > room - offset)
        {
            return null;
        }

        var last = start + 32 + (long)offset;
        var complete = probe.At(last, 1) is [0x01 or 0x17];
        return new Match(last + (long)size - start, "Archive", "7z", complete, complete);
    }

    private static Match? Rar(Probe probe, long start)
    {
        var head = probe.At(start, 8);
        if (head.Length < 8 || head[4] != 0x1A || head[5] != 0x07)
        {
            return null;
        }

        var modern = head[6] == 1 && head[7] == 0;
        if (!modern && head[6] != 0)
        {
            return null;
        }

        var limit = probe.Limit(start, LargeLimit);
        var at = start + (modern ? 8 : 7);
        long files = 0;
        while (true)
        {
            var block = modern ? Rar5Block(probe, at) : Rar4Block(probe, at);
            if (block is not { } b || b.Length > limit - at)
            {
                break;
            }

            // En-têtes chiffrés : la taille n'est plus lisible.
            if (b.Encrypted)
            {
                return null;
            }

            at += b.Length;
            files += b.File ? 1 : 0;
            if (b.End)
            {
                return files > 0 ? new Match(at - start, "Archive", "rar", true, true) : null;
            }
        }

        return files > 0 && !probe.Exhausted ? new Match(at - start, "Archive", "rar", false, false) : null;
    }

    private readonly record struct RarBlock(long Length, bool File, bool End, bool Encrypted);

    private static RarBlock? Rar4Block(Probe probe, long at)
    {
        var head = probe.At(at, 7);
        if (head.Length < 7)
        {
            return null;
        }

        int crc = BinaryPrimitives.ReadUInt16LittleEndian(head), type = head[2], flags = BinaryPrimitives.ReadUInt16LittleEndian(head[3..]), size = BinaryPrimitives.ReadUInt16LittleEndian(head[5..]);
        var header = probe.At(at, size);
        if (type is < 0x73 or > 0x7B || size < 7 || header.Length < size)
        {
            return null;
        }

        // La somme d'un commentaire (0x75) ne couvre pas tout l'en-tête.
        if (type != 0x75 && (ushort)Crc32(header[2..]) != crc)
        {
            return null;
        }

        long data = (flags & 0x8000) != 0 && size >= 11 ? BinaryPrimitives.ReadUInt32LittleEndian(header[7..]) : 0;
        if (type is 0x74 or 0x7A && (flags & 0x100) != 0 && size >= 36)
        {
            data += (long)(BinaryPrimitives.ReadUInt32LittleEndian(header[32..]) & 0xFFFF) << 32;
        }

        return new RarBlock(size + data, type == 0x74, type == 0x7B, type == 0x73 && (flags & 0x80) != 0);
    }

    private static RarBlock? Rar5Block(Probe probe, long at)
    {
        var head = probe.At(at, 8);
        if (head.Length < 5)
        {
            return null;
        }

        var crc = BinaryPrimitives.ReadUInt32LittleEndian(head);
        var rest = head[4..];
        if (Variable(ref rest) is not { } size || size == 0 || size > ushort.MaxValue / 2)
        {
            return null;
        }

        var prefix = head.Length - 4 - rest.Length;
        var header = probe.At(at + 4, prefix + (int)size);
        if (header.Length < prefix + (int)size || Crc32(header) != crc)
        {
            return null;
        }

        var body = header[prefix..];
        if (Variable(ref body) is not { } type || Variable(ref body) is not { } flags)
        {
            return null;
        }

        ulong data = 0;
        if (((flags & 1) != 0 && Variable(ref body) is null) || ((flags & 2) != 0 && (Variable(ref body) is not { } value || (data = value) > LargeLimit)))
        {
            return null;
        }

        return new RarBlock(4 + prefix + (long)size + (long)data, type == 2, type == 5, type == 4);
    }

    /// <summary>Nombre de RAR 5 : 7 bits par octet, le bit de poids fort annonçant une suite.</summary>
    private static ulong? Variable(ref ReadOnlySpan<byte> view)
    {
        ulong value = 0;
        for (var i = 0; i < Math.Min(view.Length, 9); i++)
        {
            value |= (ulong)(view[i] & 0x7F) << (7 * i);
            if ((view[i] & 0x80) == 0)
            {
                view = view[(i + 1)..];
                return value;
            }
        }

        return null;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320 & (0 - (crc & 1)));
            }
        }

        return ~crc;
    }

    private static bool IsAsciiLetters(ReadOnlySpan<byte> text)
    {
        foreach (var b in text)
        {
            if (!char.IsAsciiLetter((char)b))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPrintable(ReadOnlySpan<byte> text) => text.IndexOfAnyExceptInRange((byte)0x20, (byte)0xFE) < 0;

    /// <summary>
    /// Lectures faites pour mesurer un fichier. Leur volume est compté : un support trafiqué, où chaque secteur
    /// commence un faux fichier, ne peut pas multiplier le travail au-delà de quelques fois sa taille.
    /// </summary>
    private sealed class Probe(IVolumeSource source, CancellationToken token)
    {
        public const int MaxView = 64 * 1024;

        private const int LargestRead = 1024 * 1024;
        private const int LeastCost = 64;
        private const long MaxCredit = 64L * 1024 * Megabyte;

        private readonly byte[] _buffer = new byte[(int)Math.Min(LargestRead, Math.Max(0, source.Length))];
        private byte[] _block = [];
        private long _blockStart;
        private int _blockLength;
        private long _start;
        private int _filled;
        private int _nextRead;
        private long _fragileEnd;
        private long _credit = Math.Min(source.Length, 1024 * Megabyte) * 4;

        public long Length { get; } = source.Length;

        /// <summary>Le crédit est épuisé : le fichier en cours d'examen est abandonné.</summary>
        public bool Exhausted => _credit <= 0;

        /// <summary>Un secteur illisible a été rencontré depuis la dernière remise à zéro.</summary>
        public bool Damaged { get; set; }

        public long Limit(long start, long largest) => Math.Min(Length, start + largest);

        /// <param name="readable">Octets sûrs du bloc : 0 s'il contient un secteur illisible.</param>
        public void Advance(byte[] block, long start, int readable, int advanced)
        {
            Refund(advanced);
            (_block, _blockStart, _blockLength) = (block, start, readable);
        }

        /// <summary>Le crédit suit l'avancée sur le support, quelle qu'elle soit : le travail total reste proportionnel à sa taille.</summary>
        public void Refund(long advanced) => _credit = Math.Min(Math.Max(_credit, 0) + (4 * advanced), MaxCredit);

        /// <summary>
        /// Vue de <paramref name="count"/> octets au plus, valable jusqu'à l'appel suivant. Plus courte à la fin du support
        /// ou devant un secteur illisible, vide si <paramref name="offset"/> est illisible.
        /// </summary>
        public ReadOnlySpan<byte> At(long offset, int count)
        {
            token.ThrowIfCancellationRequested();
            if (offset < 0 || offset >= Length || count <= 0 || Exhausted)
            {
                return default;
            }

            count = (int)Math.Min(Math.Min(count, MaxView), Length - offset);
            _credit -= Math.Max(count, LeastCost);
            if (offset >= _blockStart && offset + count <= _blockStart + _blockLength)
            {
                return _block.AsSpan((int)(offset - _blockStart), count);
            }

            if (offset < _start || offset + count > _start + _filled)
            {
                Fill(offset, count);
            }

            if (offset < _start + _filled)
            {
                return _buffer.AsSpan((int)(offset - _start), (int)Math.Min(count, _start + _filled - offset));
            }

            Damaged = true;
            return default;
        }

        /// <summary>Petites lectures pour un saut, de plus en plus grandes pour une lecture suivie.</summary>
        private void Fill(long offset, int count)
        {
            var aligned = offset / Sector * Sector;
            var follows = _filled > 0 && aligned >= _start && aligned <= _start + _filled;
            _nextRead = follows ? Math.Min(_nextRead * 4, LargestRead) : 16 * 1024;
            var wanted = (int)Math.Min(Math.Max(_nextRead, count + Sector), Length - aligned);
            if (aligned >= _fragileEnd)
            {
                if (Read(aligned, wanted))
                {
                    return;
                }

                _fragileEnd = aligned + wanted;
            }

            if (!Read(aligned, (int)Math.Min(4096, Length - aligned)))
            {
                Read(aligned, (int)Math.Min(Sector, Length - aligned));
            }
        }

        private bool Read(long start, int length)
        {
            _credit -= length;
            _start = start;
            _filled = RawRead.Try(source, start, _buffer.AsSpan(0, length)) ? length : 0;
            return _filled > 0;
        }
    }
}
