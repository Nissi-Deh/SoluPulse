namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Un contenu rangé en morceaux sur le support, lu comme s'il était d'un seul tenant. Les morceaux viennent du
/// support : ceux qui sont impossibles sont écartés ici, pour tous les analyseurs.
/// </summary>
internal sealed class ExtentMap
{
    private readonly List<Extent> _extents = [];
    private readonly List<long> _starts = [];

    private readonly long _limit;

    /// <param name="limit">Taille du contenu : rien n'est lu au-delà.</param>
    public ExtentMap(IEnumerable<Extent> extents, long limit)
    {
        _limit = limit;
        foreach (var extent in extents)
        {
            Append(extent);
        }
    }

    public long Length { get; private set; }

    public int Count => _extents.Count;

    /// <summary>Ajoute la suite du contenu.</summary>
    public void Append(Extent extent)
    {
        var length = Math.Min(extent.Length, _limit - Length);
        if (length <= 0)
        {
            return;
        }

        _extents.Add(extent with { Length = length });
        _starts.Add(Length);
        Length += length;
    }

    /// <summary>Ce qui reste du morceau qui contient cette position ; 0 à la fin du contenu.</summary>
    public long PieceLength(long position)
    {
        if (position < 0 || position >= Length)
        {
            return 0;
        }

        var index = IndexOf(position);
        return _starts[index] + _extents[index].Length - position;
    }

    /// <summary>Lit au plus jusqu'à la fin du morceau qui contient <paramref name="position"/> ; 0 à la fin du contenu.</summary>
    /// <exception cref="IOException">Secteur illisible.</exception>
    public int ReadPiece(IVolumeSource source, long position, Span<byte> buffer)
    {
        if (position < 0 || position >= Length || buffer.IsEmpty)
        {
            return 0;
        }

        var index = IndexOf(position);
        var extent = _extents[index];
        var inside = position - _starts[index];
        buffer = buffer[..(int)Math.Min(buffer.Length, extent.Length - inside)];
        if (extent.Offset < 0)
        {
            buffer.Clear();
            return buffer.Length;
        }

        if (extent.Offset > source.Length - inside - buffer.Length)
        {
            throw new IOException("Emplacement en dehors du support.");
        }

        return source.Read(extent.Offset + inside, buffer) == buffer.Length ? buffer.Length : throw new IOException("Fin du support atteinte trop tôt.");
    }

    /// <summary>Remplit tout le tampon, ou rend <c>false</c> si le contenu est plus court.</summary>
    /// <exception cref="IOException">Secteur illisible.</exception>
    public bool TryRead(IVolumeSource source, long position, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            var read = ReadPiece(source, position, buffer);
            if (read == 0)
            {
                return false;
            }

            position += read;
            buffer = buffer[read..];
        }

        return true;
    }

    private int IndexOf(long position)
    {
        var found = _starts.BinarySearch(position);
        return found >= 0 ? found : ~found - 1;
    }
}
