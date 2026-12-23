using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SoluPulse.Core.Audit;

/// <param name="At">Date donnée par Windows à la copie, pas par SoluPulse.</param>
/// <param name="Text">Texte écrit par <see cref="AuditSeal.Format"/>, ou par un autre programme.</param>
public readonly record struct AuditCopy(DateTimeOffset At, string Text);

/// <summary>Un second endroit, hors de la base, où l'empreinte de chaque entrée du journal est recopiée.</summary>
public interface IAuditAnchor
{
    /// <summary>Ne lève pas d'erreur : une correction ne doit pas échouer parce que la copie est impossible.</summary>
    void Write(string text);

    /// <summary>Les copies encore présentes, dans n'importe quel ordre ; vide si elles sont illisibles.</summary>
    IReadOnlyList<AuditCopy> Read();
}

/// <summary>
/// Texte recopié dans le journal d'événements de Windows. N'importe quel programme peut y écrire : le sceau
/// HMAC, calculé avec un secret gardé dans la base protégée, distingue les vraies copies des autres, qui sont comptées à part.
/// </summary>
public static partial class AuditSeal
{
    public static string Format(long sequence, string hash, byte[] key) =>
        string.Create(CultureInfo.InvariantCulture, $"Journal d'audit de SoluPulse : entrée {sequence}, empreinte {hash}, sceau {Seal(sequence, hash, key)}");

    public static (long Sequence, string Hash)? TryRead(string text, byte[] key)
    {
        var match = Text().Match(text);
        if (!match.Success || !long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            return null;
        }

        var hash = match.Groups[2].Value;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Seal(sequence, hash, key)), Encoding.ASCII.GetBytes(match.Groups[3].Value))
            ? (sequence, hash)
            : null;
    }

    private static string Seal(long sequence, string hash, byte[] key) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{sequence}\n{hash}"))));

    [GeneratedRegex(@"entrée (\d{1,18}), empreinte ([0-9a-f]{64}), sceau ([0-9a-f]{64})", RegexOptions.CultureInvariant)]
    private static partial Regex Text();
}
