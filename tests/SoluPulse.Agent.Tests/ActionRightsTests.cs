using Grpc.Core;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core.Corrections;
using static SoluPulse.Agent.Tests.Support.Callers;
using static SoluPulse.Agent.Tests.Support.Refusals;

namespace SoluPulse.Agent.Tests;

/// <summary>Les droits vérifiés à l'intérieur des méthodes ouvertes à tous : corrections, annulations, réglages.</summary>
public sealed class ActionRightsTests : IAsyncLifetime
{
    private const string Code = "246810";

    private readonly FakeAction _system = FakeAction.Create("TEST-SYSTEME");
    private readonly FakeAction _risky = FakeAction.Create("TEST-RISQUE", risk: RiskLevel.Moyen);
    private readonly FakeAction _files = FakeAction.Create("TEST-FICHIERS", personalFiles: true);
    private readonly FakeAction _automatic = FakeAction.Create("TEST-AUTO", automatic: true);
    private readonly FakeAction _guide = FakeAction.Create("TEST-GUIDE", ActionKind.Guide);
    private readonly FakeChoiceAction _choices = new();
    private TestAgent _agent = null!;

    public async Task InitializeAsync() => _agent = await TestAgent.StartAsync(_system, _risky, _files, _automatic, _guide, _choices);

    public async Task DisposeAsync() => await _agent.DisposeAsync();

    [Fact]
    public async Task AStandardAccountCannotPrepareASystemCorrection()
    {
        var message = await RefusedAsync(StatusCode.PermissionDenied, () => PrepareAsync(Alice, _system));

        Assert.Equal(AccessInterceptor.AdministratorMessage, message);
        Assert.Equal(0, _system.Validations);
    }

    [Theory]
    [InlineData("TEST-FICHIERS")]
    [InlineData("TEST-AUTO")]
    [InlineData("TEST-GUIDE")]
    public async Task AStandardAccountRunsWhatOnlyConcernsItOrWhatSoluPulseRunsAlone(string id)
    {
        var action = new[] { _files, _automatic, _guide }.Single(a => a.Descriptor.Id == id);

        var result = await RunAsync(Alice, action);

        Assert.Equal(nameof(ExecutionState.Reussie), result.State);
        Assert.Equal(1, action.Executions);
    }

    [Fact]
    public async Task AnAdministratorRunsASystemCorrection()
    {
        var result = await RunAsync(Admin, _system);

        Assert.Equal(nameof(ExecutionState.Reussie), result.State);
        Assert.Equal(1, _system.Executions);
    }

    [Fact]
    public async Task ACardCanOnlyBeConfirmedByTheAccountThatAskedForIt()
    {
        var card = await PrepareAsync(Admin, _system);

        await RefusedAsync(StatusCode.FailedPrecondition, () => ConfirmAsync(Alice, card.Token));
        await RefusedAsync(StatusCode.FailedPrecondition, () => ConfirmAsync(OtherAdmin, card.Token));

        Assert.Equal(0, _system.Executions);
    }

    [Fact]
    public async Task AStandardAccountCannotUndoASystemCorrection()
    {
        var done = await RunAsync(Admin, _system);

        await RefusedAsync(StatusCode.PermissionDenied, () => UndoAsync(Alice, done.ExecutionId));
        Assert.Equal(0, _system.Undos);

        var undone = await UndoAsync(OtherAdmin, done.ExecutionId);
        Assert.Equal(nameof(ExecutionState.Annulee), undone.State);
        Assert.Equal(1, _system.Undos);
    }

    [Fact]
    public async Task OnlyTheOwnerOfTheFilesUndoesACorrectionOfPersonalFiles()
    {
        var done = await RunAsync(Alice, _files);

        await RefusedAsync(StatusCode.PermissionDenied, () => UndoAsync(Bob, done.ExecutionId));
        await RefusedAsync(StatusCode.PermissionDenied, () => UndoAsync(Admin, done.ExecutionId));
        Assert.Equal(0, _files.Undos);

        var undone = await UndoAsync(Alice, done.ExecutionId);
        Assert.Equal(nameof(ExecutionState.Annulee), undone.State);
        Assert.Equal(1, _files.Undos);
    }

    [Fact]
    public async Task AStandardAccountUndoesAnAutomaticCorrection()
    {
        var done = await RunAsync(Alice, _automatic);

        Assert.Equal(nameof(ExecutionState.Annulee), (await UndoAsync(Bob, done.ExecutionId)).State);
    }

    [Fact]
    public async Task AStandardAccountSetsItsNotifications()
    {
        var reply = await UpdateAsync(Alice, new SettingsUpdate { NotificationsEnabled = false, NotificationMinSeverity = "critique" });

        Assert.False(reply.NotificationsEnabled);
        Assert.Equal("critique", reply.NotificationMinSeverity);
        Assert.False(reply.Administrator);
    }

    public static TheoryData<string> AdvancedSettings() => [.. Advanced.Keys];

    [Theory]
    [MemberData(nameof(AdvancedSettings))]
    public async Task EveryOtherSettingIsForAdministrators(string setting)
    {
        var before = await _agent.Settings.GetAsync();
        var request = new SettingsUpdate { NotificationsEnabled = false };
        Advanced[setting](request);

        var message = await RefusedAsync(StatusCode.PermissionDenied, () => UpdateAsync(Alice, request));

        // La demande est refusée en entier, y compris la partie que le compte aurait pu régler.
        Assert.Equal(AccessInterceptor.AdministratorMessage, message);
        Assert.Equivalent(before, await _agent.Settings.GetAsync(), strict: true);

        var reply = await UpdateAsync(Admin, request);
        Assert.False(reply.NotificationsEnabled);
        Assert.True(reply.Administrator);
    }

    /// <summary>Un nouveau réglage dans le contrat doit être classé : notification, ou réservé aux administrateurs.</summary>
    [Fact]
    public void EverySettingOfTheContractIsCovered()
    {
        string[] openToAll = ["notifications_enabled", "notification_min_severity"];

        Assert.Equal(
            SettingsUpdate.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Order(StringComparer.Ordinal),
            [.. Advanced.Keys.Concat(openToAll).Append("technician_code").Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public async Task InSimpleModeTheTechnicianCodeComesOnTopOfTheAdministratorAccount()
    {
        await _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, new SimpleModeRequest { Enabled = true, TechnicianCode = Code });

        await RefusedAsync(StatusCode.PermissionDenied, () => PrepareAsync(Admin, _risky));
        await RefusedAsync(StatusCode.PermissionDenied, () => PrepareAsync(Alice, _risky, Code));
        await RefusedAsync(StatusCode.PermissionDenied, () => UpdateAsync(Admin, new SettingsUpdate { InternetProbes = false }));
        await RefusedAsync(StatusCode.PermissionDenied, () => UpdateAsync(Alice, new SettingsUpdate { InternetProbes = false, TechnicianCode = Code }));
        Assert.Equal(0, _risky.Validations);

        Assert.NotEmpty((await PrepareAsync(Admin, _risky, Code)).Token);
        Assert.False((await UpdateAsync(Admin, new SettingsUpdate { InternetProbes = false, TechnicianCode = Code })).InternetProbes);
    }

    [Fact]
    public async Task InSimpleModeUndoingATechniciansCorrectionNeedsTheCode()
    {
        await _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, new SimpleModeRequest { Enabled = true, TechnicianCode = Code });
        var done = await RunAsync(Admin, _risky, Code);

        await RefusedAsync(StatusCode.PermissionDenied, () => UndoAsync(Admin, done.ExecutionId));
        Assert.Equal(0, _risky.Undos);

        Assert.Equal(nameof(ExecutionState.Annulee), (await UndoAsync(Admin, done.ExecutionId, Code)).State);
    }

    [Fact]
    public async Task TheTechnicianCodeCannotBeReplacedWhileSimpleModeIsOn()
    {
        var request = new SimpleModeRequest { Enabled = true, TechnicianCode = Code };
        await _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, request);

        await RefusedAsync(StatusCode.FailedPrecondition, () => _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, request));
        await RefusedAsync(StatusCode.FailedPrecondition, () => _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, new SimpleModeRequest { Enabled = true, TechnicianCode = "999999" }));
        Assert.NotEmpty((await PrepareAsync(Admin, _risky, Code)).Token);
    }

    [Fact]
    public async Task NothingActsBeforeTheServiceIsReady()
    {
        _agent.Get<AgentState>().Ready = false;

        await RefusedAsync(StatusCode.FailedPrecondition, () => PrepareAsync(Admin, _system));
        await RefusedAsync(StatusCode.FailedPrecondition, () => ConfirmAsync(Admin, "jeton"));
        await RefusedAsync(StatusCode.FailedPrecondition, () => UndoAsync(Admin, Guid.NewGuid().ToString()));
        Assert.Equal(0, _system.Validations);
    }

    [Fact]
    public async Task TheChoicesOfASystemActionAreForAdministrators()
    {
        var request = new ChoicesRequest { ActionId = _choices.Descriptor.Id, Parameter = "cible" };

        await RefusedAsync(StatusCode.PermissionDenied, () => _agent.CallAsync<ChoicesRequest, ChoicesReply>(Alice, s => s.GetActionChoices, request));
        Assert.Equal(0, _choices.Reads);

        Assert.Single((await _agent.CallAsync<ChoicesRequest, ChoicesReply>(Admin, s => s.GetActionChoices, request)).Choices);
    }

    /// <summary>Sinon un compte standard pourrait bloquer le technicien en envoyant des codes faux.</summary>
    [Fact]
    public async Task AStandardAccountDoesNotUseUpTheTechniciansAttempts()
    {
        await _agent.CallAsync<SimpleModeRequest, SettingsReply>(Admin, s => s.SetSimpleMode, new SimpleModeRequest { Enabled = true, TechnicianCode = Code });

        for (var i = 0; i < TechnicianLock.MaxFailures + 1; i++)
        {
            await RefusedAsync(StatusCode.PermissionDenied, () => PrepareAsync(Alice, _risky, "000000"));
            await RefusedAsync(StatusCode.PermissionDenied, () => UpdateAsync(Alice, new SettingsUpdate { InternetProbes = false, TechnicianCode = "000000" }));
        }

        Assert.NotEmpty((await PrepareAsync(Admin, _risky, Code)).Token);
    }

    private static readonly Dictionary<string, Action<SettingsUpdate>> Advanced = new(StringComparer.Ordinal)
    {
        ["detail_retention_days"] = r => r.DetailRetentionDays = 30,
        ["internet_probes"] = r => r.InternetProbes = false,
        ["threshold_overrides"] = r => r.ThresholdOverrides[TestAgent.RuleId] = 50,
        ["reset_thresholds"] = r => r.ResetThresholds.Add(TestAgent.RuleId),
        ["automatic_corrections"] = r => r.AutomaticCorrections = false,
        ["weekly_snapshots"] = r => r.WeeklySnapshots = false,
        ["automatic_update_checks"] = r => r.AutomaticUpdateChecks = false,
    };

    private Task<CorrectionCard> PrepareAsync(CallerIdentity caller, FakeAction action, string code = "") =>
        _agent.CallAsync<PrepareRequest, CorrectionCard>(caller, s => s.PrepareCorrection, new PrepareRequest { ActionId = action.Descriptor.Id, TechnicianCode = code });

    private Task<CorrectionReply> ConfirmAsync(CallerIdentity caller, string token) =>
        _agent.CallAsync<TokenRequest, CorrectionReply>(caller, s => s.ConfirmCorrection, new TokenRequest { Token = token });

    private async Task<CorrectionReply> RunAsync(CallerIdentity caller, FakeAction action, string code = "") =>
        await ConfirmAsync(caller, (await PrepareAsync(caller, action, code)).Token);

    private Task<CorrectionReply> UndoAsync(CallerIdentity caller, string executionId, string code = "") =>
        _agent.CallAsync<UndoRequest, CorrectionReply>(caller, s => s.UndoCorrection, new UndoRequest { ExecutionId = executionId, TechnicianCode = code });

    private Task<SettingsReply> UpdateAsync(CallerIdentity caller, SettingsUpdate request) =>
        _agent.CallAsync<SettingsUpdate, SettingsReply>(caller, s => s.UpdateSettings, request);
}
