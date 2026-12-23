namespace SoluPulse.Core.Corrections;

/// <summary>
/// Un test et une réparation ne travaillent jamais en même temps sur les disques branchés : une réparation
/// démonte le volume, et le test conclurait à tort que le disque est défectueux.
/// </summary>
public sealed class DiskActivity
{
    private readonly Lock _gate = new();
    private int _tests;
    private bool _repair;

    public static bool IsRepair(ActionDescriptor action) =>
        action.Kind == ActionKind.Systeme && action.Id.StartsWith("ACT-EXT-", StringComparison.Ordinal);

    public bool TryBeginTest()
    {
        lock (_gate)
        {
            if (_repair)
            {
                return false;
            }

            _tests++;
            return true;
        }
    }

    public void EndTest()
    {
        lock (_gate)
        {
            _tests--;
        }
    }

    public bool TryBeginRepair()
    {
        lock (_gate)
        {
            if (_tests > 0 || _repair)
            {
                return false;
            }

            _repair = true;
            return true;
        }
    }

    public void EndRepair()
    {
        lock (_gate)
        {
            _repair = false;
        }
    }
}
