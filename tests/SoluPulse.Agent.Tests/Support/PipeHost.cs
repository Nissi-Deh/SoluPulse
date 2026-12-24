using System.IO.Pipes;
using System.Security.Claims;
using System.Security.Principal;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Security;
using SoluPulse.Contracts;

namespace SoluPulse.Agent.Tests.Support;

/// <summary>
/// Le vrai serveur du service (Kestrel, liste d'accès du canal, intercepteurs) sur un canal nommé au nom unique :
/// une version installée de SoluPulse peut tourner sur le même PC.
/// </summary>
internal sealed class PipeHost : IAsyncDisposable
{
    private readonly TempFolder _folder;
    private readonly WebApplication _app;
    private readonly GrpcChannel _channel;

    private PipeHost(TempFolder folder, WebApplication app, string pipeName)
    {
        _folder = folder;
        _app = app;
        _channel = CreateChannel(pipeName);
        Client = new AgentService.AgentServiceClient(_channel);
    }

    public AgentService.AgentServiceClient Client { get; }

    public IServiceProvider Services => _app.Services;

    /// <param name="authenticator">Une doublure, ou <c>null</c> pour le vrai <see cref="CallerAuthenticator"/>.</param>
    public static async Task<PipeHost> StartAsync(Action<AgentOptions> configure, ICallerAuthenticator? authenticator = null)
    {
        var pipeName = $"solupulse-agent-test-{Guid.NewGuid():N}";
        var folder = new TempFolder();
        await folder.CreateDatabaseAsync();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = folder.Path, EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseNamedPipes(options =>
        {
            options.CurrentUserOnly = false;
            options.PipeSecurity = AccessControl.PipeSecurity();
        });
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipeName, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(options =>
        {
            options.Interceptors.Add<ErrorLoggingInterceptor>();
            options.Interceptors.Add<AccessInterceptor>();
        });
        TestAgent.AddAgent(builder.Services, folder);
        builder.Services.Configure(configure);
        if (authenticator is null)
        {
            builder.Services.AddSingleton<ICallerAuthenticator, CallerAuthenticator>();
        }
        else
        {
            builder.Services.AddSingleton(authenticator);
        }

        var app = builder.Build();
        app.MapGrpcService<AgentGrpcService>();
        TestAgent.UseTestRule(app.Services);
        await app.StartAsync();
        return new PipeHost(folder, app, pipeName);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.DisposeAsync();
        _folder.Dispose();
    }

    /// <summary>Comme <see cref="AgentPipe.CreateChannel"/>, dont le nom de canal est fixe.</summary>
    private static GrpcChannel CreateChannel(string pipeName) => GrpcChannel.ForAddress("http://solupulse.local", new GrpcChannelOptions
    {
        HttpHandler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.WriteThrough | PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try
                {
                    await pipe.ConnectAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            },
        },
        DisposeHttpClient = true,
    });
}

/// <summary>
/// Un test qui a besoin d'une vraie session : le service refuse, exprès, les comptes de service et les
/// sessions non interactives. Ailleurs (certaines machines d'intégration), il est signalé comme ignoré.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class InteractiveSessionFactAttribute : FactAttribute
{
    public InteractiveSessionFactAttribute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.Groups?.Contains(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)) != true
            || identity.User?.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) != true)
        {
            Skip = "La session n'est pas celle d'un utilisateur connecté à ce PC.";
        }
    }

    /// <summary>Membre du groupe Administrateurs, élevé ou non.</summary>
    public static bool CurrentUserIsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        return identity.Claims.Any(c => c.Type is ClaimTypes.GroupSid or ClaimTypes.DenyOnlySid && c.Value == administrators);
    }
}
