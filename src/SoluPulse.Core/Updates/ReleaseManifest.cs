using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoluPulse.Core.Updates;

/// <summary>
/// Fiche d'une version, publiée et signée à côté de l'installeur avec la clé hors ligne de Solutech. Elle lie
/// le numéro de version au contenu exact du fichier : un vieil installeur, même bien signé, ne peut pas être
/// présenté comme une nouvelle version, et un compte GitHub volé ne suffit pas à diffuser un installeur.
/// </summary>
public sealed record ReleaseManifest(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("fichier")] string File,
    [property: JsonPropertyName("taille")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256)
{
    /// <summary>Distingue cette fiche des listes de détection, signées avec la même clé.</summary>
    public const string ExpectedType = "solupulse-version";

    public const string Suffix = ".json";
    public const string SignatureSuffix = ".json.sig";
    public const int MaxManifestBytes = 16 * 1024;
    public const long MaxInstallerBytes = 1024L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string FileName(Version version) => $"SoluPulse-{version.ToString(3)}-x64.msi";

    /// <summary>Le numéro de version est lu dans le nom du fichier, produit par la construction.</summary>
    public static ReleaseManifest Create(string installer)
    {
        var name = Path.GetFileName(installer);
        var parts = name.Split('-');
        if (parts.Length != 3 || !System.Version.TryParse(parts[1], out var version) || version.Build < 0 || name != FileName(version))
        {
            throw new ArgumentException($"Nom d'installeur inattendu : {name} (attendu : SoluPulse-1.2.3-x64.msi).", nameof(installer));
        }

        using var stream = System.IO.File.OpenRead(installer);
        return new ReleaseManifest(ExpectedType, version.ToString(3), name, stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }

    public string Serialize() => JsonSerializer.Serialize(this, Json) + "\n";

    /// <summary>Lit une fiche dont la signature est déjà vérifiée ; <c>null</c> si elle ne décrit pas cette version.</summary>
    public static ReleaseManifest? Read(byte[] content, Version expected)
    {
        try
        {
            return JsonSerializer.Deserialize<ReleaseManifest>(content, Json) is { Type: ExpectedType } manifest
                && System.Version.TryParse(manifest.Version, out var version)
                && version == expected
                && manifest.File == FileName(expected)
                && manifest.Size is > 0 and <= MaxInstallerBytes
                && manifest.Sha256 is { Length: 64 }
                ? manifest
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
