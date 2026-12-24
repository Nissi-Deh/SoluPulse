using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SoluPulse.Agent.Monitoring;
using SoluPulse.Agent.Security;
using SoluPulse.Contracts;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows;
using SoluPulse.Storage;

namespace SoluPulse.Agent.Grpc;

/// <summary>
/// API locale du service. <see cref="AccessInterceptor"/> authentifie l'utilisateur Windows de
/// l'application cliente et vérifie ses droits avant chaque appel ; les corrections passent exclusivement par l'exécuteur et son jeton de validation.
/// </summary>
internal sealed class AgentGrpcService(
    AgentState state,
    DiagnosticRunner runner,
    CorrectionExecutor executor,
    ActionCatalog catalog,
    AlertStore alerts,
    AlertCare care,
    IAlertVerifier verifier,
    MeasurementStore measurements,
    InventoryStore inventory,
    ExecutionJournal journal,
    SqliteAuditLog audit,
    SettingsService settings,
    SnapshotService snapshots,
    EventHub events,
    AlertMapper mapper,
    TechnicianLock technician,
    WeeklySummaryService summaries,
    UpdateService updates,
    ProcessorModeService processorModes,
    ExternalDiskService externalDisks,
    FileRecoveryService recovery,
    IHostApplicationLifetime lifetime,
    ILogger<AgentGrpcService> logger) : AgentService.AgentServiceBase
{
    [Requires(RpcAccess.Utilisateur)]
    public override Task<StatusReply> GetStatus(Empty request, ServerCallContext context)
    {
        return runner.StatusAsync(context.CancellationToken);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<AlertList> ListAlerts(ListAlertsRequest request, ServerCallContext context)
    {
        var list = request.IncludeResolved
            ? await alerts.ListRecentAsync(Math.Clamp(request.Limit == 0 ? 100 : request.Limit, 1, 500), context.CancellationToken)
            : await alerts.ListActiveAsync(context.CancellationToken);
        var reply = new AlertList();
        var handled = await care.CurrentAsync(context.CancellationToken);
        reply.Alerts.AddRange(list.Select(a => mapper.Alert(a, state.Engine.FindRule(a.RuleId), handled.GetValueOrDefault((a.RuleId, a.Subject)))));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<AlertInfo> GetAlert(AlertRequest request, ServerCallContext context)
    {
        return await AlertInfoAsync(await FindAlertAsync(request.Id, context.CancellationToken), context.CancellationToken);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<AlertCheckReply> CheckAlert(AlertRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        var alert = await FindAlertAsync(request.Id, context.CancellationToken);
        var verification = await verifier.VerifyAsync(alert.Id, context.CancellationToken);
        await runner.EvaluateAsync(context.CancellationToken);

        string result;
        if (verification == VerificationResult.Resolue)
        {
            result = "resolue";
        }
        else if (await runner.CloseIfGoneAsync(alert, context.CancellationToken))
        {
            result = "disparue";
        }
        else if (verification == VerificationResult.Persistante && state.Engine.FindRule(alert.RuleId)?.CounterWindow is not null)
        {
            // Mettre en observation retire l'alerte du score : comme pour l'ignorer, il faut en avoir le droit.
            var allowed = caller.Administrator && !(await settings.GetAsync(context.CancellationToken)).SimpleMode;
            result = allowed && await care.ObserveAsync(alert, context.CancellationToken) ? "observation" : "compteur";
        }
        else
        {
            result = verification == VerificationResult.Persistante ? "persistante" : "indeterminee";
        }

        await runner.PublishStatusAsync(context.CancellationToken);
        var refreshed = await FindAlertAsync(request.Id, context.CancellationToken);
        return new AlertCheckReply { Result = result, Alert = await AlertInfoAsync(refreshed, context.CancellationToken) };
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<AlertInfo> SetAlertIgnored(AlertIgnoreRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        var alert = await FindAlertAsync(request.Id, context.CancellationToken);
        if (request.Ignored)
        {
            RequireAdministrator(true, caller, $"alerte ignorée {alert.RuleId}");
            if ((await settings.GetAsync(context.CancellationToken)).SimpleMode)
            {
                await RequireTechnicianAsync(request.TechnicianCode, caller, $"alerte ignorée {alert.RuleId}", context.CancellationToken);
            }

            await care.IgnoreAsync(alert, context.CancellationToken);
        }
        else
        {
            // Remettre une alerte en avant ne cache rien : tout le monde peut le faire.
            await care.RestoreAsync(alert, context.CancellationToken);
        }

        var title = state.Engine.FindRule(alert.RuleId)?.Title ?? alert.RuleId;
        var now = DateTimeOffset.UtcNow;
        await audit.AppendAsync(new Core.Audit.AuditEntry(now, "Alerte", null, null, alert.Id, "Utilisateur", caller.UserName, now, request.Ignored ? "Ignorée" : "Remise dans la liste", $"{title} ({alert.RuleId})"), context.CancellationToken);
        await runner.PublishStatusAsync(context.CancellationToken);
        return await AlertInfoAsync(alert, context.CancellationToken);
    }

    private async Task<Core.Alert> FindAlertAsync(string alertId, CancellationToken cancellationToken) =>
        Guid.TryParse(alertId, out var id) && await alerts.GetAsync(id, cancellationToken) is { } alert
            ? alert
            : throw new RpcException(new Status(StatusCode.NotFound, "Alerte introuvable."));

    private async Task<AlertInfo> AlertInfoAsync(Core.Alert alert, CancellationToken cancellationToken) =>
        mapper.Alert(alert, state.Engine.FindRule(alert.RuleId), await care.FindAsync(alert, cancellationToken));

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<StatusReply> RunDiagnostic(Empty request, ServerCallContext context)
    {
        await runner.RunFullDiagnosticAsync(context.CancellationToken);
        return await runner.StatusAsync(context.CancellationToken);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<ActionList> ListActions(Empty request, ServerCallContext context)
    {
        var reply = new ActionList();
        reply.Actions.AddRange(catalog.Descriptors.Select(mapper.Action));
        return Task.FromResult(reply);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<ChoicesReply> GetActionChoices(ChoicesRequest request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var action = Guard(() => catalog.Get(request.ActionId));
        if (action is not IActionParameterChoices source || !(action.Descriptor.ParameterNames ?? []).Contains(request.Parameter))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Paramètre inconnu pour cette action."));
        }

        RequireAdministrator(action.Descriptor.RequiresAdministrator, caller, $"choix de {request.ActionId}");
        var choices = await source.GetChoicesAsync(request.Parameter, caller, context.CancellationToken);
        var reply = new ChoicesReply();
        reply.Choices.AddRange(choices.Select(c => new Choice { Value = c.Value, Label = c.Label, Detail = c.Detail ?? "" }));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<CorrectionCard> PrepareCorrection(PrepareRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        Guid? alertId = Guid.TryParse(request.AlertId, out var id) ? id : null;
        var parameters = request.Parameters.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (catalog.Contains(request.ActionId))
        {
            var descriptor = catalog.Get(request.ActionId).Descriptor;
            RequireAdministrator(descriptor.RequiresAdministrator, caller, $"correction {request.ActionId}");
            await settings.GetAsync(context.CancellationToken);
            if (technician.IsTechnicianOnly(descriptor))
            {
                await RequireTechnicianAsync(request.TechnicianCode, caller, $"correction {request.ActionId}", context.CancellationToken);
            }
        }

        var prepared = await GuardAsync(() => executor.PrepareAsync(request.ActionId, alertId, parameters, caller, context.CancellationToken));
        var card = new CorrectionCard
        {
            Token = prepared.Token,
            Action = mapper.Action(prepared.Action),
            Estimate = prepared.Estimate.Summary ?? "",
            ExpiresAt = AlertMapper.Time(prepared.ExpiresAt),
        };
        foreach (var (key, value) in prepared.Parameters)
        {
            card.Parameters[key] = value;
        }

        return card;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<CorrectionReply> ConfirmCorrection(TokenRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        logger.LogInformation("Validation de correction reçue de {User}.", caller.UserName);
        var result = await GuardAsync(() => executor.ExecuteAsync(request.Token, caller, context.CancellationToken));
        await runner.EvaluateAsync(lifetime.ApplicationStopping);
        var observed = false;
        if (result.State == ExecutionState.Reussie && result.ExecutionId is { } executionId
            && await journal.GetAsync(executionId, lifetime.ApplicationStopping) is { } record)
        {
            runner.RefreshDiskUsageAfter(record.ActionId, lifetime.ApplicationStopping);

            // La réparation est faite, mais la règle compte encore les incidents passés : on surveille leur retour.
            if (result.Verification == VerificationResult.Persistante && record.AlertId is { } alertId
                && catalog.Contains(record.ActionId) && catalog.Get(record.ActionId).Descriptor.Kind != ActionKind.Guide
                && await alerts.GetAsync(alertId, lifetime.ApplicationStopping) is { State: Core.AlertState.Active } alert
                && await care.ObserveAsync(alert, lifetime.ApplicationStopping))
            {
                observed = true;
                await runner.PublishStatusAsync(lifetime.ApplicationStopping);
            }
        }

        var reply = Reply(result);
        if (observed)
        {
            reply.Verification = "Observation";
        }

        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<WorkProgressReply> GetWorkProgress(WorkProgressRequest request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var reply = new WorkProgressReply();
        if (executor.Current is { } current)
        {
            // Toute autre correction n'est que signalée : ni son étape, ni son avancement.
            if (current.Key == request.Token && string.Equals(current.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                reply.Step = current.Step;
                if (current.Percent is { } percent)
                {
                    reply.CorrectionPercent = percent;
                }
            }
            else
            {
                reply.Waiting = true;
            }
        }

        if (state.DiagnosticRunning)
        {
            reply.DiagnosticPercent = state.DiagnosticPercent;
        }

        return Task.FromResult(reply);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<Empty> CancelCorrection(TokenRequest request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        await executor.CancelAsync(request.Token, caller, context.CancellationToken);
        return new Empty();
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<CorrectionReply> UndoCorrection(UndoRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        if (!Guid.TryParse(request.ExecutionId, out var id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Identifiant invalide."));
        }

        if (await journal.GetAsync(id, context.CancellationToken) is { } execution && catalog.Contains(execution.ActionId))
        {
            var descriptor = catalog.Get(execution.ActionId).Descriptor;
            RequireAdministrator(descriptor.RequiresAdministrator, caller, $"annulation {execution.ActionId}");
            if (descriptor.PersonalFiles && !string.Equals(execution.ValidatedBy.UserSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Cette correction concerne les fichiers d'un autre compte : seul ce compte peut l'annuler."));
            }

            // Comme pour la lancer : sinon le mode simplifié laisserait défaire le travail du technicien.
            await settings.GetAsync(context.CancellationToken);
            if (technician.IsTechnicianOnly(descriptor))
            {
                await RequireTechnicianAsync(request.TechnicianCode, caller, $"annulation {execution.ActionId}", context.CancellationToken);
            }
        }

        var result = await GuardAsync(() => executor.UndoAsync(id, caller, context.CancellationToken));
        return Reply(result);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<ExecutionList> ListExecutions(ListRequest request, ServerCallContext context)
    {
        var records = await journal.ListRecentAsync(Math.Clamp(request.Limit == 0 ? 50 : request.Limit, 1, 500), context.CancellationToken);
        var caller = AccessInterceptor.Caller(context);
        var reply = new ExecutionList();
        reply.Executions.AddRange(records.Select(r => mapper.Execution(PersonalData.For(r, caller))));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<MetricList> GetLiveMetrics(Empty request, ServerCallContext context)
    {
        var reply = new MetricList();
        reply.Metrics.AddRange(state.Latest().Values.OrderBy(m => m.Metric, StringComparer.Ordinal).Select(m => new Contracts.MetricInfo
        {
            Metric = m.Metric,
            Unit = m.Unit,
            LastValue = m.Value,
            LastSeen = AlertMapper.Time(m.Timestamp),
        }));
        return Task.FromResult(reply);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<MetricList> ListMetrics(Empty request, ServerCallContext context)
    {
        var reply = new MetricList();
        reply.Metrics.AddRange((await measurements.ListMetricsAsync(context.CancellationToken)).Select(m => new Contracts.MetricInfo
        {
            Metric = m.Metric,
            Unit = m.Unit,
            LastValue = m.LastValue,
            LastSeen = AlertMapper.Time(m.LastSeen),
        }));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<HistoryReply> GetHistory(HistoryRequest request, ServerCallContext context)
    {
        var to = request.To?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow;
        var from = request.From?.ToDateTimeOffset() ?? to.AddDays(-1);
        var points = await measurements.HistoryAsync(request.Metric, from, to, Math.Clamp(request.MaxPoints == 0 ? 300 : request.MaxPoints, 10, 2000), context.CancellationToken);
        var reply = new HistoryReply { Metric = request.Metric };
        reply.Points.AddRange(points.Select(p => new Contracts.HistoryPoint { At = AlertMapper.Time(p.Timestamp), Value = p.Value, Min = p.Min, Max = p.Max }));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<InventoryReply> GetInventory(Empty request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var reply = new InventoryReply();
        foreach (var item in await inventory.ListAsync(context.CancellationToken))
        {
            if (PersonalData.For(item.Kind, item.Json, caller) is { } json)
            {
                reply.Items.Add(new InventoryItem { Kind = item.Kind, At = AlertMapper.Time(item.Timestamp), Json = json });
            }
        }

        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<SettingsReply> GetSettings(Empty request, ServerCallContext context)
    {
        return await SettingsReplyAsync(AccessInterceptor.Caller(context), context.CancellationToken);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<SettingsReply> UpdateSettings(SettingsUpdate request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var unknown = request.ThresholdOverrides.Keys.Concat(request.ResetThresholds).Where(id => state.Engine.FindRule(id) is null).ToList();

        // Un compte standard ne règle que les notifications ; en mode simplifié, un administrateur garde
        // aussi les captures, le reste demande le code du technicien.
        var current = await settings.GetAsync(context.CancellationToken);
        var advanced = request.HasDetailRetentionDays || request.HasInternetProbes || request.HasAutomaticCorrections || request.HasAutomaticUpdateChecks
            || request.ThresholdOverrides.Count > 0 || request.ResetThresholds.Count > 0;
        RequireAdministrator(advanced || request.HasWeeklySnapshots, caller, "réglages avancés");
        if (current.SimpleMode && advanced)
        {
            await RequireTechnicianAsync(request.TechnicianCode, caller, "réglages avancés", context.CancellationToken);
        }

        if (unknown.Count > 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Règles inconnues : {string.Join(", ", unknown)}"));
        }

        await GuardAsync(() => settings.UpdateAsync(
            request.HasNotificationsEnabled ? request.NotificationsEnabled : null,
            request.HasNotificationMinSeverity ? AlertMapper.ParseSeverity(request.NotificationMinSeverity) : null,
            request.HasDetailRetentionDays ? request.DetailRetentionDays : null,
            request.HasInternetProbes ? request.InternetProbes : null,
            request.ThresholdOverrides,
            request.ResetThresholds,
            request.HasAutomaticCorrections ? request.AutomaticCorrections : null,
            request.HasWeeklySnapshots ? request.WeeklySnapshots : null,
            request.HasAutomaticUpdateChecks ? request.AutomaticUpdateChecks : null,
            context.CancellationToken));
        logger.LogInformation("Paramètres modifiés par {User}.", caller.UserName);
        await runner.EvaluateAsync(context.CancellationToken);
        return await SettingsReplyAsync(caller, context.CancellationToken);
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<SettingsReply> SetSimpleMode(SimpleModeRequest request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var current = await settings.GetAsync(context.CancellationToken);
        if (request.Enabled)
        {
            if (current.SimpleMode)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Pour changer le code du technicien, désactivez d'abord le mode simplifié."));
            }

            if (!TechnicianLock.IsValidFormat(request.TechnicianCode))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Le code du technicien doit compter de 6 à 12 chiffres."));
            }

            await settings.SetSimpleModeAsync(true, TechnicianLock.Hash(request.TechnicianCode), context.CancellationToken);
        }
        else if (current.SimpleMode)
        {
            await RequireTechnicianAsync(request.TechnicianCode, caller, "désactivation du mode simplifié", context.CancellationToken);
            await settings.SetSimpleModeAsync(false, null, context.CancellationToken);
        }

        await audit.AppendAsync(new Core.Audit.AuditEntry(DateTimeOffset.UtcNow, "Mode simplifié", null, null, null, "Utilisateur", caller.UserName, DateTimeOffset.UtcNow, request.Enabled ? "Activé" : "Désactivé", null), context.CancellationToken);
        logger.LogInformation("Mode simplifié {State} par {User}.", request.Enabled ? "activé" : "désactivé", caller.UserName);
        return await SettingsReplyAsync(caller, context.CancellationToken);
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<WeeklySummaryReply> GetWeeklySummary(Empty request, ServerCallContext context)
    {
        return await summaries.LatestAsync(context.CancellationToken) is { } summary
            ? new WeeklySummaryReply { Available = true, CreatedAt = AlertMapper.Time(summary.CreatedAt), Title = summary.Title, Text = summary.Text }
            : new WeeklySummaryReply { Available = false };
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<UpdateInfo> GetUpdateInfo(Empty request, ServerCallContext context)
    {
        return Task.FromResult(UpdateReply(null));
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<UpdateInfo> CheckUpdates(Empty request, ServerCallContext context)
    {
        await updates.CheckAsync(context.CancellationToken);
        return UpdateReply(null);
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<UpdateInfo> InstallUpdate(Empty request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var (_, message) = await GuardAsync(() => updates.InstallAsync(caller, context.CancellationToken));
        return UpdateReply(message);
    }

    private UpdateInfo UpdateReply(string? message)
    {
        var state = updates.State;
        return new UpdateInfo
        {
            Available = state.Available is not null,
            Version = state.Available?.Version.ToString(3) ?? "",
            PageUrl = state.Available?.PageUrl ?? "",
            CanInstall = state.Available?.CanInstall == true,
            Checked = state.Checked,
            Message = message ?? state.LastError ?? "",
            Lists = state.ListsDescription,
            CurrentVersion = UpdateService.Current.ToString(3),
        };
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<Empty> RefreshApplications(Empty request, ServerCallContext context)
    {
        if (runner.Collectors.FirstOrDefault(c => c.Name == Platform.Windows.Collectors.AppUsageCollector.CollectorName) is { } collector)
        {
            await runner.RunCollectorAsync(collector, waitIfRunning: true, context.CancellationToken);
        }

        return new Empty();
    }

    /// <summary>Les valeurs sont bornées : l'historique ne garde que des mesures plausibles.</summary>
    [Requires(RpcAccess.Utilisateur)]
    public override async Task<Empty> RecordSpeedTest(SpeedTestResult request, ServerCallContext context)
    {
        if (!Plausible(request.DownloadMbps, 100_000) || !Plausible(request.UploadMbps, 100_000) || !Plausible(request.LatencyMs, 60_000))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Résultat de test de débit invalide."));
        }

        var now = DateTimeOffset.UtcNow;
        await measurements.InsertAsync(
        [
            new Core.Measurement(now, "reseau.test_debit.descendant_mbps", request.DownloadMbps, "Mbit/s", "test_debit"),
            new Core.Measurement(now, "reseau.test_debit.montant_mbps", request.UploadMbps, "Mbit/s", "test_debit"),
            new Core.Measurement(now, "reseau.test_debit.latence_ms", request.LatencyMs, "ms", "test_debit"),
        ], context.CancellationToken);
        return new Empty();

        static bool Plausible(double value, double max) => double.IsFinite(value) && value >= 0 && value <= max;
    }

    /// <summary>Refuse l'appel sans le bon code du technicien ; chaque refus est journalisé.</summary>
    private async Task RequireTechnicianAsync(string? code, CallerIdentity caller, string what, CancellationToken cancellationToken)
    {
        var (check, lockState) = await settings.VerifyTechnicianAsync(code, cancellationToken);
        if (check == TechnicianCheck.Accepte)
        {
            return;
        }

        logger.LogWarning("Code du technicien refusé pour {What} ({User}) : {Check}.", what, caller.UserName, check);
        var message = string.IsNullOrEmpty(code)
            ? "Mode simplifié : cette opération est réservée à un technicien. Saisissez son code."
            : technician.Message(check, lockState);
        throw new RpcException(new Status(StatusCode.PermissionDenied, message));
    }

    /// <summary>Au démarrage, une correction interrompue est d'abord annulée : rien d'autre n'agit avant.</summary>
    private void RequireReady()
    {
        if (!state.Ready)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "SoluPulse démarre encore. Réessayez dans quelques instants."));
        }
    }

    /// <summary>Pour les méthodes ouvertes à tous dont certaines demandes agissent sur tout le PC.</summary>
    private void RequireAdministrator(bool required, CallerIdentity caller, string what)
    {
        if (required && !caller.Administrator)
        {
            logger.LogWarning("Refusé, compte administrateur demandé : {What} ({User}).", what, caller.UserName);
            throw new RpcException(new Status(StatusCode.PermissionDenied, AccessInterceptor.AdministratorMessage));
        }
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<ExternalDiskList> ListExternalDisks(Empty request, ServerCallContext context)
    {
        return Task.Run(ExternalDiskService.List, context.CancellationToken);
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<OfflineWindowsReport> AnalyzeOfflineWindows(OfflineWindowsRequest request, ServerCallContext context)
    {
        return await GuardAsync(() => Task.Run(() => ExternalDiskService.Analyze(request.Letter), context.CancellationToken));
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<DiskTestList> StartDiskTest(DiskTestRequest request, ServerCallContext context)
    {
        RequireReady();
        var caller = AccessInterceptor.Caller(context);
        try
        {
            return await GuardAsync(() => externalDisks.StartAsync(request, caller, context.CancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
    }

    [Requires(RpcAccess.Administrateur)]
    public override Task<DiskTestList> CancelDiskTest(DiskTestRequest request, ServerCallContext context)
    {
        return Task.FromResult(externalDisks.Cancel(request.Fingerprint));
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<DiskTestList> ListDiskTests(Empty request, ServerCallContext context)
    {
        return Task.FromResult(externalDisks.Tests());
    }

    /// <summary>Administrateur pour toute la récupération : les fichiers supprimés des autres comptes y sont visibles.</summary>
    [Requires(RpcAccess.Administrateur)]
    public override Task<RecoveryVolumeList> ListRecoveryVolumes(Empty request, ServerCallContext context)
    {
        return Task.Run(recovery.Volumes, context.CancellationToken);
    }

    [Requires(RpcAccess.Administrateur)]
    public override Task<RecoveryScanInfo> StartRecoveryScan(RecoveryScanRequest request, ServerCallContext context)
    {
        RequireReady();
        return RecoveryAsync(() => recovery.StartAsync(request, AccessInterceptor.Caller(context), context.CancellationToken));
    }

    [Requires(RpcAccess.Administrateur)]
    public override Task<RecoveryScanInfo> GetRecoveryScan(RecoveryScanId request, ServerCallContext context)
    {
        return RecoveryAsync(() => Task.FromResult(recovery.Get(request.Id, AccessInterceptor.Caller(context))));
    }

    [Requires(RpcAccess.Administrateur)]
    public override Task<DeletedFileList> ListDeletedFiles(DeletedFilesRequest request, ServerCallContext context)
    {
        return RecoveryAsync(() => Task.FromResult(recovery.Files(request, AccessInterceptor.Caller(context))));
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task ReadDeletedFile(DeletedFileRequest request, IServerStreamWriter<DeletedFileChunk> responseStream, ServerCallContext context)
    {
        RequireReady();
        await RecoveryAsync(async () =>
        {
            await recovery.ReadAsync(request, AccessInterceptor.Caller(context), chunk => responseStream.WriteAsync(chunk, context.CancellationToken), context.CancellationToken);
            return true;
        });
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<Empty> CloseRecoveryScan(RecoveryScanId request, ServerCallContext context)
    {
        await recovery.CloseAsync(request.Id, AccessInterceptor.Caller(context));
        return new Empty();
    }

    /// <summary>Un envoi interrompu se termine toujours par une erreur : l'application ne prend pas un début de fichier pour un fichier entier.</summary>
    private static async Task<T> RecoveryAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await GuardAsync(call);
        }
        catch (RecoveryNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
        catch (RecoveryContentException ex)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (Platform.Windows.Recovery.VolumeRemovedException ex)
        {
            // Pas Unavailable : l'application le comprendrait comme « le service ne répond pas ».
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (OperationCanceledException)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Opération arrêtée."));
        }
    }

    [Requires(RpcAccess.Utilisateur)]
    public override Task<ProcessorModeReply> GetProcessorMode(Empty request, ServerCallContext context)
    {
        return Task.FromResult(ProcessorModeReply(processorModes.Current(), ""));
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<ProcessorModeReply> SetProcessorMode(ProcessorModeRequest request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        try
        {
            var mode = await GuardAsync(() => processorModes.SetAsync(request.Mode, caller, context.CancellationToken));
            return ProcessorModeReply(mode, "");
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Mode du processeur non appliqué.");
            return ProcessorModeReply(processorModes.Current(), ex.Message);
        }
    }

    private static ProcessorModeReply ProcessorModeReply(string? mode, string message)
    {
        var reply = new ProcessorModeReply { Supported = mode is not null, Mode = mode ?? "", Message = message };
        reply.Modes.AddRange(Core.Power.ProcessorModes.All.Select(m => new ProcessorModeInfo { Id = m.Id, Label = m.Label, Description = m.Description }));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<SnapshotList> ListSnapshots(Empty request, ServerCallContext context)
    {
        return await SnapshotListAsync(context.CancellationToken);
    }

    [Requires(RpcAccess.Administrateur)]
    public override async Task<SnapshotReply> CreateSnapshot(Empty request, ServerCallContext context)
    {
        var caller = AccessInterceptor.Caller(context);
        var result = await snapshots.CreateManualAsync(caller, context.CancellationToken);
        return new SnapshotReply
        {
            Success = result.Success,
            Message = result.Success ? "Capture créée : vous pourrez revenir à cet état du système." : result.Message,
            List = await SnapshotListAsync(context.CancellationToken),
        };
    }

    private async Task<SnapshotList> SnapshotListAsync(CancellationToken cancellationToken)
    {
        var current = await settings.GetAsync(cancellationToken);
        var points = await Task.Run(RestorePointService.List, cancellationToken);
        var reply = new SnapshotList
        {
            Protection = RestorePointService.Protection() switch
            {
                SystemProtection.Active => "active",
                SystemProtection.BloqueeParStrategie => "bloquee",
                _ => "desactivee",
            },
            WeeklyEnabled = current.WeeklySnapshots,
        };
        reply.Snapshots.AddRange(points.Select(p => new SnapshotInfo
        {
            Sequence = p.Sequence,
            Description = p.Description,
            CreatedAt = AlertMapper.Time(p.CreatedAt),
            Origin = RestorePointService.Origin(p.Description),
        }));
        return reply;
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task<AuditReply> VerifyAudit(Empty request, ServerCallContext context)
    {
        var result = await audit.VerifyAsync(context.CancellationToken);
        return new AuditReply { Intact = result.Intact, Entries = result.Entries, FirstBroken = result.FirstBroken ?? 0, Anchors = result.Anchors, Unrecognized = result.Unrecognized };
    }

    [Requires(RpcAccess.Utilisateur)]
    public override async Task WatchEvents(Empty request, IServerStreamWriter<AgentEvent> responseStream, ServerCallContext context)
    {
        var (id, reader) = events.Subscribe();

        // Le flux se ferme aussi à l'arrêt du service : sinon Kestrel attend la fin du délai d'arrêt
        // et le service est tué par Windows pendant une mise à jour.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        try
        {
            await responseStream.WriteAsync(new AgentEvent { Kind = "etat", Status = await runner.StatusAsync(stop.Token) });
            await foreach (var agentEvent in reader.ReadAllAsync(stop.Token))
            {
                await responseStream.WriteAsync(agentEvent);
            }
        }
        catch (OperationCanceledException)
        {
            // L'application s'est déconnectée ou le service s'arrête.
        }
        finally
        {
            events.Unsubscribe(id);
        }
    }

    private async Task<SettingsReply> SettingsReplyAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        var current = await settings.GetAsync(cancellationToken);
        var reply = new SettingsReply
        {
            NotificationsEnabled = current.NotificationsEnabled,
            NotificationMinSeverity = AlertMapper.SeverityKey(current.NotificationMinSeverity),
            DetailRetentionDays = current.DetailRetentionDays,
            InternetProbes = current.InternetProbes,
            Language = current.Language,
            AutomaticCorrections = current.AutomaticCorrections,
            WeeklySnapshots = current.WeeklySnapshots,
            SimpleMode = current.SimpleMode,
            Administrator = caller.Administrator,
            AutomaticUpdateChecks = current.AutomaticUpdateChecks,
        };
        reply.Thresholds.AddRange(state.Engine.Rules.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r =>
        {
            var threshold = new RuleThreshold
            {
                RuleId = r.Id,
                Title = r.Title,
                Metric = r.PrimaryCondition.Metric,
                Operator = Core.Rules.RuleCondition.Symbol(r.PrimaryCondition.Operator),
                DefaultThreshold = r.PrimaryCondition.Threshold,
            };
            if (current.ThresholdOverrides.TryGetValue(r.Id, out var value))
            {
                threshold.Override = value;
            }

            return threshold;
        }));
        return reply;
    }

    private CorrectionReply Reply(CorrectionResult result)
    {
        var requiresReboot = false;
        if (result.ExecutionId is { } id && journal.GetAsync(id, CancellationToken.None).GetAwaiter().GetResult() is { } record && catalog.Contains(record.ActionId))
        {
            requiresReboot = catalog.Get(record.ActionId).Descriptor.RequiresReboot && result.State == ExecutionState.Reussie;
        }

        return new CorrectionReply
        {
            ExecutionId = result.ExecutionId?.ToString() ?? "",
            State = result.State.ToString(),
            Message = result.Message,
            Verification = result.Verification.ToString(),
            RequiresReboot = requiresReboot,
        };
    }

    private static T Guard<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception ex) when (ToRpc(ex) is { } rpc)
        {
            throw rpc;
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ToRpc(ex) is { } rpc)
        {
            throw rpc;
        }
    }

    private static async Task GuardAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (Exception ex) when (ToRpc(ex) is { } rpc)
        {
            throw rpc;
        }
    }

    private static RpcException? ToRpc(Exception ex) => ex switch
    {
        UnknownActionException => new RpcException(new Status(StatusCode.NotFound, ex.Message)),
        ActionParameterException or ArgumentException => new RpcException(new Status(StatusCode.InvalidArgument, ex.Message)),
        CorrectionRejectedException => new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message)),
        _ => null,
    };
}
