using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>
/// Le support a été débranché ou remplacé pendant la lecture. Ce n'est pas une <see cref="IOException"/> :
/// un analyseur qui saute les secteurs illisibles continuerait sur tout un support absent.
/// </summary>
public sealed class VolumeRemovedException : Exception
{
    private const string Text = "Le support a été débranché pendant la lecture.";

    public VolumeRemovedException()
        : base(Text)
    {
    }

    public VolumeRemovedException(string message)
        : base(message)
    {
    }

    public VolumeRemovedException(Exception innerException)
        : base(Text, innerException)
    {
    }

    public VolumeRemovedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Volume lu en brut, ouvert en lecture seule. C'est toujours le volume, jamais le disque physique : un volume
/// BitLocker déverrouillé donne alors son contenu en clair. Windows n'accepte que des lectures alignées sur le
/// secteur ; l'alignement et un petit cache sont gérés ici.
/// </summary>
public sealed class VolumeSource : IVolumeSource
{
    internal const int BlockSize = 64 * 1024;
    private const int MaxRead = 1024 * 1024;
    private const int CachedBlocks = 16;
    private const int MaxBadBlocks = 10_000;
    private const int MaxSector = 64 * 1024;

    /// <summary>Octets du premier secteur que Windows modifie pendant l'usage : volume « sale » (FAT, exFAT), pourcentage occupé (exFAT).</summary>
    private static readonly int[] ChangingBootBytes = [0x25, 0x41, 0x6A, 0x6B, 0x70];

    private readonly Lock _gate = new();
    private readonly SafeFileHandle _handle;
    private readonly int _sector;
    private readonly byte[] _buffer;
    private readonly int _aligned;
    private readonly CachedBlock[] _cache = new CachedBlock[CachedBlocks];
    private readonly HashSet<long> _badBlocks = [];
    private long _clock;

    internal VolumeSource(SafeFileHandle handle, long length, int sector)
    {
        if (length <= 0 || sector is < 512 or > MaxSector || !int.IsPow2(sector))
        {
            throw new IOException("La taille du support n'a pas pu être lue.");
        }

        _handle = handle;
        _sector = sector;
        Length = length;

        // Certains pilotes exigent aussi une adresse alignée en mémoire : le tampon est fixe.
        _buffer = GC.AllocateUninitializedArray<byte>(MaxRead + MaxSector, pinned: true);
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0);
        _aligned = (int)((MaxSector - (address % MaxSector)) % MaxSector);
    }

    public long Length { get; }

    /// <param name="letter">« E: », rien d'autre.</param>
    /// <exception cref="IOException">Support absent ou illisible.</exception>
    /// <exception cref="UnauthorizedAccessException">Le compte n'est pas administrateur.</exception>
    public static VolumeSource Open(string letter)
    {
        if (!ExternalDisks.IsDriveLetter(letter))
        {
            throw new ArgumentException("Lettre de volume invalide.", nameof(letter));
        }

        var handle = File.OpenHandle($@"\\.\{letter}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            DeviceIo.AllowReadToTheEnd(handle);
            return new VolumeSource(handle, DeviceIo.VolumeLength(handle) ?? 0, DeviceIo.SectorSize(handle) ?? 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reconnaît le support par ce handle, sans repasser par sa lettre : le premier secteur contient le numéro
    /// donné au formatage.
    /// </summary>
    /// <returns>Vide si ce secteur est illisible : deux supports abîmés de même taille se ressembleraient.</returns>
    public string ReadIdentity()
    {
        var boot = new byte[512];
        try
        {
            Read(0, boot);
        }
        catch (IOException)
        {
            return "";
        }

        foreach (var position in ChangingBootBytes)
        {
            boot[position] = 0;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Length}-{Convert.ToHexString(SHA256.HashData(boot))}");
    }

    public int Read(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            if (offset >= Length)
            {
                return 0;
            }

            buffer = buffer[..(int)Math.Min(buffer.Length, Length - offset)];
            var total = 0;
            while (total < buffer.Length)
            {
                var rest = buffer[total..];
                var read = rest.Length >= BlockSize ? ReadSectors(offset + total, rest) : ReadCached(offset + total, rest);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _handle.Dispose();
        }
    }

    private int ReadCached(long offset, Span<byte> target)
    {
        var number = offset / BlockSize;
        var start = (int)(offset % BlockSize);
        target = target[..Math.Min(target.Length, BlockSize - start)];
        if (_badBlocks.Contains(number))
        {
            return ReadSectors(offset, target);
        }

        ref var oldest = ref _cache[0];
        foreach (ref var block in _cache.AsSpan())
        {
            if (block.Data is not null && block.Number == number)
            {
                block.LastUse = ++_clock;
                return Copy(block, start, target);
            }

            if (block.LastUse < oldest.LastUse)
            {
                oldest = ref block;
            }
        }

        int length;
        try
        {
            length = ReadRaw(number * BlockSize, BlockSize);
        }
        catch (IOException)
        {
            // Un secteur voisin illisible ne doit pas faire perdre celui qui est demandé.
            if (_badBlocks.Count >= MaxBadBlocks)
            {
                _badBlocks.Clear();
            }

            _badBlocks.Add(number);
            return ReadSectors(offset, target);
        }

        oldest.Data ??= new byte[BlockSize];
        _buffer.AsSpan(_aligned, length).CopyTo(oldest.Data);
        oldest.Number = number;
        oldest.Length = length;
        oldest.LastUse = ++_clock;
        return Copy(oldest, start, target);
    }

    private static int Copy(in CachedBlock block, int start, Span<byte> target)
    {
        var count = Math.Clamp(block.Length - start, 0, target.Length);
        block.Data.AsSpan(start, count).CopyTo(target);
        return count;
    }

    /// <summary>Lit seulement les secteurs qui contiennent la plage demandée, 1 Mo au plus.</summary>
    private int ReadSectors(long offset, Span<byte> target)
    {
        var skip = (int)(offset % _sector);
        var wanted = (int)Math.Min(MaxRead, ((long)skip + target.Length + _sector - 1) / _sector * _sector);
        var count = Math.Clamp(ReadRaw(offset - skip, wanted) - skip, 0, target.Length);
        _buffer.AsSpan(_aligned + skip, count).CopyTo(target);
        return count;
    }

    private int ReadRaw(long offset, int length)
    {
        try
        {
            return RandomAccess.Read(_handle, _buffer.AsSpan(_aligned, length), offset);
        }
        catch (IOException ex) when (DiskTests.IsUnplugged(ex, () => true) || (ex.HResult & 0xFFFF) is 21 or 1110)
        {
            // 21 et 1110 : carte retirée de son lecteur, qui lui reste branché.
            throw new VolumeRemovedException(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException("Lecture refusée par Windows.", ex);
        }
    }

    private struct CachedBlock
    {
        public long Number;
        public byte[]? Data;
        public int Length;
        public long LastUse;
    }
}
