namespace SoluPulse.Core.Corrections;

/// <summary>
/// Une réparation ne travaille jamais en même temps qu'un test ou qu'une recherche de fichiers supprimés :
/// elle démonte le volume, et le test conclurait à tort que le disque est défectueux.
/// </summary>
public sealed class DiskActivity
{
    private readonly Lock _gate = new();
    private int _tests;
    private int _recoveries;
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

    /// <summary>Recherche de fichiers supprimés, ou copie de l'un d'eux.</summary>
    public bool TryBeginRecovery()
    {
        lock (_gate)
        {
            if (_repair)
            {
                return false;
            }

            _recoveries++;
            return true;
        }
    }

    public void EndRecovery()
    {
        lock (_gate)
        {
            _recoveries--;
        }
    }

    public bool TryBeginRepair() => TryBeginRepair(out _);

    /// <param name="refusal">Ce qui occupe les disques, à montrer à l'utilisateur ; vide si la réparation peut commencer.</param>
    public bool TryBeginRepair(out string refusal)
    {
        lock (_gate)
        {
            refusal = _tests > 0 ? "Un test est en cours sur un disque branché. Attendez sa fin ou arrêtez-le, puis réessayez."
                : _recoveries > 0 ? "Une recherche ou une copie de fichiers supprimés est en cours. Attendez sa fin ou arrêtez-la dans la page « Fichiers supprimés », puis réessayez."
                : _repair ? "Une autre réparation est en cours sur un disque branché. Attendez sa fin, puis réessayez."
                : "";
            return refusal.Length == 0 && (_repair = true);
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
