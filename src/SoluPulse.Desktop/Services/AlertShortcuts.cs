using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media;

namespace SoluPulse.Desktop.Services;

/// <summary>Bouton proposé sur une alerte : une page de SoluPulse, une petite fenêtre ou un réglage de Windows.</summary>
public sealed record AlertShortcut(string Key, string Title, string Help, string Button, Func<Geometry> Drawing)
{
    public Geometry Icon => Drawing();
}

/// <summary>
/// Les raccourcis que les règles peuvent citer. Le service n'envoie qu'un mot ; ce qui s'ouvre est écrit ici,
/// et un mot inconnu n'ouvre rien.
/// </summary>
public static class AlertShortcuts
{
    private static readonly Dictionary<string, AlertShortcut> All = new AlertShortcut[]
    {
        new("applications", "Voir les applications", "La page « Applications » liste celles à mettre à jour et celles qui ne servent plus.", "Ouvrir", () => Icons.Apps),
        new("espace", "Voir ce qui prend de la place", "La page « Mon PC » montre les dossiers les plus lourds.", "Ouvrir", () => Icons.Volumes),
        new("internet", "Tester la connexion", "La page « Internet et Wi-Fi » mesure le débit et cherche le meilleur canal Wi-Fi.", "Ouvrir", () => Icons.Speed),
        new("programmes", "Voir les programmes gourmands", "La liste des programmes qui travaillent le plus, avec un bouton pour les fermer.", "Voir la liste", () => Icons.Processor),
        new("redemarrer", "Redémarrer le PC", "Maintenant, dans une heure ou ce soir : c'est vous qui choisissez.", "Choisir…", () => Icons.Refresh),
        new("chiffrement", "Chiffrement dans Windows", "Ouvre le réglage de Windows qui chiffre le disque.", "Ouvrir Windows", () => Icons.Lock),
        new("controle-de-compte", "Contrôle de compte d'utilisateur", "Ouvre la fenêtre de Windows : remettez le curseur sur la deuxième position en partant du haut.", "Ouvrir Windows", () => Icons.Shield),
        new("proxy", "Réglage du proxy", "Ouvre le réglage de Windows : si vous n'avez pas mis ce proxy vous-même, désactivez-le.", "Ouvrir Windows", () => Icons.Network),
        new("sauvegarde", "Sauvegarde de Windows", "Ouvre le réglage de Windows qui sauvegarde vos fichiers.", "Ouvrir Windows", () => Icons.Snapshot),
        new("securite-windows", "Sécurité Windows", "Ouvre l'antivirus de Windows pour voir son état et le réactiver.", "Ouvrir Windows", () => Icons.Shield),
        new("test-memoire", "Tester la mémoire vive", "Ouvre l'outil de Windows. Le test se fait au redémarrage et dure de 15 à 30 minutes.", "Ouvrir Windows", () => Icons.Memory),
        new("wifi", "Réglages Wi-Fi", "Ouvre les réglages Wi-Fi de Windows : changer de réseau ou oublier les anciens.", "Ouvrir Windows", () => Icons.Network),
        new("windows-update", "Windows Update", "Ouvre les mises à jour de Windows pour les installer.", "Ouvrir Windows", () => Icons.Download),
    }.ToDictionary(s => s.Key, StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Keys => All.Keys;

    public static AlertShortcut? Find(string key) => All.GetValueOrDefault(key);

    /// <summary>Ce qu'il faut lancer pour un réglage de Windows, ou <c>null</c> si le raccourci reste dans SoluPulse.</summary>
    internal static string? WindowsTarget(string key) => key switch
    {
        "chiffrement" => "ms-settings:deviceencryption",
        "controle-de-compte" => Path.Combine(Environment.SystemDirectory, "UserAccountControlSettings.exe"),
        "proxy" => "ms-settings:network-proxy",
        "sauvegarde" => "ms-settings:backup",
        "securite-windows" => "windowsdefender:",
        "test-memoire" => Path.Combine(Environment.SystemDirectory, "mdsched.exe"),
        "wifi" => "ms-settings:network-wifi",
        "windows-update" => "ms-settings:windowsupdate",
        _ => null,
    };

    public static void OpenWindows(string key)
    {
        if (WindowsTarget(key) is not { } target)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // L'utilisateur a répondu « Non » à Windows.
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Windows n'a pas pu ouvrir ce réglage.", ex);
        }
    }
}
