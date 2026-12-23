using SoluPulse.Platform.Windows.Recovery;

namespace SoluPulse.Agent.Monitoring;

/// <summary>Un volume ouvert en lecture, et ce qui permet de le reconnaître à la prochaine ouverture.</summary>
internal sealed record OpenedVolume(IVolumeSource Source, string Identity);

/// <summary>Accès aux volumes, séparé de la recherche pour pouvoir vérifier celle-ci sans disque.</summary>
internal interface IRecoveryPlatform
{
    IReadOnlyList<RecoverableVolume> List();

    RecoverableVolume? Find(string letter);

    OpenedVolume Open(string letter);
}

internal sealed class RecoveryPlatform : IRecoveryPlatform
{
    public IReadOnlyList<RecoverableVolume> List() => RecoveryVolumes.List();

    public RecoverableVolume? Find(string letter) => RecoveryVolumes.Find(letter);

    public OpenedVolume Open(string letter)
    {
        var source = VolumeSource.Open(letter);
        try
        {
            return new OpenedVolume(source, source.ReadIdentity());
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }
}
