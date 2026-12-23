using System.Text.Json;

namespace SoluPulse.Core.Updates;

/// <summary>Une version publiée de SoluPulse : numéro, page, installeur MSI et sa fiche signée s'ils existent.</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string? MsiUrl, bool Prerelease, string? ManifestUrl = null, string? SignatureUrl = null)
{
    /// <summary>SoluPulse peut tenter de l'installer lui-même : l'installeur est accompagné de sa fiche signée.</summary>
    public bool CanInstall => MsiUrl is not null && ManifestUrl is not null && SignatureUrl is not null;
}

/// <summary>Lecture de la liste des versions publiées sur GitHub (API « releases »).</summary>
public static class ReleaseFeed
{
    /// <summary>La version la plus récente publiée, préversions comprises (les versions non signées en sont).</summary>
    public static ReleaseInfo? Pick(JsonElement releases)
    {
        ReleaseInfo? best = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()
                || release.GetProperty("tag_name").GetString() is not { } tag
                || !Version.TryParse(tag.TrimStart('v', 'V'), out var version))
            {
                continue;
            }

            var files = release.TryGetProperty("assets", out var assets)
                ? assets.EnumerateArray().Select(a => (Name: a.GetProperty("name").GetString() ?? "", Url: a.GetProperty("browser_download_url").GetString())).ToList()
                : [];
            string? Asset(string suffix) => files.FirstOrDefault(a => a.Name.EndsWith("-x64.msi" + suffix, StringComparison.OrdinalIgnoreCase)).Url;
            var candidate = new ReleaseInfo(
                version, tag, release.GetProperty("html_url").GetString() ?? "", Asset(""), release.TryGetProperty("prerelease", out var pre) && pre.GetBoolean(),
                Asset(ReleaseManifest.Suffix), Asset(ReleaseManifest.SignatureSuffix));
            if (best is null || candidate.Version > best.Version)
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>Vrai pour un fichier joint à une version de ce dépôt GitHub, en HTTPS, et rien d'autre.</summary>
    public static bool IsOfficialDownload(string? url, string repository) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith($"/{repository}/releases/download/", StringComparison.OrdinalIgnoreCase);
}
