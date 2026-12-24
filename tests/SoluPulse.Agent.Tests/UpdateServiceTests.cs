using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Updates;

namespace SoluPulse.Agent.Tests;

/// <summary>Aucun accès à Internet : les réponses de GitHub sont écrites par le test, et rien n'est installé.</summary>
public sealed class UpdateServiceTests : IAsyncLifetime, IDisposable
{
    private const string Download = "https://github.com/Nissi-Deh/SoluPulse/releases/download/v99.0.0/SoluPulse-99.0.0-x64.msi";

    private readonly TempFolder _folder = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly FakeGitHub _github = new();
    private readonly IAuditLog _audit = Substitute.For<IAuditLog>();
    private TestAgent _agent = null!;
    private UpdateService _updates = null!;

    public async Task InitializeAsync()
    {
        _agent = await TestAgent.StartAsync();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(default!).ReturnsForAnyArgs(_ => new HttpClient(_github, disposeHandler: false));
        _updates = new UpdateService(factory, _audit, _agent.Settings, new UpdateOptions(_folder.Path, _key.ExportSubjectPublicKeyInfoPem()), TimeProvider.System, NullLogger<UpdateService>.Instance);
    }

    public async Task DisposeAsync() => await _agent.DisposeAsync();

    public void Dispose()
    {
        _updates.Dispose();
        _github.Dispose();
        _key.Dispose();
        _folder.Dispose();
    }

    private void Publish(byte[]? manifest = null, string? signature = null, byte[]? msi = null, string url = Download)
    {
        _github.Releases = $$"""
            [{"tag_name":"v99.0.0","html_url":"https://github.com/x","assets":[
              {"name":"SoluPulse-99.0.0-x64.msi","browser_download_url":"{{url}}"},
              {"name":"SoluPulse-99.0.0-x64.msi{{ReleaseManifest.Suffix}}","browser_download_url":"{{Download}}{{ReleaseManifest.Suffix}}"},
              {"name":"SoluPulse-99.0.0-x64.msi{{ReleaseManifest.SignatureSuffix}}","browser_download_url":"{{Download}}{{ReleaseManifest.SignatureSuffix}}"}]}]
            """;
        msi ??= "faux installeur"u8.ToArray();
        manifest ??= Manifest(msi);
        _github.Files[Download] = msi;
        _github.Files[Download + ReleaseManifest.Suffix] = manifest;
        _github.Files[Download + ReleaseManifest.SignatureSuffix] = Encoding.UTF8.GetBytes(signature ?? Sign(manifest));
    }

    private byte[] Manifest(byte[] msi)
    {
        var path = Path.Combine(_folder.Path, "SoluPulse-99.0.0-x64.msi");
        File.WriteAllBytes(path, msi);
        return Encoding.UTF8.GetBytes(ReleaseManifest.Create(path).Serialize());
    }

    private string Sign(byte[] content) => Convert.ToBase64String(_key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    private async Task<string> RefusedAsync()
    {
        await _updates.CheckAsync(default);
        Assert.NotNull(_updates.State.Available);

        var (started, message) = await _updates.InstallAsync(Callers.Admin, default);

        Assert.False(started);
        Assert.False(Directory.Exists(Path.Combine(_folder.Path, "maj"))); // Rien ne reste sur le disque.
        await _audit.ReceivedWithAnyArgs(1).AppendAsync(default!, default);
        return message;
    }

    [Fact]
    public async Task AnInstallerWithoutTheExpectedPublisherIsRefused()
    {
        Publish();

        Assert.Contains("signé", await RefusedAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AManifestSignedByAnotherKeyIsRefused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var manifest = Manifest("faux installeur"u8.ToArray());
        Publish(manifest, Convert.ToBase64String(other.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));

        Assert.Contains("fiche", await RefusedAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(Download, _github.Requests);
    }

    [Theory]
    [InlineData("autre contenu!!")]
    [InlineData("court")]
    [InlineData("beaucoup plus long que ce que dit la fiche")]
    public async Task AnInstallerThatDiffersFromItsManifestIsRefused(string content)
    {
        Publish(Manifest("faux installeur"u8.ToArray()), msi: Encoding.UTF8.GetBytes(content));

        Assert.Contains("ne correspond pas", await RefusedAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddressOutsideTheRepositoryIsNeverRequested()
    {
        Publish(url: "https://pirate.example/a.msi");

        await RefusedAsync();

        Assert.DoesNotContain(_github.Requests, r => r.Contains("pirate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("pas du JSON")]
    [InlineData("{\"message\":\"API rate limit exceeded\"}")]
    [InlineData("[null, 3, {\"tag_name\":7}, {\"tag_name\":\"v99.0\"}, {\"tag_name\":\"v99.0.0.1\"}, {\"tag_name\":\"v99.0.0\",\"draft\":true}]")]
    public async Task AnUnexpectedAnswerIsNotAnUpdate(string releases)
    {
        _github.Releases = releases;

        await _updates.CheckAsync(default);

        Assert.Null(_updates.State.Available);
    }

    [Fact]
    public async Task AnEndlessAnswerIsCutShort()
    {
        _github.Releases = "[" + new string(' ', 5 * 1024 * 1024) + "]";

        await _updates.CheckAsync(default);

        Assert.NotNull(_updates.State.LastError);
        Assert.False(_updates.State.Checked);
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string Releases { get; set; } = "[]";

        public Dictionary<string, byte[]> Files { get; } = [];

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            var content = url.StartsWith("https://api.github.com/", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(Releases) : Files.GetValueOrDefault(url);
            return Task.FromResult(content is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }
}
