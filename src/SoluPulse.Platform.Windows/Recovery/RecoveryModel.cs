namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>Support lu en brut, sans jamais y écrire. Les analyseurs ne connaissent que lui : une image en mémoire suffit aux tests.</summary>
public interface IVolumeSource : IDisposable
{
    long Length { get; }

    /// <summary>Lit à partir de <paramref name="offset"/>, sans contrainte d'alignement.</summary>
    /// <returns>Nombre d'octets lus ; moins que demandé seulement à la fin du support.</returns>
    /// <exception cref="IOException">Secteur illisible.</exception>
    int Read(long offset, Span<byte> buffer);
}

public enum RecoveryChance
{
    /// <summary>L'emplacement du fichier est toujours libre.</summary>
    Bonne,

    /// <summary>Une partie a été réutilisée, ou l'emplacement est supposé.</summary>
    Partielle,

    /// <summary>Contenu réécrit, ou effacé par le SSD.</summary>
    Perdu,
}

/// <summary>Morceau de fichier sur le support, en octets. <paramref name="Offset"/> vaut -1 pour un trou, lu comme des zéros.</summary>
public readonly record struct Extent(long Offset, long Length);

/// <summary>Fichier supprimé. Son contenu est soit <paramref name="Extents"/>, soit <paramref name="Resident"/> (petit fichier rangé dans la MFT).</summary>
public sealed record DeletedFile(
    string Folder,
    string Name,
    long Size,
    DateTimeOffset? ModifiedAt,
    RecoveryChance Chance,
    IReadOnlyList<Extent> Extents,
    byte[]? Resident = null)
{
    /// <summary>Une partie de sa place était déjà reprise par un fichier présent, ou rien ne permettait de le savoir.</summary>
    public bool Reused { get; init; }

    /// <summary>Trouvé par son contenu sur un support dont le système de fichiers est illisible : il est peut-être encore présent.</summary>
    public bool MayExist { get; init; }
}

/// <summary>Cherche les fichiers supprimés d'un système de fichiers, ou par leur contenu.</summary>
public interface IDeletedFileScanner
{
    /// <summary>Le support contient-il ce que cet analyseur sait lire ? Ne lève rien sur un contenu quelconque.</summary>
    bool Recognizes(IVolumeSource source, CancellationToken cancellationToken);

    /// <param name="found">Appelé pour chaque fichier ; rend <c>false</c> pour arrêter, la limite étant atteinte.</param>
    /// <param name="progress">De 0 à 1.</param>
    void Scan(IVolumeSource source, Func<DeletedFile, bool> found, IProgress<double> progress, CancellationToken cancellationToken);
}
