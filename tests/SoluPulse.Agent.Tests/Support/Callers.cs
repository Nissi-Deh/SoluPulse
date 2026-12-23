using Grpc.Core;
using SoluPulse.Agent.Security;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Agent.Tests.Support;

internal static class Callers
{
    public static readonly CallerIdentity Alice = new("S-1-5-21-1-2-3-1001", @"PC\Alice");
    public static readonly CallerIdentity Bob = new("S-1-5-21-1-2-3-1002", @"PC\Bob");
    public static readonly CallerIdentity Admin = new("S-1-5-21-1-2-3-500", @"PC\Admin", Administrator: true);
    public static readonly CallerIdentity OtherAdmin = new("S-1-5-21-1-2-3-501", @"PC\Admin2", Administrator: true);
}

/// <summary>Remplace la lecture du jeton Windows : l'appelant est choisi par le test.</summary>
internal sealed class StubAuthenticator(CallerIdentity caller) : ICallerAuthenticator
{
    public CallerIdentity Caller { get; set; } = caller;

    /// <summary>Si elle est définie, l'authentification échoue avec cette erreur.</summary>
    public RpcException? Refusal { get; set; }

    public CallerIdentity Authenticate(ServerCallContext context) => Refusal is null ? Caller : throw Refusal;
}

/// <summary>Un appel gRPC sans réseau.</summary>
internal sealed class FakeCallContext(string method) : ServerCallContext
{
    public const string ServicePrefix = "/solupulse.v1.AgentService/";

    public static FakeCallContext For(string method) => new(ServicePrefix + method);

    protected override string MethodCore { get; } = method;

    protected override string HostCore => "solupulse.local";

    protected override string PeerCore => "";

    protected override DateTime DeadlineCore => DateTime.MaxValue;

    protected override Metadata RequestHeadersCore { get; } = [];

    protected override CancellationToken CancellationTokenCore => CancellationToken.None;

    protected override Metadata ResponseTrailersCore { get; } = [];

    protected override Status StatusCore { get; set; }

    protected override WriteOptions? WriteOptionsCore { get; set; }

    protected override AuthContext AuthContextCore { get; } = new("", []);

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
}
