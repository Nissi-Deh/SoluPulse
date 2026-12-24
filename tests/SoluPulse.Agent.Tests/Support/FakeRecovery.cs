using SoluPulse.Agent.Monitoring;
using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Agent.Tests.Support;

/// <summary>Un seul support, en mémoire. Aucun disque du PC n'est lu.</summary>
internal sealed class FakeRecoveryPlatform : IRecoveryPlatform
{
    public const string Letter = "E:";

    public byte[] Data { get; set; } = [];

    public string Fingerprint { get; set; } = "A";

    public string Identity { get; set; } = "A";

    public bool Ssd { get; set; }

    public bool Locked { get; set; }

    public bool Plugged { get; set; } = true;

    /// <summary>Vide : Windows ne sait plus lire le support.</summary>
    public string FileSystem { get; set; } = "NTFS";

    /// <summary>Le support est retiré pendant une lecture.</summary>
    public bool Removed { get; set; }

    /// <summary>Appelé à chaque ouverture : le test peut échanger le support à ce moment.</summary>
    public Action? Opening { get; set; }

    public List<FakeSource> Opened { get; } = [];

    public IReadOnlyList<RecoverableVolume> List() => Plugged ? [new RecoverableVolume(Letter, "CLE", FileSystem, 1000, "Clé de test", true, Ssd, false, Locked, Fingerprint)] : [];

    public RecoverableVolume? Find(string letter) => List().FirstOrDefault(v => v.Letter == letter);

    public OpenedVolume Open(string letter)
    {
        Opening?.Invoke();
        if (!Plugged)
        {
            throw new FileNotFoundException("absent");
        }

        var source = new FakeSource(this, Data);
        lock (Opened)
        {
            Opened.Add(source);
        }

        return new OpenedVolume(source, Identity);
    }
}

internal sealed class FakeSource(FakeRecoveryPlatform platform, byte[] data) : IVolumeSource
{
    public bool Disposed { get; private set; }

    public long Length => data.Length;

    public int Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        if (platform.Removed)
        {
            throw new VolumeRemovedException();
        }

        var count = (int)Math.Clamp(data.Length - offset, 0, buffer.Length);
        data.AsSpan((int)Math.Min(offset, data.Length), count).CopyTo(buffer);
        return count;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Un analyseur dont le test choisit les résultats et la durée.</summary>
internal sealed class FakeScanner : IDeletedFileScanner
{
    private int _running;

    public bool Known { get; set; } = true;

    public IEnumerable<DeletedFile> Results { get; set; } = [];

    public Exception? Error { get; set; }

    /// <summary>La recherche attend ici après avoir donné ses résultats, ou son annulation.</summary>
    public ManualResetEventSlim Gate { get; } = new(initialState: true);

    public int Scans { get; private set; }

    public int MostAtOnce { get; private set; }

    public bool Recognizes(IVolumeSource source, CancellationToken cancellationToken) => Known;

    public void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken)
    {
        Scans++;
        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
        try
        {
            foreach (var file in Results)
            {
                if (!found(file))
                {
                    return;
                }
            }

            progress.Report(0.5);
            Gate.Wait(cancellationToken);
            if (Error is not null)
            {
                throw Error;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}
