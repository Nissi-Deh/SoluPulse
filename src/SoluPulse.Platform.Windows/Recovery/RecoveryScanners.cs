namespace SoluPulse.Platform.Windows.Recovery;

/// <summary>Analyseurs disponibles.</summary>
/// <param name="FileSystems">Essayés dans l'ordre : le premier qui reconnaît le support est utilisé.</param>
/// <param name="Content">Recherche approfondie, par le contenu ; <c>null</c> si elle n'est pas disponible.</param>
public sealed record RecoveryScanners(IReadOnlyList<IDeletedFileScanner> FileSystems, IDeletedFileScanner? Content)
{
    public static RecoveryScanners Default { get; } = new([new NtfsScanner(), new ExFatScanner(), new FatScanner()], new SignatureScanner());
}
