using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Security;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Agent.Tests;

/// <summary>Le passage obligé des appels, pour les quatre formes d'appel de gRPC.</summary>
public sealed class AccessInterceptorTests
{
    public enum Shape
    {
        Unary,
        ServerStreaming,
        ClientStreaming,
        DuplexStreaming,
    }

    private const string UserMethod = "GetStatus";
    private const string AdministratorMethod = "InstallUpdate";

    private readonly StubAuthenticator _authenticator = new(Callers.Alice);
    private readonly AccessInterceptor _interceptor;
    private CallerIdentity? _seen;
    private int _executions;

    public AccessInterceptorTests()
    {
        _interceptor = new AccessInterceptor(_authenticator, NullLogger<AccessInterceptor>.Instance);
    }

    public static TheoryData<Shape> Shapes() => [.. System.Enum.GetValues<Shape>()];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AStandardAccountCallsAMethodOpenToAll(Shape shape)
    {
        await CallAsync(shape, FakeCallContext.For(UserMethod));

        Assert.Equal(1, _executions);
        Assert.Same(Callers.Alice, _seen);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AnAdministratorCallsAnAdministratorMethod(Shape shape)
    {
        _authenticator.Caller = Callers.Admin;

        await CallAsync(shape, FakeCallContext.For(AdministratorMethod));

        Assert.Equal(1, _executions);
        Assert.Same(Callers.Admin, _seen);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AStandardAccountIsRefusedOnAnAdministratorMethod(Shape shape)
    {
        var message = await RefusedAsync(shape, FakeCallContext.For(AdministratorMethod));

        Assert.Equal(AccessInterceptor.AdministratorMessage, message);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AnUnknownMethodIsRefusedEvenToAnAdministrator(Shape shape)
    {
        _authenticator.Caller = Callers.Admin;

        await RefusedAsync(shape, FakeCallContext.For("Inconnue"));
        await RefusedAsync(shape, new FakeCallContext("/autre.Service/" + UserMethod));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ARefusedAuthenticationReachesTheClientUnchanged(Shape shape)
    {
        _authenticator.Refusal = new RpcException(new Status(StatusCode.PermissionDenied, "Appelant inconnu."));
        var context = FakeCallContext.For(UserMethod);

        var error = await Assert.ThrowsAsync<RpcException>(() => CallAsync(shape, context));

        Assert.Same(_authenticator.Refusal, error);
        Assert.Equal(0, _executions);
        Assert.Throws<RpcException>(() => AccessInterceptor.Caller(context));
    }

    [Fact]
    public void TheCallerIsAnErrorWhenTheCallSkippedTheInterceptor()
    {
        var error = Assert.Throws<RpcException>(() => AccessInterceptor.Caller(FakeCallContext.For(UserMethod)));

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    }

    /// <summary>Toutes les méthodes du contrat, l'une après l'autre : aucune ne s'exécute pour un compte qui n'y a pas droit.</summary>
    [Theory]
    [MemberData(nameof(RpcContractTests.ContractMethods), MemberType = typeof(RpcContractTests))]
    public async Task EachMethodOfTheContractIsFilteredByItsDeclaration(string method)
    {
        if (RpcAccessTable.Find(FakeCallContext.ServicePrefix + method) == RpcAccess.Administrateur)
        {
            await RefusedAsync(Shape.Unary, FakeCallContext.For(method));
        }
        else
        {
            await CallAsync(Shape.Unary, FakeCallContext.For(method));
            Assert.Equal(1, _executions);
        }

        _authenticator.Refusal = new RpcException(new Status(StatusCode.PermissionDenied, "Appelant inconnu."));
        _executions = 0;
        await RefusedAsync(Shape.Unary, FakeCallContext.For(method));
    }

    [Fact]
    public void ACallThatDidNotComeThroughTheNamedPipeIsRefused()
    {
        var authenticator = new CallerAuthenticator(Options.Create(new AgentOptions { RequireTrustedClient = false }), NullLogger<CallerAuthenticator>.Instance);
        var context = FakeCallContext.For(UserMethod);
        context.UserState["__HttpContext"] = new DefaultHttpContext();

        var error = Assert.Throws<RpcException>(() => authenticator.Authenticate(context));

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        Assert.Contains("canal nommé", error.Status.Detail, StringComparison.Ordinal);
    }

    private async Task<string> RefusedAsync(Shape shape, ServerCallContext context)
    {
        var message = await Refusals.RefusedAsync(StatusCode.PermissionDenied, () => CallAsync(shape, context));
        Assert.Equal(0, _executions);
        return message;
    }

    private Task CallAsync(Shape shape, ServerCallContext context)
    {
        var reader = Substitute.For<IAsyncStreamReader<Empty>>();
        var writer = Substitute.For<IServerStreamWriter<Empty>>();
        return shape switch
        {
            Shape.Unary => _interceptor.UnaryServerHandler<Empty, Empty>(new Empty(), context, (_, c) => Run(c)),
            Shape.ServerStreaming => _interceptor.ServerStreamingServerHandler<Empty, Empty>(new Empty(), writer, context, (_, _, c) => Run(c)),
            Shape.ClientStreaming => _interceptor.ClientStreamingServerHandler<Empty, Empty>(reader, context, (_, c) => Run(c)),
            Shape.DuplexStreaming => _interceptor.DuplexStreamingServerHandler<Empty, Empty>(reader, writer, context, (_, _, c) => Run(c)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
    }

    private Task<Empty> Run(ServerCallContext context)
    {
        _executions++;
        _seen = AccessInterceptor.Caller(context);
        return Task.FromResult(new Empty());
    }
}
