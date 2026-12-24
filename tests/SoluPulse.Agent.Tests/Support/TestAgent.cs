using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Security;
using SoluPulse.Contracts;
using SoluPulse.Core;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Collection;
using SoluPulse.Core.Corrections;
using SoluPulse.Core.Rules;
using SoluPulse.Platform.Windows;
using SoluPulse.Platform.Windows.Collectors;
using SoluPulse.Platform.Windows.Recovery;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Tests.Support;

/// <summary>
/// Le service sans rien qui touche au PC : base temporaire, aucun collecteur, aucune tâche de fond, des
/// actions factices et pas de point de restauration. Les classes du service, elles, sont les vraies.
/// </summary>
internal sealed class TestAgent : IAsyncDisposable
{
    public const string RuleId = "TEST-001";

    private readonly TempFolder _folder;
    private readonly ServiceProvider _services;

    private TestAgent(TempFolder folder, ServiceProvider services)
    {
        _folder = folder;
        _services = services;
    }

    public StubAuthenticator Authenticator { get; } = new(Callers.Alice);

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    public SettingsService Settings => _services.GetRequiredService<SettingsService>();

    public AgentGrpcService Service => ActivatorUtilities.CreateInstance<AgentGrpcService>(_services);

    public static async Task<TestAgent> StartAsync(params ISystemAction[] actions)
    {
        var folder = new TempFolder();
        await folder.CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        AddAgent(services, folder, actions);
        var provider = services.BuildServiceProvider();
        UseTestRule(provider);
        return new TestAgent(folder, provider);
    }

    /// <summary>Les mêmes enregistrements que Program.cs, sauf ce qui lit ou modifie le PC.</summary>
    public static void AddAgent(IServiceCollection services, TempFolder folder, params ISystemAction[] actions)
    {
        services.Configure<AgentOptions>(options => options.DataDirectory = folder.Path);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new NetworkProbeOptions());
        services.AddSingleton(new SqliteDatabase(folder.DatabasePath));
        services.AddSingleton<MeasurementStore>();
        services.AddSingleton<AlertStore>();
        services.AddSingleton<AlertHandlingStore>();
        services.AddSingleton<AlertCare>();
        services.AddSingleton<InventoryStore>();
        services.AddSingleton<SensorIssueStore>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ExecutionJournal>();
        services.AddSingleton<IExecutionJournal>(sp => sp.GetRequiredService<ExecutionJournal>());
        services.AddSingleton<SqliteAuditLog>(); // Sans IAuditAnchor : rien dans le journal d'événements de Windows.
        services.AddSingleton<IAuditLog>(sp => sp.GetRequiredService<SqliteAuditLog>());
        services.AddSingleton<IEnumerable<ICollector>>(_ => []);
        services.AddSingleton(new ActionCatalog(actions));
        services.AddSingleton<RestorePointService>(); // Exigé par un constructeur ; les corrections utilisent la doublure ci-dessous.
        var restorePoints = Substitute.For<IRestorePointService>();
        restorePoints.CreateAsync(default!, default).ReturnsForAnyArgs(new RestorePointResult(true, "Doublure."));
        services.AddSingleton(restorePoints);
        services.AddSingleton<IAlertVerifier, AlertVerifier>();
        services.AddSingleton<DiskActivity>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<CorrectionExecutor>(sp, sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        services.AddSingleton<AgentState>();
        services.AddSingleton<EventHub>();
        services.AddSingleton<AlertMapper>();
        services.AddSingleton<TechnicianLock>();
        services.AddSingleton<WeeklySummaryService>();
        services.AddSingleton(Substitute.For<IHttpClientFactory>()); // Aucun accès à Internet.
        services.AddSingleton(new UpdateOptions(folder.Path, ThreatLists.PublicKeyPem));
        services.AddSingleton<UpdateService>();
        services.AddSingleton<IDiskTestRunner>(new NoDisks()); // Aucun disque du PC n'est lu.
        services.AddSingleton<ProcessorModeService>();
        services.AddSingleton<ExternalDiskService>();
        services.AddSingleton<FakeRecoveryPlatform>();
        services.AddSingleton<IRecoveryPlatform>(sp => sp.GetRequiredService<FakeRecoveryPlatform>());
        services.AddSingleton<FakeScanner>();
        services.AddSingleton(sp => new RecoveryScanners([sp.GetRequiredService<FakeScanner>()], null));
        services.AddSingleton<FileRecoveryService>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<DiagnosticRunner>();
        services.AddSingleton<SnapshotService>();
    }

    public static void UseTestRule(IServiceProvider services)
    {
        var state = services.GetRequiredService<AgentState>();
        state.Ready = true;
        state.Engine = new RuleEngine(
        [
            new Rule(
                RuleId, 1, HealthDomain.Materiel, "Règle de test", Severity.Attention, default,
                [new RuleCondition("test.valeur", ComparisonOperator.GreaterThan, 90, 0)],
                TimeSpan.Zero, "", "", null, [], "test.yaml"),
        ]);
    }

    /// <summary>Appelle une méthode comme le fait gRPC : à travers l'intercepteur, avec l'identité donnée.</summary>
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        CallerIdentity caller, Func<AgentGrpcService, UnaryServerMethod<TRequest, TResponse>> method, TRequest request)
        where TRequest : class
        where TResponse : class
    {
        Authenticator.Caller = caller;
        var handler = method(Service);
        var interceptor = new AccessInterceptor(Authenticator, _services.GetRequiredService<ILogger<AccessInterceptor>>());
        return interceptor.UnaryServerHandler(request, FakeCallContext.For(handler.Method.Name), handler);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _folder.Dispose();
    }
}

internal sealed class NoDisks : IDiskTestRunner
{
    public ExternalDisk? Find(int number) => null;

    public Task<DiskTestOutcome> RunAsync(DiskTestKind kind, ExternalDisk disk, DiskVolume? volume, IProgress<double> progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal static class Refusals
{
    /// <summary>L'appel doit être refusé avec ce code ; renvoie le message montré à l'utilisateur.</summary>
    public static async Task<string> RefusedAsync(StatusCode expected, Func<Task> call)
    {
        var error = await Assert.ThrowsAsync<RpcException>(call);
        Assert.Equal(expected, error.StatusCode);
        return error.Status.Detail;
    }
}
