using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoluPulse.Core.Updates;
using SoluPulse.Platform.Windows.Collectors;

namespace SoluPulse.Platform.Windows.Tests;

[Collection("Listes de détection")]
public sealed class ThreatListTests : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose()
    {
        ThreatLists.Reset();
        _key.Dispose();
    }

    private string PublicKey => _key.ExportSubjectPublicKeyInfoPem();

    private (byte[] Content, string Signature) Signed(ThreatListData data)
    {
        var content = Encoding.UTF8.GetBytes(ThreatLists.Serialize(data));
        return (content, Convert.ToBase64String(_key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    private static ThreatListData Newer() => ThreatLists.Builtin with
    {
        Version = 2,
        Software = [.. ThreatLists.Builtin.Software, new SoftwareEntry("Notepad++", "8.8.2", "faille de l'installeur (CVE-2025-49144)")],
    };

    [Fact]
    public void ASignedNewerListIsAppliedAndUsedByTheDetection()
    {
        var (content, signature) = Signed(Newer());

        Assert.True(ThreatLists.TryApply(content, signature, PublicKey, out _));
        Assert.Equal(2, ThreatLists.Current.Version);
        Assert.Contains(VulnerableSoftware.Find([new("Notepad++ (64-bit x64)", "8.7.0", "Don Ho")]), f => f.StartsWith("Notepad++", StringComparison.Ordinal));
    }

    [Fact]
    public void AModifiedListIsRefused()
    {
        var (content, signature) = Signed(Newer());
        content[^5] ^= 1;

        Assert.False(ThreatLists.TryApply(content, signature, PublicKey, out var reason));
        Assert.Equal("signature invalide", reason);
        Assert.Equal(1, ThreatLists.Current.Version);
    }

    [Fact]
    public void AListSignedByAnotherKeyIsRefused()
    {
        var (content, signature) = Signed(Newer());

        Assert.False(ThreatLists.TryApply(content, signature, ThreatLists.PublicKeyPem, out _));
    }

    [Fact]
    public void AnOlderOrInvalidListIsRefused()
    {
        var (old, oldSignature) = Signed(ThreatLists.Builtin);
        var (bad, badSignature) = Signed(Newer() with { Software = [new SoftwareEntry("X", "pas une version", "faille")] });

        Assert.False(ThreatLists.TryApply(old, oldSignature, PublicKey, out var reason));
        Assert.Equal("pas plus récente que la liste en service", reason);
        Assert.False(ThreatLists.TryApply(bad, badSignature, PublicKey, out _));
    }

    [Fact]
    public void ThePublishedListIsSignedWithTheEmbeddedKey()
    {
        var folder = AppContext.BaseDirectory;
        while (folder is not null && !Directory.Exists(Path.Combine(folder, "data")))
        {
            folder = Path.GetDirectoryName(folder);
        }

        Assert.NotNull(folder);
        var file = Path.Combine(folder, "data", ThreatLists.FileName);
        Assert.True(ThreatLists.Verify(File.ReadAllBytes(file), File.ReadAllText(file + ".sig"), ThreatLists.PublicKeyPem));
    }

    [Fact]
    public void PicksTheNewestPublishedVersionWithItsInstaller()
    {
        using var releases = JsonDocument.Parse("""
            [
              { "tag_name": "v1.2.0", "draft": true, "prerelease": false, "html_url": "https://github.com/x/r/1.2.0", "assets": [] },
              { "tag_name": "v1.1.0", "draft": false, "prerelease": true, "html_url": "https://github.com/x/r/1.1.0",
                "assets": [ { "name": "SoluPulse-Setup-1.1.0.exe", "browser_download_url": "https://x/setup.exe" },
                            { "name": "SoluPulse-1.1.0-x64.msi", "browser_download_url": "https://x/1.1.0.msi" } ] },
              { "tag_name": "v1.0.0", "draft": false, "prerelease": false, "html_url": "https://github.com/x/r/1.0.0", "assets": [] }
            ]
            """);

        var latest = ReleaseFeed.Pick(releases.RootElement)!;

        Assert.Equal(new Version(1, 1, 0), latest.Version);
        Assert.Equal("https://x/1.1.0.msi", latest.MsiUrl);
        Assert.True(latest.Prerelease);
        Assert.False(latest.CanInstall); // Sans fiche signée, l'installation automatique n'est pas proposée.
    }

    [Theory]
    [InlineData("https://github.com/Nissi-Deh/SoluPulse/releases/download/v1.1.0/a.msi", true)]
    [InlineData("http://github.com/Nissi-Deh/SoluPulse/releases/download/v1.1.0/a.msi", false)]
    [InlineData("https://github.com.pirate.example/Nissi-Deh/SoluPulse/releases/download/v1.1.0/a.msi", false)]
    [InlineData("https://github.com@pirate.example/Nissi-Deh/SoluPulse/releases/download/v1.1.0/a.msi", false)]
    [InlineData("https://github.com/Nissi-Deh/SoluPulse/releases/download/../../../../autre/depot/a.msi", false)]
    [InlineData("https://github.com/Nissi-Deh/SoluPulse-faux/releases/download/v1.1.0/a.msi", false)]
    [InlineData("https://github.com:8443/Nissi-Deh/SoluPulse/releases/download/v1.1.0/a.msi", false)]
    [InlineData(null, false)]
    public void OnlyFilesOfThisRepositoryAreDownloaded(string? url, bool expected)
    {
        Assert.Equal(expected, ReleaseFeed.IsOfficialDownload(url, "Nissi-Deh/SoluPulse"));
    }

    [Fact]
    public void TheManifestDescribesOneExactInstaller()
    {
        var folder = Directory.CreateTempSubdirectory("solupulse-fiche-");
        try
        {
            var msi = Path.Combine(folder.FullName, "SoluPulse-1.2.3-x64.msi");
            File.WriteAllText(msi, "abc");
            var manifest = ReleaseManifest.Create(msi);
            var content = System.Text.Encoding.UTF8.GetBytes(manifest.Serialize());

            Assert.Equal(3, manifest.Size);
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", manifest.Sha256);
            Assert.Equal(manifest, ReleaseManifest.Read(content, new Version(1, 2, 3)));

            // Une vieille fiche bien signée ne peut pas accompagner une version plus récente.
            Assert.Null(ReleaseManifest.Read(content, new Version(1, 3, 0)));

            // La même clé signe les listes : l'une ne passe jamais pour l'autre.
            Assert.Null(ReleaseManifest.Read(System.Text.Encoding.UTF8.GetBytes(ThreatLists.Serialize(ThreatLists.Builtin)), new Version(1, 2, 3)));

            var other = Path.Combine(folder.FullName, "setup.msi");
            File.Move(msi, other);
            Assert.Throws<ArgumentException>(() => ReleaseManifest.Create(other));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("CN=SignPath Foundation, O=SignPath Foundation, L=Lewes, S=Delaware, C=US", true)]
    [InlineData("CN=SignPath Foundation Fake, O=SignPath Foundation, C=US", false)]
    [InlineData("CN=Pirate, O=SignPath Foundation, C=US", false)]
    [InlineData("CN=SignPath Foundation, C=US", false)]
    [InlineData("CN=Pirate, O=Pirate, OU=SignPath Foundation", false)]
    [InlineData("CN=SignPath Foundation, CN=Pirate, O=SignPath Foundation", false)]
    [InlineData("CN=\"SignPath Foundation, O=SignPath Foundation\", O=Pirate", false)]
    public void ThePublisherNameMustMatchExactly(string subject, bool expected)
    {
        Assert.Equal(expected, SoluPulse.Platform.Windows.Interop.Authenticode.IsNamed(new(subject), "SignPath Foundation"));
    }
}
