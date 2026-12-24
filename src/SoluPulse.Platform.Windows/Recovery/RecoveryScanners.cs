namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>Analyseurs disponibles.</summary>
/// <param name="FileSystems">Essayés dans l'ordre : le premier qui reconnaît le support est utilisé.</param>
/// <param name="Content">Recherche approfondie, par le contenu ; <c>null</c> si elle n'est pas disponible.</param>
public sealed record RecoveryScanners(IReadOnlyList<IDeletedFileScanner> FileSystems, IDeletedFileScanner? Content)
{
    /// <summary>
    /// Recherche approfondie d'un support que Windows ne sait plus lire : même les fichiers « présents » d'après une table
    /// encore lisible y sont inaccessibles, donc tout est montré.
    /// </summary>
    public IDeletedFileScanner? UnreadableContent { get; init; }

    public static RecoveryScanners Default { get; } =
        new([new NtfsScanner(), new ExFatScanner(), new FatScanner()], new SignatureScanner()) { UnreadableContent = new SignatureScanner(showExisting: true) };
}
