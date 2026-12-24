using System.Globalization;
using System.Security.Cryptography;

namespace SoluPulse.Core.Corrections;

public enum TechnicianCheck
{
    Accepte,
    Refuse,
    Bloque,
}

/// <summary>Essais ratés depuis le dernier code juste ; enregistré en base pour survivre à un redémarrage.</summary>
public sealed record TechnicianLockState(int Failures, DateTimeOffset? LockedUntil)
{
    public static TechnicianLockState Clear { get; } = new(0, null);
}

/// <summary>
/// Mode simplifié (« PC d'un proche ») : les corrections à risque et les réglages avancés demandent le
/// code du technicien. Le code n'est jamais enregistré en clair (PBKDF2-SHA256). Après 5 erreurs, les
/// essais sont bloqués 15 minutes, puis deux fois plus longtemps à chaque nouvelle erreur, jusqu'à
/// 24 heures. La vérification se fait dans le service : l'application ne peut pas la contourner.
/// </summary>
public sealed class TechnicianLock(TimeProvider time)
{
    public const int MinDigits = 6;
    public const int MaxDigits = 12;
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxLockDuration = TimeSpan.FromHours(24);
    private const int Iterations = 210_000;

    /// <summary>Indicateur partagé, lu à chaque description d'action (sans accès à la base).</summary>
    public bool SimpleMode { get; set; }

    /// <summary>En mode simplifié, une correction qui modifie Windows avec un risque moyen ou élevé.</summary>
    public bool IsTechnicianOnly(ActionDescriptor descriptor) =>
        SimpleMode && descriptor.Kind == ActionKind.Systeme && descriptor.Risk >= RiskLevel.Moyen;

    /// <summary>
    /// De 6 à 12 chiffres. Ne s'applique qu'à un nouveau code : un code plus court, choisi avec une
    /// ancienne version, reste accepté jusqu'à son remplacement.
    /// </summary>
    public static bool IsValidFormat(string? code) => code is { Length: >= MinDigits and <= MaxDigits } && code.All(char.IsAsciiDigit);

    public static string Hash(string code)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(code, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return string.Create(CultureInfo.InvariantCulture, $"{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}");
    }

    /// <summary>Vérifie un code et donne le nouvel état, que l'appelant enregistre avant de répondre.</summary>
    public (TechnicianCheck Check, TechnicianLockState State) Verify(string? code, string? stored, TechnicianLockState state)
    {
        var now = time.GetUtcNow();
        if (Remaining(state) > TimeSpan.Zero)
        {
            return (TechnicianCheck.Bloque, state);
        }

        if (string.IsNullOrEmpty(code))
        {
            return (TechnicianCheck.Refuse, state); // Champ laissé vide : ce n'est pas un essai.
        }

        if (Matches(code, stored))
        {
            return (TechnicianCheck.Accepte, TechnicianLockState.Clear);
        }

        var failures = state.Failures + 1;
        return failures < MaxFailures
            ? (TechnicianCheck.Refuse, new(failures, null))
            : (TechnicianCheck.Bloque, new(failures, now + DurationAfter(failures)));
    }

    /// <summary>15 minutes à la cinquième erreur, puis le double à chaque erreur, 24 heures au plus.</summary>
    public static TimeSpan DurationAfter(int failures)
    {
        var doublings = Math.Clamp(failures - MaxFailures, 0, 10);
        var duration = LockDuration * (1 << doublings);
        return duration < MaxLockDuration ? duration : MaxLockDuration;
    }

    /// <summary>
    /// Temps de blocage restant, jamais plus que le maximum : une horloge du PC remise en arrière ne doit
    /// pas bloquer le technicien pour des mois.
    /// </summary>
    public TimeSpan Remaining(TechnicianLockState state)
    {
        var remaining = state.LockedUntil is { } until ? until - time.GetUtcNow() : TimeSpan.Zero;
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < MaxLockDuration ? remaining : MaxLockDuration;
    }

    internal static bool Matches(string? code, string? stored)
    {
        if (string.IsNullOrEmpty(code) || stored?.Split(':') is not [var iterations, var salt, var hash]
            || !int.TryParse(iterations, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count < 10_000)
        {
            return false;
        }

        try
        {
            var expected = Convert.FromBase64String(hash);
            var actual = Rfc2898DeriveBytes.Pbkdf2(code, Convert.FromBase64String(salt), count, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public string Message(TechnicianCheck check, TechnicianLockState state) => check switch
    {
        TechnicianCheck.Bloque when Remaining(state) is var left && left > TimeSpan.FromHours(1) =>
            $"Trop d'essais : le code du technicien est bloqué pendant {Math.Ceiling(left.TotalHours):0} heures.",
        TechnicianCheck.Bloque => $"Trop d'essais : le code du technicien est bloqué pendant {Math.Ceiling(Remaining(state).TotalMinutes):0} minutes.",
        _ => "Code du technicien incorrect.",
    };
}
