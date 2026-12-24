using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Exécute un travail sous l'identité Windows d'un utilisateur connecté. Pour ses fichiers personnels, le
/// service n'a alors ni plus ni moins de droits que lui : un dossier « Documents » redirigé vers
/// C:\Windows ne donne accès à rien de plus.
/// </summary>
internal static unsafe partial class UserSession
{
    private const int ErrorNoToken = 1008;
    private const int ErrorFileNotFound = 2;
    private const int ErrorNoSuchLogonSession = 1312;
    private const int ErrorSessionNotFound = 7022;

    /// <summary>
    /// Refuse d'agir si l'utilisateur n'a pas de session ouverte : le travail ne se rabat jamais sur les
    /// droits du service. Le travail doit être synchrone.
    /// </summary>
    public static T Run<T>(string sid, Func<T> work) =>
        TryRun(sid, work, out var result)
            ? result!
            : throw new ActionParameterException("Votre session Windows n'a pas été trouvée : ouvrez une session avec ce compte, puis réessayez.");

    /// <summary>Faux, sans rien exécuter, si l'utilisateur n'a pas de session ouverte.</summary>
    public static bool TryRun<T>(string sid, Func<T> work, out T? result)
    {
        // Développement et tests : le programme tourne déjà sous ce compte.
        using (var self = WindowsIdentity.GetCurrent())
        {
            if (string.Equals(self.User?.Value, sid, StringComparison.OrdinalIgnoreCase))
            {
                result = work();
                return true;
            }
        }

        using var token = Find(sid);
        if (token is null)
        {
            result = default;
            return false;
        }

        result = WindowsIdentity.RunImpersonated(token, work);
        return true;
    }

    private static SafeAccessTokenHandle? Find(string sid)
    {
        if (!WTSEnumerateSessionsW(0, 0, 1, out var sessions, out var count))
        {
            return null;
        }

        try
        {
            foreach (ref readonly var session in new ReadOnlySpan<SessionInfo>(sessions, (int)count))
            {
                if (!WTSQueryUserToken(session.Id, out var token))
                {
                    var error = Marshal.GetLastPInvokeError();
                    token.Dispose();
                    if (IsWithoutUser(error))
                    {
                        continue;
                    }

                    throw new ActionParameterException($"Windows ne donne pas accès à la session de l'utilisateur (erreur {error}).");
                }

                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                if (string.Equals(identity.User?.Value, sid, StringComparison.OrdinalIgnoreCase))
                {
                    return token;
                }

                token.Dispose();
            }

            return null;
        }
        finally
        {
            WTSFreeMemory(sessions);
        }
    }

    /// <summary>
    /// Une session sans utilisateur (services, écran de connexion), ou qui s'est fermée depuis la lecture de
    /// la liste : pour l'appelant, c'est la même chose que « pas de session ouverte ».
    /// </summary>
    internal static bool IsWithoutUser(int error) =>
        error is ErrorNoToken or ErrorFileNotFound or ErrorNoSuchLogonSession or ErrorSessionNotFound;

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public uint Id;
        public nint Name;
        public int State;
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(nint server, uint reserved, uint version, out SessionInfo* sessions, out uint count);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(SessionInfo* memory);
}
