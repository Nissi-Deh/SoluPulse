using System.Buffers;
using System.Collections.Frozen;
using System.Text;

namespace SoluPulse.Agent.Monitoring;

/// <summary>
/// Noms et dossiers lus sur un support qui n'est pas de confiance. L'application crée des fichiers avec ces noms :
/// ils ne doivent ni sortir du dossier choisi, ni viser un autre flux, ni tromper sur l'extension.
/// </summary>
internal static class RecoveryText
{
    public const int MaxName = 255;
    public const int MaxFolder = 1024;
    public const string Photos = "photos", Videos = "videos", Music = "musique", Documents = "documents", Others = "autres";

    /// <summary>Caractères interdits par Windows, et marques invisibles qui inversent le sens du texte.</summary>
    private static readonly SearchValues<char> Forbidden = SearchValues.Create(
    [
        .. Enumerable.Range(0, 32).Select(i => (char)i), '\\', '/', ':', '*', '?', '"', '<', '>', '|', '\u007F',
        '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069',
    ]);

    private static readonly FrozenDictionary<string, string> Categories = new[]
    {
        (Photos, "jpg jpeg jpe jfif png gif bmp tif tiff webp heic heif avif svg psd raw cr2 cr3 nef arw dng orf rw2 raf"),
        (Videos, "mp4 m4v mov avi mkv wmv webm mpg mpeg mts m2ts 3gp 3g2 flv vob ts"),
        (Music, "mp3 wav flac aac m4a ogg oga opus wma aif aiff mid midi amr"),
        (Documents, "pdf doc docx docm dot dotx rtf odt txt md xls xlsx xlsm xlsb ods csv ppt pptx pptm pps ppsx odp pub vsd vsdx one epub msg eml pst"),
    }.SelectMany(c => c.Item2.Split(' ').Select(e => (Extension: e, Category: c.Item1))).ToFrozenDictionary(e => e.Extension, e => e.Category, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> ByExtension = Categories.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Noms que Windows réserve à ses périphériques, quelle que soit l'extension.</summary>
    private static readonly FrozenSet<string> Reserved = new[] { "CON", "PRN", "AUX", "NUL" }
        .Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" }))
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> Known = new[] { Photos, Videos, Music, Documents, Others }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsCategory(string value) => Known.Contains(value);

    public static string Category(string name) =>
        ByExtension.TryGetValue(Path.GetExtension(name.AsSpan()).TrimStart('.'), out var category) ? category : Others;

    public static string CleanName(string name)
    {
        var text = Clean(name.AsSpan());
        if (Reserved.Contains(text.Split('.')[0].TrimEnd()))
        {
            text = "_" + text;
        }

        if (text.Length <= MaxName)
        {
            return text;
        }

        // L'extension est gardée : c'est elle qui permet d'ouvrir le fichier.
        var extension = Path.GetExtension(text);
        extension = extension.Length <= 16 ? extension : "";
        return Cut(text, MaxName - extension.Length).TrimEnd('.', ' ') + extension;
    }

    /// <returns>« E:\Photos\Vacances », ou vide si le dossier est inconnu.</returns>
    public static string CleanFolder(string letter, string folder)
    {
        if (folder.Length == 0)
        {
            return "";
        }

        var path = new StringBuilder(letter).Append('\\');
        foreach (var range in folder.AsSpan().SplitAny('\\', '/'))
        {
            var part = folder.AsSpan(range);
            if (part.IsEmpty)
            {
                continue;
            }

            if (path[^1] != '\\')
            {
                path.Append('\\');
            }

            path.Append(Clean(part));
            if (path.Length > MaxFolder)
            {
                return Cut(path.ToString(), MaxFolder - 1) + "…";
            }
        }

        return path.ToString();
    }

    private static string Clean(ReadOnlySpan<char> text)
    {
        // Windows retire les points et les espaces de la fin : « .. » et « . » disparaissent ici aussi.
        text = text.TrimEnd(". ");
        if (text.IsEmpty)
        {
            return "_";
        }

        if (!text.ContainsAny(Forbidden) && IsWellFormed(text))
        {
            return new string(text);
        }

        var clean = text.ToArray();
        for (var i = 0; i < clean.Length; i++)
        {
            if (char.IsHighSurrogate(clean[i]) && i + 1 < clean.Length && char.IsLowSurrogate(clean[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(clean[i]) || Forbidden.Contains(clean[i]))
            {
                clean[i] = '_';
            }
        }

        return new string(clean);
    }

    private static bool IsWellFormed(ReadOnlySpan<char> text) => !text.ContainsAnyInRange('\uD800', '\uDFFF');

    /// <summary>Coupe sans séparer les deux moitiés d'un caractère.</summary>
    private static string Cut(string text, int length) => text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
}
