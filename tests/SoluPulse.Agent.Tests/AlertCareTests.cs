using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core;
using SoluPulse.Core.Corrections;
using SoluPulse.Core.Rules;
using SoluPulse.Storage;
using static SoluPulse.Agent.Tests.Support.Callers;
using static SoluPulse.Agent.Tests.Support.Refusals;

namespace SoluPulse.Agent.Tests;

/// <summary>Ignorer une alerte, « C'est fait, vérifier », en observation : les droits et l'effet sur le score.</summary>
public sealed class AlertCareTests : IAsyncLifetime
{
    private const string Code = "246810";
    private const string Now = "R-ETAT";
    private const string Counter = "R-COMPTEUR";
    private const string Disk = "R-DISQUE";

    private readonly FakeAction _repair = FakeAction.Create("TEST-REPARER");
    private readonly FakeAction _guide = FakeAction.Create("TEST-GUIDE", ActionKind.Guide);
    private TestAgent _agent = null!;

    public async Task InitializeAsync()
    {
        _agent = await TestAgent.StartAsync(_repair, _guide);
        _agent.Get<AgentState>().Engine = new RuleEngine([Rule(Now, "test.valeur"), Rule(Counter, "evenements.pannes_7j"), Rule(Disk, "disque_physique.*.etat")]);
    }

    public async Task DisposeAsync() => await _agent.DisposeAsync();

    [Fact]
    public async Task AnIgnoredAlertStaysVisibleButNoLongerCounts()
    {
        var alert = await OpenAsync("test.valeur", 1);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);

        var ignored = await IgnoreAsync(Admin, alert.Id, true);

        Assert.Equal("ignoree", ignored.Treatment);
        Assert.NotNull(ignored.TreatmentUntil); // Critique : une semaine seulement.
        var status = await StatusAsync();
        Assert.Equal((100, 0, 1), (status.GlobalScore, status.ActiveAlerts, status.SetAsideAlerts));
        Assert.Equal("ignoree", Assert.Single((await ListAsync()).Alerts).Treatment);

        // Elle se ferme puis se rouvre : toujours ignorée.
        await MeasureAsync("test.valeur", 0);
        await MeasureAsync("test.valeur", 1);
        Assert.Equal(100, (await StatusAsync()).GlobalScore);

        await IgnoreAsync(Alice, Assert.Single((await ListAsync()).Alerts).Id, false);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);
    }

    [Fact]
    public async Task OnlyAnAdministratorHidesAnAlertAndTheChoiceIsLogged()
    {
        var alert = await OpenAsync("test.valeur", 1);

        await RefusedAsync(StatusCode.PermissionDenied, () => IgnoreAsync(Alice, alert.Id, true));
        Assert.Equal(65, (await StatusAsync()).GlobalScore);

        await _agent.Settings.SetSimpleModeAsync(true, TechnicianLock.Hash(Code));
        await RefusedAsync(StatusCode.PermissionDenied, () => IgnoreAsync(Admin, alert.Id, true));
        await IgnoreAsync(Admin, alert.Id, true, Code);

        var entries = await _agent.Get<SqliteAuditLog>().ReadAllAsync(CancellationToken.None);
        var entry = Assert.Single(entries, e => e.Entry.Kind == "Alerte").Entry;
        Assert.Equal(("Ignorée", Admin.UserName), (entry.Result, entry.ValidatedBy));
        await RefusedAsync(StatusCode.NotFound, () => IgnoreAsync(Admin, Guid.NewGuid().ToString(), true));
    }

    [Fact]
    public async Task CheckingSaysWhetherTheProblemIsGone()
    {
        var alert = await OpenAsync("test.valeur", 1);
        Assert.Equal("persistante", (await CheckAsync(Admin, alert.Id)).Result);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);

        _agent.Get<AgentState>().Update("test", [Measure("test.valeur", 0)], DateTimeOffset.UtcNow);
        var reply = await CheckAsync(Alice, alert.Id);

        Assert.Equal("resolue", reply.Result);
        Assert.False(reply.Alert.Active);
        Assert.Equal(100, (await StatusAsync()).GlobalScore);
    }

    [Fact]
    public async Task ACheckedCounterIsWatchedUntilANewIncident()
    {
        var alert = await OpenAsync("evenements.pannes_7j", 3);

        // Un compte standard ne retire rien du score.
        Assert.Equal("compteur", (await CheckAsync(Alice, alert.Id)).Result);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);

        var reply = await CheckAsync(Admin, alert.Id);
        Assert.Equal(("observation", "observation"), (reply.Result, reply.Alert.Treatment));
        Assert.Equal(100, (await StatusAsync()).GlobalScore);

        await MeasureAsync("evenements.pannes_7j", 2);
        Assert.Equal(100, (await StatusAsync()).GlobalScore);

        await MeasureAsync("evenements.pannes_7j", 3);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);
        Assert.Empty(await _agent.Get<AlertHandlingStore>().ListAsync());
    }

    [Fact]
    public async Task ARepairWatchesTheCounterButAGuideDoesNot()
    {
        var alert = await OpenAsync("evenements.pannes_7j", 3);

        Assert.Equal("Persistante", (await RunAsync(_guide, alert.Id)).Verification);
        Assert.Equal(65, (await StatusAsync()).GlobalScore);

        Assert.Equal("Observation", (await RunAsync(_repair, alert.Id)).Verification);
        Assert.Equal(100, (await StatusAsync()).GlobalScore);
    }

    [Fact]
    public async Task TheAlertOfAReplacedDiskIsClosed()
    {
        var alert = await OpenAsync("disque_physique.vieux.etat", 1);
        _agent.Get<AgentState>().Update("test", [Measure("disque_physique.neuf.etat", 0)], DateTimeOffset.UtcNow);

        var reply = await CheckAsync(Alice, alert.Id);

        Assert.Equal("disparue", reply.Result);
        Assert.False(reply.Alert.Active);
    }

    [Fact]
    public async Task AnExpiredPauseBringsTheAlertBack()
    {
        var alert = await OpenAsync("test.valeur", 1);
        var past = DateTimeOffset.UtcNow.AddDays(-8);
        await _agent.Get<AlertHandlingStore>().SaveAsync(new AlertHandling(Now, "", AlertTreatment.Ignoree, past, past.AddDays(7), new Dictionary<string, double>()));

        var back = await _agent.Get<AlertCare>().ReviewAsync(CancellationToken.None);

        Assert.Equal(alert.Id, Assert.Single(back).Id.ToString());
        Assert.Equal(65, (await StatusAsync()).GlobalScore);
    }

    private static Rule Rule(string id, string metric) => new(
        id, 1, HealthDomain.Materiel, id, Severity.Critique, default,
        [new RuleCondition(metric, ComparisonOperator.GreaterThanOrEqual, 1, 0)], TimeSpan.Zero, "", "", null, [], "test.yaml");

    private static Measurement Measure(string metric, double value) => new(DateTimeOffset.UtcNow, metric, value, "", "test");

    private async Task MeasureAsync(string metric, double value)
    {
        _agent.Get<AgentState>().Update("test", [Measure(metric, value)], DateTimeOffset.UtcNow);
        await _agent.Get<DiagnosticRunner>().EvaluateAsync(CancellationToken.None);
    }

    private async Task<AlertInfo> OpenAsync(string metric, double value)
    {
        await MeasureAsync(metric, value);
        return Assert.Single((await ListAsync()).Alerts);
    }

    private Task<StatusReply> StatusAsync() => _agent.CallAsync<Empty, StatusReply>(Alice, s => s.GetStatus, new Empty());

    private Task<AlertList> ListAsync() => _agent.CallAsync<ListAlertsRequest, AlertList>(Alice, s => s.ListAlerts, new ListAlertsRequest());

    private Task<AlertCheckReply> CheckAsync(CallerIdentity caller, string id) =>
        _agent.CallAsync<AlertRequest, AlertCheckReply>(caller, s => s.CheckAlert, new AlertRequest { Id = id });

    private Task<AlertInfo> IgnoreAsync(CallerIdentity caller, string id, bool ignored, string code = "") =>
        _agent.CallAsync<AlertIgnoreRequest, AlertInfo>(caller, s => s.SetAlertIgnored, new AlertIgnoreRequest { Id = id, Ignored = ignored, TechnicianCode = code });

    private async Task<CorrectionReply> RunAsync(FakeAction action, string alertId)
    {
        var card = await _agent.CallAsync<PrepareRequest, CorrectionCard>(Admin, s => s.PrepareCorrection, new PrepareRequest { ActionId = action.Descriptor.Id, AlertId = alertId });
        return await _agent.CallAsync<TokenRequest, CorrectionReply>(Admin, s => s.ConfirmCorrection, new TokenRequest { Token = card.Token });
    }
}
