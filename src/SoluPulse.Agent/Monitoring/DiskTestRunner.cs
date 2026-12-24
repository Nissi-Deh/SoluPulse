using SoluPulse.Contracts;
using SoluPulse.Platform.Windows;

namespace SoluPulse.Agent.Monitoring;

/// <summary>Accès aux disques branchés, séparé du suivi des tests pour pouvoir vérifier celui-ci sans disque.</summary>
internal interface IDiskTestRunner
{
    ExternalDisk? Find(int number);

    Task<DiskTestOutcome> RunAsync(DiskTestKind kind, ExternalDisk disk, DiskVolume? volume, IProgress<double> progress, CancellationToken cancellationToken);
}

internal sealed class DiskTestRunner : IDiskTestRunner
{
    private const long WriteTestBytes = 1024L * 1024 * 1024;

    public ExternalDisk? Find(int number) => ExternalDisks.Find(number);

    public Task<DiskTestOutcome> RunAsync(DiskTestKind kind, ExternalDisk disk, DiskVolume? volume, IProgress<double> progress, CancellationToken cancellationToken) => kind switch
    {
        DiskTestKind.SurfaceRapide => Task.Run(() => DiskTests.ScanSurface(disk.Number, disk.Size, full: false, progress, cancellationToken), cancellationToken),
        DiskTestKind.SurfaceComplete => Task.Run(() => DiskTests.ScanSurface(disk.Number, disk.Size, full: true, progress, cancellationToken), cancellationToken),
        DiskTestKind.Ecriture => Task.Run(() => DiskTests.VerifyWrite(volume!.Letter, WriteTestBytes, progress, cancellationToken), cancellationToken),
        DiskTestKind.Capacite => Task.Run(() => DiskTests.VerifyWrite(volume!.Letter, null, progress, cancellationToken), cancellationToken),
        DiskTestKind.Fichiers => DiskTests.CheckFileSystemAsync(volume!.Letter, volume.FileSystem, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Test inconnu."),
    };
}
