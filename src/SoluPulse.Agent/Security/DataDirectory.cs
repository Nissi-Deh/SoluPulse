using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SoluPulse.Agent.Security;

/// <summary>
/// Dossier de données du service. Tout compte peut créer un dossier dans %ProgramData% : celui de SoluPulse
/// n'est donc repris que s'il appartient à SYSTEM ou aux administrateurs. Sinon il est mis de côté, renommé
/// sans être supprimé, et le service repart d'un dossier neuf. Il en va de même pour ce qu'il contient.
/// </summary>
/// <param name="trustedOwners">Propriétaires acceptés ; remplacés dans les tests, qui ne tournent pas en SYSTEM.</param>
internal sealed class DataDirectory(string path, IReadOnlyCollection<SecurityIdentifier> trustedOwners, TimeProvider time)
{
    private const int MaxAttempts = 3;

    /// <summary>
    /// Ces dossiers gardent des fichiers venus d'ailleurs, avec leurs propriétaires d'origine. Le service ne
    /// s'appuie sur leur contenu que par des chemins inscrits dans sa base.
    /// </summary>
    private static readonly string[] ForeignContent = ["Quarantaine", "Sauvegardes", "dism-travail"];

    private readonly List<string> _setAside = [];

    /// <returns>Ce qui a été mis de côté, à signaler dans le journal technique.</returns>
    public IReadOnlyList<string> Prepare(DirectorySecurity security)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (Exists(path) && !IsTrusted(path))
            {
                SetAside(path);
            }

            // Créé directement avec ses droits : personne ne peut y écrire entre la création et la protection.
            new DirectoryInfo(path).Create(security);
            if (IsTrusted(path))
            {
                break;
            }

            if (attempt == MaxAttempts)
            {
                throw new IOException($"Le dossier de données {path} est sans cesse remplacé par un autre compte : le service ne démarre pas.");
            }
        }

        // Le dossier est à nous : ses droits d'abord, puis son contenu, que plus personne d'autre ne peut changer.
        new DirectoryInfo(path).SetAccessControl(security);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path).ToList())
        {
            if (!Path.GetFileName(entry).Contains(SetAsideMark, StringComparison.Ordinal) && !IsTrustedTree(entry))
            {
                SetAside(entry);
            }
        }

        return _setAside;
    }

    private const string SetAsideMark = ".ecarte-";

    private bool IsTrustedTree(string entry)
    {
        if (!IsTrusted(entry))
        {
            return false;
        }

        return !Directory.Exists(entry)
            || ForeignContent.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)
            || Directory.EnumerateFileSystemEntries(entry).All(IsTrustedTree);
    }

    /// <summary>Un vrai fichier ou dossier, pas un lien, dont le propriétaire est accepté. Au moindre doute, non.</summary>
    private bool IsTrusted(string entry)
    {
        try
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            FileSystemSecurity security = attributes.HasFlag(FileAttributes.Directory)
                ? new DirectoryInfo(entry).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(entry).GetAccessControl(AccessControlSections.Owner);
            return security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && trustedOwners.Contains(owner);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool Exists(string entry)
    {
        try
        {
            _ = File.GetAttributes(entry); // Voit aussi un lien dont la cible n'existe pas.
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Renommer un lien déplace le lien, jamais sa cible.</summary>
    private void SetAside(string entry)
    {
        var target = $"{entry}{SetAsideMark}{time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{_setAside.Count}";
        if (File.GetAttributes(entry).HasFlag(FileAttributes.Directory))
        {
            Directory.Move(entry, target);
        }
        else
        {
            File.Move(entry, target);
        }

        _setAside.Add(target);
    }
}
