namespace SoluPulse.Core.Corrections;

/// <summary>
/// Une correction interrompue ne peut pas être annulée maintenant sans laisser le PC dans un état
/// incohérent (session de l'utilisateur fermée, par exemple). Elle reste « en cours » et sera reprise.
/// </summary>
public sealed class RecoveryPostponedException(string message) : Exception(message);
