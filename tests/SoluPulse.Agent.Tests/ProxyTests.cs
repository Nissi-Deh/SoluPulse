using System.Net;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SoluPulse.Agent.Tests.Support;

namespace SoluPulse.Agent.Tests;

/// <summary>Le proxy par défaut vaut pour tout le programme : ces tests ne tournent avec aucun autre.</summary>
[CollectionDefinition(nameof(ProxyTests), DisableParallelization = true)]
public sealed class ProxyTestsDefinition;

[Collection(nameof(ProxyTests))]
public sealed class ProxyTests : IDisposable
{
    private readonly IWebProxy _previous = HttpClient.DefaultProxy;

    public void Dispose() => HttpClient.DefaultProxy = _previous;

    /// <summary>Psiphon, un VPN ou une entreprise règlent un proxy pour tout Windows : le canal local ne doit jamais y passer.</summary>
    [InteractiveSessionFact]
    public async Task AWindowsProxyDoesNotCutTheApplicationFromTheService()
    {
        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9");
        await using var host = await PipeHost.StartAsync(o => o.RequireTrustedClient = false);

        var status = await host.Client.GetStatusAsync(new Empty(), new CallOptions(deadline: DateTime.UtcNow.AddSeconds(20)));

        Assert.NotNull(status);
    }
}
