using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>Un compte utilisateur du PC : son identifiant, son dossier et sa ruche si elle est chargée.</summary>
public sealed record UserProfile(string Sid, string Folder)
{
    public string LocalAppData => Path.Combine(Folder, "AppData", "Local");

    /// <summary>La ruche HKEY_USERS du compte : chargée seulement quand l'utilisateur a une session ouverte.</summary>
    public RegistryKey? OpenKey(string subKey)
    {
        try
        {
            return Registry.Users.OpenSubKey($@"{Sid}\{subKey}");
        }
        catch (System.Security.SecurityException)
        {
            // Ruche d'un autre compte, illisible hors du service.
            return null;
        }
    }
}

/// <summary>Les comptes de personnes déclarés dans la liste des profils de Windows.</summary>
public static partial class UserProfiles
{
    /// <summary>
    /// Vrai pour le compte d'une personne : local ou de domaine (S-1-5-21-…), ou Microsoft Entra ID, le compte
    /// professionnel ou scolaire (S-1-12-1-…). Faux pour SYSTEM, les comptes de service et les ruches
    /// « _Classes ». Seul filtre de comptes du projet : l'accès au service en dépend aussi.
    /// </summary>
    public static bool IsPerson(string sid) => PersonSid().IsMatch(sid);

    public static IReadOnlyList<UserProfile> All() =>
        StartupInventory.UserProfiles().Select(p => new UserProfile(p.Sid, Environment.ExpandEnvironmentVariables(p.Path))).ToList();

    [GeneratedRegex(@"\AS-1-(?:5-21|12-1)(?:-[0-9]{1,10})+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PersonSid();
}
