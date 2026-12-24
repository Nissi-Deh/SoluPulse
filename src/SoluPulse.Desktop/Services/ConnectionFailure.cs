using Grpc.Core;

namespace SoluPulse.Desktop.Services;

/// <summary>Pourquoi l'application n'est pas reliée au service, et ce que l'utilisateur peut faire.</summary>
/// <param name="Message">Bandeau en haut de la fenêtre.</param>
/// <param name="Label">État court, en bas du menu.</param>
/// <param name="Refused">Le service a répondu, mais n'accepte pas cette fenêtre : attendre n'y changera rien.</param>
public sealed record ConnectionFailure(string Message, string Label, bool Refused)
{
    public static ConnectionFailure NotResponding { get; } = new(
        "Le service SoluPulse ne répond pas. La surveillance reprendra dès qu'il sera démarré ; aucune donnée n'est perdue.",
        "Service non joignable",
        Refused: false);

    /// <summary>Le service n'accepte que l'application installée (une copie lancée depuis un autre dossier est refusée).</summary>
    public static ConnectionFailure AccessRefused { get; } = new(
        "Le service SoluPulse n'accepte que l'application installée. Fermez cette fenêtre, puis ouvrez SoluPulse depuis le menu Démarrer.",
        "Accès refusé",
        Refused: true);

    public static ConnectionFailure From(Exception ex) => ex switch
    {
        _ when AgentClient.UntrustedServer(ex) is { } untrusted => new(untrusted.Message, NotResponding.Label, Refused: false),
        RpcException { StatusCode: StatusCode.PermissionDenied } => AccessRefused,
        _ => NotResponding,
    };
}
