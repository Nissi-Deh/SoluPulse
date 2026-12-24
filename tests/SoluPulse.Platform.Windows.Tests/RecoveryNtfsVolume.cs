using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Un support en mémoire, avec des secteurs illisibles au choix.</summary>
internal sealed class NtfsTestVolume(byte[] data) : IVolumeSource
{
    public const int Sector = 512;

    public HashSet<long> BadSectors { get; } = [];

    public long BytesRead { get; private set; }

    public long Length => data.Length;

    public int Read(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var count = (int)Math.Clamp(data.Length - offset, 0, buffer.Length);
        if (count > 0 && BadSectors.Any(s => s >= offset / Sector && s <= (offset + count - 1) / Sector))
        {
            throw new IOException("Secteur illisible.");
        }

        data.AsSpan((int)Math.Min(offset, data.Length), count).CopyTo(buffer);
        BytesRead += count;
        return count;
    }

    public void Dispose()
    {
    }
}
