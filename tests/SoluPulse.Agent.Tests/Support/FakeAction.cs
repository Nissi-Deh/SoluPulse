using SoluPulse.Core.Corrections;

namespace SoluPulse.Agent.Tests.Support;

/// <summary>Une action qui compte ses appels et ne touche à rien.</summary>
internal sealed class FakeAction(ActionDescriptor descriptor) : ISystemAction
{
    private int _validations;
    private int _executions;
    private int _undos;

    public ActionDescriptor Descriptor { get; } = descriptor;

    public int Validations => _validations;

    public int Executions => _executions;

    public int Undos => _undos;

    public static FakeAction Create(
        string id, ActionKind kind = ActionKind.Systeme, RiskLevel risk = RiskLevel.Faible, bool personalFiles = false, bool automatic = false) =>
        new(new ActionDescriptor(
            id, "Test", id, "Action de test", [], risk, Reversible: kind == ActionKind.Systeme, RequiresReboot: false, TimeSpan.FromSeconds(1),
            kind, Automatic: automatic, TouchesSystem: !personalFiles, PersonalFiles: personalFiles));

    public Task ValidateAsync(ActionContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _validations);
        return Task.CompletedTask;
    }

    public Task<ActionEstimate> EstimateAsync(ActionContext context, CancellationToken cancellationToken) => Task.FromResult(ActionEstimate.None);

    public Task<string?> BackupAsync(ActionContext context, CancellationToken cancellationToken) => Task.FromResult<string?>("avant");

    public Task<ActionOutcome> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _executions);
        return Task.FromResult(ActionOutcome.Ok("Fait."));
    }

    public Task<ActionOutcome> UndoAsync(ActionContext context, string backup, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _undos);
        return Task.FromResult(ActionOutcome.Ok("Annulé."));
    }
}
