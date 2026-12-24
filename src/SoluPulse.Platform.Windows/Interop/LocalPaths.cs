namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Chemins écrits par un utilisateur (registre, raccourcis, réglages) et lus par un service SYSTEM. Un
/// chemin réseau enverrait l'identité du PC à un autre ordinateur, et un lien mènerait ailleurs : le texte
/// est vérifié avant tout accès, puis chaque dossier traversé.
/// </summary>
internal static class LocalPaths
{
    /// <summary>
    /// Le chemin s'il désigne un disque fixe de ce PC, sinon <c>null</c> (réseau, \\?\, \\.\, clé USB,
    /// chemin relatif ou invalide). Rien n'est lu sur le disque.
    /// </summary>
    /// <param name="path">Chemin tel qu'il a été trouvé.</param>
    /// <param name="driveType">Type d'un lecteur « C:\ » ; celui de Windows par défaut.</param>
    public static string? Fixed(string? path, Func<string, DriveType>? driveType = null)
    {
        if (Normalize(path) is not { } local)
        {
            return null;
        }

        return (driveType ?? (root => new DriveInfo(root).DriveType))(local[..3]) == DriveType.Fixed ? local : null;
    }

    /// <summary>
    /// Met en forme un chemin « C:\dossier\fichier », ou <c>null</c> si c'en est un autre genre. Travail sur
    /// le texte seulement : <see cref="Path.GetFullPath(string)"/> peut interroger le disque.
    /// </summary>
    public static string? Normalize(string? path)
    {
        var text = path?.Trim().Replace('/', '\\') ?? "";
        if (text.Length is < 3 or > 32_000 || !char.IsAsciiLetter(text[0]) || text[1] != ':' || text[2] != '\\')
        {
            return null;
        }

        var segments = text[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s is "." or ".." || s.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            ? null
            : char.ToUpperInvariant(text[0]) + @":\" + string.Join('\\', segments);
    }

    /// <summary>
    /// Vrai si un élément du chemin est un lien, faux si aucun ne l'est, <c>null</c> si le chemin n'existe pas
    /// ou n'est pas lisible. Les éléments sont examinés du premier au dernier : aucun lien n'est suivi.
    /// </summary>
    public static bool? HasLink(string path)
    {
        var current = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(current))
        {
            return null;
        }

        try
        {
            foreach (var segment in path[current.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment is "." or "..")
                {
                    return null;
                }

                current = Path.Combine(current, segment);
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Un dossier qui existe, sans passer par un lien.</summary>
    public static bool IsDirectory(string path) => HasLink(path) == false && Directory.Exists(path);

    /// <summary>Un fichier qui existe, sans passer par un lien.</summary>
    public static bool IsFile(string path) => HasLink(path) == false && File.Exists(path);

    /// <summary>
    /// Les fichiers ou dossiers d'un dossier, liens exclus et nombre limité. Une erreur en cours de lecture
    /// (disque abîmé, dossier interdit) garde ce qui a déjà été lu.
    /// </summary>
    public static IReadOnlyList<string> List(string folder, string pattern, int maximum, bool directories = false, int depth = 0)
    {
        var found = new List<string>();
        if (!IsDirectory(folder))
        {
            return found;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = depth > 0,
            MaxRecursionDepth = depth,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        try
        {
            var entries = directories ? Directory.EnumerateDirectories(folder, pattern, options) : Directory.EnumerateFiles(folder, pattern, options);
            found.AddRange(entries.Take(maximum));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // AddRange ajoute un à un : le début de la liste est déjà là.
        }

        return found;
    }
}
