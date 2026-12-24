using NSubstitute;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Core.Tests;

public sealed class CorrectionExecutorTests : IDisposable
{
    private static readonly CallerIdentity Alice = new("S-1-5-21-1-1001", "PC\\alice");
    private static readonly CallerIdentity Mallory = new("S-1-5-21-1-1002", "PC\\mallory");
    private static readonly Dictionary<string, string> NoParameters = [];

    private readonly ManualTimeProvider _time = new(Measurements.T0);
    private readonly InMemoryJournal _journal = new();
    private readonly InMemoryAudit _audit = new();
    private readonly IRestorePointService _restorePoints = Substitute.For<IRestorePointService>();
    private readonly IAlertVerifier _verifier = Substitute.For<IAlertVerifier>();
    private readonly RecordingAction _lowRisk = new(RecordingAction.Describe("ACT-LOW"));
    private readonly RecordingAction _mediumRisk = new(RecordingAction.Describe("ACT-MEDIUM", RiskLevel.Moyen));
    private readonly CorrectionExecutor _executor;

    public CorrectionExecutorTests()
    {
        _restorePoints.CreateAsync(default!, default).ReturnsForAnyArgs(new RestorePointResult(true, "ok"));
        _verifier.VerifyAsync(default, default).ReturnsForAnyArgs(VerificationResult.Resolue);
        _executor = new CorrectionExecutor(new ActionCatalog([_lowRisk, _mediumRisk]), _journal, _audit, _restorePoints, _verifier, _time);
    }

    public void Dispose() => _executor.Dispose();

    // Critère d'acceptation V1 : « Aucune action exécutée sans validation, vérifié par un test automatisé ».
    [Fact]
    public async Task NoActionRunsWithoutAPreparedAndValidatedCard()
    {
        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.ExecuteAsync("jeton-invente", Alice, default));

        Assert.Equal(0, _lowRisk.Executions);
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public async Task PreparingAloneDoesNotRunAnything()
    {
        await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        Assert.Equal(0, _lowRisk.Executions);
    }

    [Fact]
    public async Task AnotherUserCannotValidateTheCard()
    {
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.ExecuteAsync(card.Token, Mallory, default));
        Assert.Equal(0, _lowRisk.Executions);
    }

    [Fact]
    public async Task AValidationCanOnlyBeUsedOnce()
    {
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        await _executor.ExecuteAsync(card.Token, Alice, default);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.ExecuteAsync(card.Token, Alice, default));
        Assert.Equal(1, _lowRisk.Executions);
    }

    [Fact]
    public async Task AnExpiredValidationIsRejected()
    {
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        _time.Advance(CorrectionExecutor.ValidationWindow + TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.ExecuteAsync(card.Token, Alice, default));
        Assert.Equal(0, _lowRisk.Executions);
    }

    [Fact]
    public async Task ActionsOutsideTheCatalogDoNotExist()
    {
        await Assert.ThrowsAsync<UnknownActionException>(() => _executor.PrepareAsync("ACT-FORMAT-C", null, NoParameters, Alice, default));
    }

    [Fact]
    public async Task UnexpectedParametersAreRejected()
    {
        var parameters = new Dictionary<string, string> { ["commande"] = "del /s /q C:\\" };

        await Assert.ThrowsAsync<ActionParameterException>(() => _executor.PrepareAsync("ACT-LOW", null, parameters, Alice, default));
    }

    [Fact]
    public async Task ASuccessfulCorrectionIsBackedUpVerifiedAndAudited()
    {
        var alertId = Guid.NewGuid();
        var card = await _executor.PrepareAsync("ACT-LOW", alertId, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Reussie, result.State);
        Assert.Equal(VerificationResult.Resolue, result.Verification);
        var record = _journal.Records[result.ExecutionId!.Value];
        Assert.NotNull(record.Backup);
        Assert.Equal(Alice, record.ValidatedBy);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal("ACT-LOW", entry.ActionId);
        Assert.Equal(Alice.UserName, entry.ValidatedBy);
        await _restorePoints.ReceivedWithAnyArgs(1).CreateAsync(default!, default);
    }

    [Fact]
    public async Task ALowRiskActionContinuesWhenNoRestorePointCanBeCreated()
    {
        _restorePoints.CreateAsync(default!, default).ReturnsForAnyArgs(new RestorePointResult(false, "disque plein"));
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Reussie, result.State);
        Assert.Contains("Point de restauration non créé", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, _lowRisk.Executions);
    }

    [Fact]
    public async Task ActionsOnPersonalFilesSkipTheRestorePoint()
    {
        var files = new RecordingAction(RecordingAction.Describe("ACT-FILES", RiskLevel.Moyen) with { TouchesSystem = false });
        using var executor = new CorrectionExecutor(new ActionCatalog([files]), _journal, _audit, _restorePoints, _verifier, _time);
        var card = await executor.PrepareAsync("ACT-FILES", null, NoParameters, Alice, default);

        await executor.ExecuteAsync(card.Token, Alice, default);

        await _restorePoints.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
        Assert.Equal(1, files.Executions);
    }

    [Fact]
    public async Task OnlyActionsMarkedAutomaticRunWithoutValidation()
    {
        var automatic = new RecordingAction(RecordingAction.Describe("ACT-AUTO") with { Automatic = true });
        using var executor = new CorrectionExecutor(new ActionCatalog([_lowRisk, _mediumRisk, automatic]), _journal, _audit, _restorePoints, _verifier, _time);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAutomaticAsync("ACT-LOW", null, default));
        await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAutomaticAsync("ACT-MEDIUM", null, default));
        var result = await executor.ExecuteAutomaticAsync("ACT-AUTO", Guid.NewGuid(), default);

        Assert.Equal(0, _lowRisk.Executions + _mediumRisk.Executions);
        Assert.Equal(ExecutionState.Reussie, result.State);
        var record = _journal.Records[result.ExecutionId!.Value];
        Assert.Equal(ExecutionOrigin.Automatique, record.Origin);
        Assert.Equal(CallerIdentity.Automatic, record.ValidatedBy);
        Assert.Equal(nameof(ExecutionOrigin.Automatique), Assert.Single(_audit.Entries).Origin);
    }

    [Fact]
    public async Task AnAutomaticFlagNeverOverridesRiskOrParameters()
    {
        var risky = new RecordingAction(RecordingAction.Describe("ACT-AUTO-RISKY", RiskLevel.Moyen) with { Automatic = true });
        var parameterised = new RecordingAction(RecordingAction.Describe("ACT-AUTO-PARAM") with { Automatic = true, ParameterNames = ["cible"] });
        using var executor = new CorrectionExecutor(new ActionCatalog([risky, parameterised]), _journal, _audit, _restorePoints, _verifier, _time);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAutomaticAsync("ACT-AUTO-RISKY", null, default));
        await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAutomaticAsync("ACT-AUTO-PARAM", null, default));
        Assert.Equal(0, risky.Executions + parameterised.Executions);
    }

    [Fact]
    public async Task AMediumRiskActionCreatesARestorePointFirst()
    {
        var card = await _executor.PrepareAsync("ACT-MEDIUM", null, NoParameters, Alice, default);

        await _executor.ExecuteAsync(card.Token, Alice, default);

        await _restorePoints.ReceivedWithAnyArgs(1).CreateAsync(default!, default);
        Assert.Equal(1, _mediumRisk.Executions);
    }

    [Fact]
    public async Task AMediumRiskActionIsNotAppliedWithoutARestorePoint()
    {
        _restorePoints.CreateAsync(default!, default).ReturnsForAnyArgs(new RestorePointResult(false, "désactivé"));
        var card = await _executor.PrepareAsync("ACT-MEDIUM", null, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Echouee, result.State);
        Assert.Equal(0, _mediumRisk.Executions);
    }

    [Fact]
    public async Task AFailedActionIsRolledBack()
    {
        _lowRisk.Fail = true;
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Echouee, result.State);
        Assert.Equal(1, _lowRisk.Undos);
    }

    [Fact]
    public async Task ACorrectionCanBeUndone()
    {
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        var undo = await _executor.UndoAsync(result.ExecutionId!.Value, Alice, default);

        Assert.Equal(ExecutionState.Annulee, undo.State);
        Assert.Equal(1, _lowRisk.Undos);
        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.UndoAsync(result.ExecutionId!.Value, Alice, default));
    }

    [Fact]
    public async Task InterruptedCorrectionsAreRolledBackAtStartup()
    {
        var id = Guid.NewGuid();
        await _journal.BeginAsync(new ExecutionRecord(id, "ACT-LOW", null, ExecutionOrigin.Utilisateur, NoParameters, Alice, Measurements.T0, Measurements.T0, null, ExecutionState.EnCours, "{}", null, VerificationResult.NonApplicable, null), default);

        var recovered = await _executor.RecoverInterruptedAsync(default);

        Assert.Equal(1, recovered);
        Assert.Equal(ExecutionState.AnnuleeAuRedemarrage, _journal.Records[id].State);
        Assert.Equal(1, _lowRisk.Undos);
        Assert.Equal("Reprise", Assert.Single(_audit.Entries).Kind);
    }

    [Fact]
    public async Task ClosingTheApplicationDoesNotStopAStartedCorrection()
    {
        using var call = new CancellationTokenSource();
        _lowRisk.Work = async token =>
        {
            await call.CancelAsync();
            token.ThrowIfCancellationRequested();
        };
        var card = await _executor.PrepareAsync("ACT-LOW", Guid.NewGuid(), NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, call.Token);

        Assert.Equal(ExecutionState.Reussie, result.State);
        Assert.Equal(ExecutionState.Reussie, _journal.Records[result.ExecutionId!.Value].State);
        Assert.Single(_audit.Entries);
    }

    [Fact]
    public async Task AFailedBackupEndsTheCorrectionWithATrace()
    {
        _lowRisk.BackupError = new IOException("disque plein");
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Echouee, result.State);
        Assert.Equal(0, _lowRisk.Executions);
        Assert.Contains("disque plein", Assert.Single(_audit.Entries).Details, StringComparison.Ordinal);
        Assert.Empty(await _journal.ListInProgressAsync(default));
    }

    [Fact]
    public async Task AnImpossibleVerificationDoesNotTurnASuccessIntoAFailure()
    {
        _verifier.VerifyAsync(default, default).ReturnsForAnyArgs(Task.FromException<VerificationResult>(new InvalidOperationException("capteur absent")));
        var card = await _executor.PrepareAsync("ACT-LOW", Guid.NewGuid(), NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Reussie, result.State);
        Assert.Equal(VerificationResult.Indeterminee, result.Verification);
        Assert.Equal(0, _lowRisk.Undos);
    }

    [Fact]
    public async Task StoppingTheServiceLeavesTheCorrectionToBeResumed()
    {
        using var shutdown = new CancellationTokenSource();
        var action = new RecordingAction(RecordingAction.Describe("ACT-LONG"))
        {
            Work = async token =>
            {
                await shutdown.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };
        using var stopping = new CorrectionExecutor(new ActionCatalog([action]), _journal, _audit, _restorePoints, _verifier, _time, shutdown: shutdown.Token);
        var card = await stopping.PrepareAsync("ACT-LONG", null, NoParameters, Alice, default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.ExecuteAsync(card.Token, Alice, default));

        Assert.Null(stopping.Current);
        Assert.NotNull(Assert.Single(await _journal.ListInProgressAsync(default)).Backup);
        using var restarted = new CorrectionExecutor(new ActionCatalog([action]), _journal, _audit, _restorePoints, _verifier, _time);
        Assert.Equal(1, await restarted.RecoverInterruptedAsync(default));
        Assert.Equal(1, action.Undos);
    }

    [Fact]
    public async Task ARecoveryThatMustWaitIsTriedAgainLater()
    {
        var id = Guid.NewGuid();
        await _journal.BeginAsync(new ExecutionRecord(id, "ACT-LOW", null, ExecutionOrigin.Utilisateur, NoParameters, Alice, Measurements.T0, Measurements.T0, null, ExecutionState.EnCours, "{}", null, VerificationResult.NonApplicable, null), default);
        _lowRisk.UndoError = new RecoveryPostponedException("session fermée");

        Assert.Equal(0, await _executor.RecoverInterruptedAsync(default));
        Assert.True(_executor.RecoveryPending);
        Assert.Equal(ExecutionState.EnCours, _journal.Records[id].State);

        _lowRisk.UndoError = null;
        Assert.Equal(1, await _executor.RecoverInterruptedAsync(default));
        Assert.False(_executor.RecoveryPending);
    }

    [Fact]
    public async Task ARecoveryNeverTouchesARunningCorrection()
    {
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        _lowRisk.Work = _ =>
        {
            started.SetResult();
            return finish.Task;
        };
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        var running = _executor.ExecuteAsync(card.Token, Alice, default);
        await started.Task;

        var recovery = _executor.RecoverInterruptedAsync(default);
        Assert.False(recovery.IsCompleted);
        finish.SetResult();

        Assert.Equal(ExecutionState.Reussie, (await running).State);
        Assert.Equal(0, await recovery);
        Assert.Equal(0, _lowRisk.Undos);
    }

    [Fact]
    public async Task ADiskIsNotRepairedDuringATest()
    {
        var repair = new RecordingAction(RecordingAction.Describe("ACT-EXT-TEST"));
        var disks = new DiskActivity();
        using var executor = new CorrectionExecutor(new ActionCatalog([repair]), _journal, _audit, _restorePoints, _verifier, _time, disks);
        Assert.True(disks.TryBeginTest());
        var card = await executor.PrepareAsync("ACT-EXT-TEST", null, NoParameters, Alice, default);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAsync(card.Token, Alice, default));
        Assert.Equal(0, repair.Executions);

        disks.EndTest();
        card = await executor.PrepareAsync("ACT-EXT-TEST", null, NoParameters, Alice, default);
        Assert.Equal(ExecutionState.Reussie, (await executor.ExecuteAsync(card.Token, Alice, default)).State);
        Assert.True(disks.TryBeginTest());
    }

    [Fact]
    public async Task ARepairRefusedDuringASearchForDeletedFilesSaysSo()
    {
        var repair = new RecordingAction(RecordingAction.Describe("ACT-EXT-TEST"));
        var disks = new DiskActivity();
        using var executor = new CorrectionExecutor(new ActionCatalog([repair]), _journal, _audit, _restorePoints, _verifier, _time, disks);
        Assert.True(disks.TryBeginRecovery());
        var card = await executor.PrepareAsync("ACT-EXT-TEST", null, NoParameters, Alice, default);

        var refusal = await Assert.ThrowsAsync<CorrectionRejectedException>(() => executor.ExecuteAsync(card.Token, Alice, default));

        Assert.Contains("fichiers supprimés est en cours", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, repair.Executions);
        disks.EndRecovery();
        Assert.True(disks.TryBeginRepair());
        Assert.False(disks.TryBeginRecovery());
    }

    [Fact]
    public async Task RefusingACardDestroysItsToken()
    {
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        await _executor.CancelAsync(card.Token, Alice, default);

        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.ExecuteAsync(card.Token, Alice, default));
        Assert.Equal("Refus", Assert.Single(_audit.Entries).Kind);
    }

    [Fact]
    public async Task EachStepIsShownAndStartsWithoutAPercentage()
    {
        var seen = new List<CorrectionProgress?>();
        void See() => seen.Add(_executor.Current);
        _restorePoints.CreateAsync(default!, default).ReturnsForAnyArgs(_ =>
        {
            See();
            return new RestorePointResult(true, "ok");
        });
        _lowRisk.BackingUp = See;
        _lowRisk.Work = _ =>
        {
            See();
            _lowRisk.Progress!.Report(62.3);
            See();
            return Task.CompletedTask;
        };
        _verifier.VerifyAsync(default, default).ReturnsForAnyArgs(_ =>
        {
            See();
            return VerificationResult.Resolue;
        });
        var card = await _executor.PrepareAsync("ACT-LOW", Guid.NewGuid(), NoParameters, Alice, default);
        Assert.Null(_executor.Current);

        await _executor.ExecuteAsync(card.Token, Alice, default);

        CorrectionProgress?[] expected =
        [
            new(Alice.UserSid, card.Token, "Création du point de restauration", null),
            new(Alice.UserSid, card.Token, "Sauvegarde de l'état actuel", null),
            new(Alice.UserSid, card.Token, "Correction en cours", null),
            new(Alice.UserSid, card.Token, "Correction en cours", 62.3),
            new(Alice.UserSid, card.Token, "Vérification du résultat", null),
        ];
        Assert.Equal(expected, seen);
        Assert.Null(_executor.Current);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(150, 100)]
    public async Task ThePercentageStaysBetweenZeroAndAHundred(double reported, double expected)
    {
        double? seen = null;
        _lowRisk.Work = _ =>
        {
            _lowRisk.Progress!.Report(reported);
            seen = _executor.Current!.Percent;
            return Task.CompletedTask;
        };
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(expected, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingIsShownAnymoreAfterAFailure(bool exception)
    {
        CorrectionProgress? seen = null;
        _lowRisk.Fail = true;
        _lowRisk.Work = _ =>
        {
            seen = _executor.Current;
            return exception ? Task.FromException(new InvalidOperationException("outil absent")) : Task.CompletedTask;
        };
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);

        var result = await _executor.ExecuteAsync(card.Token, Alice, default);

        Assert.Equal(ExecutionState.Echouee, result.State);
        Assert.NotNull(seen);
        Assert.Null(_executor.Current);
    }

    /// <summary>Un outil arrêté pour dépassement de délai peut encore donner un pourcentage après la fin de sa correction.</summary>
    [Fact]
    public async Task AToolThatOutlivesItsCorrectionNoLongerCounts()
    {
        var first = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        await _executor.ExecuteAsync(first.Token, Alice, default);
        var late = _lowRisk.Progress!;

        late.Report(80);
        Assert.Null(_executor.Current);

        var seen = new List<CorrectionProgress?>();
        _lowRisk.Work = _ =>
        {
            late.Report(80);
            seen.Add(_executor.Current);
            _lowRisk.Progress!.Report(10);
            late.Report(90);
            seen.Add(_executor.Current);
            return Task.CompletedTask;
        };
        var second = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        await _executor.ExecuteAsync(second.Token, Alice, default);

        CorrectionProgress?[] expected =
        [
            new(Alice.UserSid, second.Token, "Correction en cours", null),
            new(Alice.UserSid, second.Token, "Correction en cours", 10),
        ];
        Assert.Equal(expected, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndoIsShownUntilItEnds(bool failure)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lowRisk.UndoWork = () =>
        {
            started.SetResult();
            return finish.Task;
        };
        _lowRisk.UndoError = failure ? new IOException("fichier verrouillé") : null;
        var card = await _executor.PrepareAsync("ACT-LOW", null, NoParameters, Alice, default);
        var id = (await _executor.ExecuteAsync(card.Token, Alice, default)).ExecutionId!.Value;

        var undo = _executor.UndoAsync(id, Alice, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var seen = _executor.Current;
        finish.SetResult();

        Assert.Equal(failure ? ExecutionState.Reussie : ExecutionState.Annulee, (await undo).State);
        Assert.NotNull(seen);
        Assert.Equal((Alice.UserSid, "Retour à l'état précédent", null), (seen.UserSid, seen.Step, seen.Percent));
        Assert.Null(_executor.Current);
    }

    [Fact]
    public async Task ARefusedUndoShowsNothing()
    {
        await Assert.ThrowsAsync<CorrectionRejectedException>(() => _executor.UndoAsync(Guid.NewGuid(), Alice, default));

        Assert.Null(_executor.Current);
    }
}
