using System.Diagnostics;
using System.Reflection;
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Security;
using SoluPulse.Agent.Tests.Support;

namespace SoluPulse.Agent.Tests;

/// <summary>
/// Le vrai Program.cs, arrêté juste après la construction de l'hôte : aucun canal n'est ouvert, aucune
/// tâche de fond ne démarre. Les autres tests montent leur propre hôte et ne verraient pas un intercepteur
/// retiré du programme livré.
/// </summary>
public sealed class ProgramWiringTests
{
    [Fact]
    public void TheShippedProgramUsesTheInterceptorTheRealAuthenticatorAndTheProtectedPipe()
    {
        using var folder = new TempFolder();
        using var host = BuildProgram($"--SoluPulse:DataDirectory={folder.Path}", "--environment=Production");
        var services = host.Services;

        var interceptors = services.GetRequiredService<IOptions<GrpcServiceOptions>>().Value.Interceptors.Select(i => i.Type).ToList();
        Assert.Equal([typeof(ErrorLoggingInterceptor), typeof(AccessInterceptor)], interceptors);
        Assert.IsType<CallerAuthenticator>(services.GetRequiredService<ICallerAuthenticator>());
        Assert.True(services.GetRequiredService<IOptions<AgentOptions>>().Value.RequireTrustedClient);

        // La recherche oubliée après un délai, ou à l'arrêt du service, dépend de cette inscription.
        Assert.Contains(services.GetRequiredService<FileRecoveryService>(), services.GetServices<IHostedService>());

        var pipe = services.GetRequiredService<IOptions<NamedPipeTransportOptions>>().Value;
        Assert.Equal(
            AccessControl.PipeSecurity().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access),
            pipe.PipeSecurity?.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
    }

    private static IHost BuildProgram(params string[] args)
    {
        using var interception = new HostInterception();
        using var subscription = DiagnosticListener.AllListeners.Subscribe(interception);
        var error = Assert.Throws<TargetInvocationException>(() => typeof(AgentGrpcService).Assembly.EntryPoint!.Invoke(null, [args]));
        Assert.True(error.InnerException is HostBuiltException, error.InnerException?.ToString());
        return interception.Host!;
    }

    private sealed class HostBuiltException : Exception;

    /// <summary>Les événements de construction de l'hôte, ceux qu'utilise aussi WebApplicationFactory.</summary>
    private sealed class HostInterception : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly AsyncLocal<HostInterception?> Current = new();
        private IDisposable? _subscription;

        public HostInterception() => Current.Value = this;

        public IHost? Host { get; private set; }

        public void OnNext(DiagnosticListener value)
        {
            // Les autres tests construisent aussi des hôtes, en parallèle : ils ne sont pas concernés.
            if (Current.Value == this && value.Name == "Microsoft.Extensions.Hosting")
            {
                _subscription = value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (Current.Value != this)
            {
                return;
            }

            if (value is { Key: "HostBuilding", Value: IHostBuilder builder })
            {
                // Seconde sécurité : si l'hôte démarrait malgré tout, il échouerait avant d'ouvrir le canal.
                builder.ConfigureServices((_, services) => services.AddSingleton<IHostLifetime, NeverStarts>());
            }
            else if (value is { Key: "HostBuilt", Value: IHost host })
            {
                Host = host;
                throw new HostBuiltException();
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            Current.Value = null;
            _subscription?.Dispose();
        }
    }

    private sealed class NeverStarts : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => throw new HostBuiltException();

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
