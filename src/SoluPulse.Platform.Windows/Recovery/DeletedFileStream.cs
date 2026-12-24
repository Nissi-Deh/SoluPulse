namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Contenu d'un fichier supprimé, borné à sa taille. Un passage illisible est remplacé par des zéros et signalé :
/// une photo abîmée vaut mieux que pas de photo.
/// </summary>
public sealed class DeletedFileStream : Stream
{
    /// <summary>Plus petite zone abandonnée : le secteur physique de presque tous les disques.</summary>
    private const int RetrySize = 4096;
    private const int SampleSize = 4096;

    private readonly IVolumeSource _source;
    private readonly DeletedFile _file;
    private readonly ExtentMap _map;
    private readonly CancellationToken _cancellationToken;
    private long _position;
    private bool _damaged;

    /// <param name="source">Reste ouvert : c'est l'appelant qui le ferme.</param>
    /// <param name="cancellationToken">Vérifié entre deux lectures : un disque abîmé peut mettre plusieurs secondes par secteur.</param>
    public DeletedFileStream(IVolumeSource source, DeletedFile file, CancellationToken cancellationToken = default)
    {
        _source = source;
        _file = file;
        _map = new ExtentMap(file.Extents, file.Size);
        _cancellationToken = cancellationToken;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _file.Size;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <summary>Le contenu est-il connu ? Faux pour un fichier compressé, chiffré ou dont l'emplacement est perdu.</summary>
    public static bool HasContent(DeletedFile file) =>
        file.Resident is not null || file.Size == 0 || file.Extents.Any(e => e.Offset >= 0 && e.Length > 0);

    /// <summary>
    /// Depuis la recherche, un fichier présent a-t-il pris sa place ? Le contenu copié serait alors celui de cet autre fichier.
    /// Une place déjà reprise en partie pendant la recherche a été annoncée : elle n'est refusée que si tout est repris.
    /// </summary>
    public static bool IsOverwritten(IVolumeSource source, DeletedFile file, CancellationToken cancellationToken)
    {
        if (file.Resident is not null || file.MayExist || VolumeUsage.TryOpen(source, cancellationToken) is not { } usage)
        {
            return false;
        }

        var used = usage.CountUsed(file.Extents, cancellationToken);
        return used > 0 && (!file.Reused || used >= file.Extents.Where(e => e.Offset >= 0).Sum(e => e.Length));
    }

    /// <summary>
    /// Sur un SSD, Windows signale les blocs libérés et le disque les rend ensuite comme des zéros. Trois petits
    /// extraits suffisent à le voir ; certains fichiers commencent par des zéros, d'où le milieu et la fin.
    /// </summary>
    public static bool LooksErased(IVolumeSource source, DeletedFile file)
    {
        if (file.Resident is not null)
        {
            return false;
        }

        var written = file.Extents.Where(e => e.Offset >= 0 && e.Length > 0 && e.Offset <= source.Length - e.Length).ToList();
        if (written.Count == 0)
        {
            return false;
        }

        var first = written[0];
        var middle = written[written.Count / 2];
        var last = written[^1];
        var buffer = new byte[SampleSize];
        return OnlyZeros(first.Offset, first.Length)
            && OnlyZeros(middle.Offset + (middle.Length / 2), middle.Length - (middle.Length / 2))
            && OnlyZeros(last.Offset + Math.Max(0, last.Length - SampleSize), Math.Min(last.Length, SampleSize));

        bool OnlyZeros(long offset, long length)
        {
            var sample = buffer.AsSpan(0, (int)Math.Min(length, SampleSize));
            try
            {
                return source.Read(offset, sample) == sample.Length && !sample.ContainsAnyExcept((byte)0);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Des passages illisibles ont-ils été remplacés depuis le dernier appel ?</summary>
    public bool TakeDamaged()
    {
        var damaged = _damaged;
        _damaged = false;
        return damaged;
    }

    public override int Read(Span<byte> buffer)
    {
        buffer = buffer[..(int)Math.Min(buffer.Length, Math.Max(0, _file.Size - _position))];
        var total = 0;
        while (total < buffer.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var read = ReadPiece(buffer[total..]);
            total += read;
            _position += read;
        }

        return total;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int ReadPiece(Span<byte> buffer)
    {
        if (_file.Resident is { } resident)
        {
            if (_position < resident.Length)
            {
                var count = (int)Math.Min(buffer.Length, resident.Length - _position);
                resident.AsSpan((int)_position, count).CopyTo(buffer);
                return count;
            }

            return Missing(buffer);
        }

        if (_position >= _map.Length)
        {
            return Missing(buffer);
        }

        buffer = buffer[..(int)Math.Min(buffer.Length, _map.PieceLength(_position))];
        try
        {
            return _map.ReadPiece(_source, _position, buffer);
        }
        catch (IOException)
        {
            // Relu par petites zones, pour ne perdre que celles qui sont illisibles.
            for (var done = 0; done < buffer.Length;)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var zone = buffer.Slice(done, Math.Min(RetrySize, buffer.Length - done));
                try
                {
                    _map.ReadPiece(_source, _position + done, zone);
                }
                catch (IOException)
                {
                    Missing(zone);
                }

                done += zone.Length;
            }

            return buffer.Length;
        }
    }

    private int Missing(Span<byte> buffer)
    {
        buffer.Clear();
        _damaged = true;
        return buffer.Length;
    }
}

public static class DeletedFileMemory
{
    /// <summary>Mémoire occupée par un résultat, à peu près : un support piégé peut en donner de très gros.</summary>
    public static long MemoryCost(this DeletedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return 200 + ((long)(file.Folder.Length + file.Name.Length) * sizeof(char)) + (file.Extents.Count * 16L) + (file.Resident?.Length ?? 0);
    }
}
