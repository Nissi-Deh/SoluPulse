using System.Globalization;
using System.Text;

namespace SoluPulse.Desktop.Services;

/// <summary>
/// Noms des fichiers récupérés. Ils viennent d'un support qui n'est pas de confiance : un nom peut contenir « .. »,
/// un chemin complet, un nom réservé par Windows ou un caractère qui retourne le texte à l'affichage
/// et fait passer un programme pour une photo. Rien de tout cela n'atteint le disque ni l'écran.
/// </summary>
public static class RecoveryNames
{
    public const string Unnamed = "sans nom";

    private const int LongestName = 150;
    private const int LongestFolder = 80;
    private const int ShortestName = 40;
    private const int DeepestFolder = 32;

    /// <summary>Au-delà, certains programmes de Windows n'ouvrent plus le fichier.</summary>
    private const int LongestPath = 240;

    private static readonly DeviceNames Reserved = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$"],
        ["COM", "LPT"]);

    /// <summary>Nom utilisable tel quel dans un dossier de Windows ; jamais vide, jamais un chemin.</summary>
    public static string File(string? raw) => Clean(raw, LongestName);

    /// <summary>Dossiers d'origine, du plus haut au plus bas. « .. », les lettres de lecteur et les morceaux vides sont retirés.</summary>
    public static IReadOnlyList<string> Folders(string? raw)
    {
        var folders = new List<string>();
        foreach (var part in (raw ?? "").Split('\\', '/'))
        {
            var visible = Visible(part);
            var drive = folders.Count == 0 && visible.Length == 2 && visible[1] == ':';
            if (!drive && visible.Trim('.', ' ').Length > 0 && folders.Count < DeepestFolder)
            {
                folders.Add(Clean(part, LongestFolder));
            }
        }

        return folders;
    }

    /// <summary>
    /// Où écrire un fichier sous <paramref name="root"/>. Si le chemin complet serait trop long, les dossiers les plus
    /// profonds sont abandonnés, puis le nom est raccourci en gardant son extension.
    /// </summary>
    public static (IReadOnlyList<string> Folders, string Name) Place(string root, string? folder, string? name)
    {
        var folders = Folders(folder).ToList();
        var file = File(name);
        var room = LongestPath - root.Length - 1;
        while (folders.Count > 0 && folders.Sum(f => f.Length + 1) + file.Length > room)
        {
            folders.RemoveAt(folders.Count - 1);
        }

        return (folders, Shorten(file, Math.Max(ShortestName, room)));
    }

    /// <summary>« photo.jpg » devient « photo (2).jpg ».</summary>
    public static string Numbered(string name, int number)
    {
        var extension = Extension(name);
        return string.Create(CultureInfo.InvariantCulture, $"{name[..^extension.Length]} ({number}){extension}");
    }

    /// <summary>Premier nom libre : le nom lui-même, puis « nom (2) », « nom (3) »…</summary>
    public static string Free(string name, Func<string, bool> taken)
    {
        var candidate = name;
        for (var number = 2; taken(candidate); number++)
        {
            candidate = Numbered(name, number);
        }

        return candidate;
    }

    /// <summary>Le chemin est-il bien sous le dossier choisi ? Dernière vérification avant d'écrire.</summary>
    public static bool IsInside(string root, string path)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    private static string Clean(string? raw, int longest)
    {
        var builder = new StringBuilder();
        foreach (var c in Visible(raw))
        {
            builder.Append(c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' or '\uFFFD' ? '_' : c);
        }

        // Windows ignore les points et les espaces à la fin d'un nom : « rapport.pdf. » et « .. » mèneraient ailleurs.
        var name = Shorten(builder.ToString().TrimStart().TrimEnd(TrailingCharacters), longest);
        if (name.Length == 0)
        {
            return Unnamed;
        }

        return Reserved.Matches(name) ? "_" + name : name;
    }

    private static char[] TrailingCharacters { get; } = ['.', ' ', '\u00A0', '\u2007', '\u202F', '\u3000'];

    /// <summary>Sans les caractères invisibles : contrôle, sens d'écriture, séparateurs de ligne, moitiés de caractère.</summary>
    private static string Visible(string? raw)
    {
        var builder = new StringBuilder();
        foreach (var rune in (raw ?? "").EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    private static string Extension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 && name.Length - dot <= 16 ? name[dot..] : "";
    }

    private static string Shorten(string name, int longest)
    {
        if (name.Length <= longest)
        {
            return name;
        }

        var extension = Extension(name);
        var length = longest - extension.Length;
        if (char.IsHighSurrogate(name[length - 1]))
        {
            length--;
        }

        return name[..length].TrimEnd(TrailingCharacters) + extension;
    }

    /// <summary>Noms que Windows réserve à des périphériques, avec ou sans extension : « nul.txt », « COM1 », « lpt² ».</summary>
    private sealed class DeviceNames(string[] names, string[] ports)
    {
        public bool Matches(string name)
        {
            var stem = name.Split('.')[0].TrimEnd();
            return names.Contains(stem, StringComparer.OrdinalIgnoreCase)
                || (stem.Length == 4 && ports.Any(p => stem.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
        }
    }
}
