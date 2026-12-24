using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SoluPulse.Platform.Windows.Interop;

public sealed record PipeCallerIdentity(SecurityIdentifier User, string UserName, bool Interactive, bool Administrator);

/// <summary>
/// Identifie le client d'un canal nommé par emprunt d'identité (niveau « Identification »).
/// </summary>
public static unsafe partial class PipeCaller
{
    private const int TokenGroups = 2;
    private const uint GroupEnabled = 0x4;
    private const uint GroupDenyOnly = 0x10;
    private static readonly SecurityIdentifier InteractiveSid = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <remarks>
    /// Seuls le SID et les groupes sont lus sous l'identité du client. <see cref="WindowsIdentity.Name"/> passe
    /// par <c>RunImpersonated</c>, qui laisse le jeton du client dans le contexte d'exécution de la requête :
    /// toute la suite de la requête (les actions de correction comprises) tournerait alors sous l'identité de
    /// l'utilisateur au niveau « Identification », sans accès aux fichiers ni aux services. Le nom est donc
    /// résolu après le retour à l'identité du service.
    /// </remarks>
    public static PipeCallerIdentity? Identify(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        SecurityIdentifier? user = null;
        var interactive = false;
        var administrator = false;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            interactive = identity.Groups?.Contains(InteractiveSid) == true;
            user = identity.User;
            administrator = IsAdministrator(identity.AccessToken);
        });

        return user is null ? null : new PipeCallerIdentity(user, NameOf(user), interactive, administrator);
    }

    /// <summary>
    /// Membre du groupe Administrateurs, élevé ou non. Sans élévation, Windows garde le groupe dans le jeton
    /// avec la mention « refus seulement », que <see cref="WindowsIdentity.Groups"/> ne montre pas.
    /// </summary>
    internal static bool IsAdministrator(SafeAccessTokenHandle token)
    {
        _ = GetTokenInformation(token, TokenGroups, null, 0, out var length);
        var buffer = new byte[length];
        fixed (byte* pointer = buffer)
        {
            if (length < sizeof(uint) || !GetTokenInformation(token, TokenGroups, pointer, length, out _))
            {
                return false;
            }

            // TOKEN_GROUPS : le nombre de groupes, puis les couples (SID, attributs) alignés sur un pointeur.
            var groups = new ReadOnlySpan<GroupEntry>(pointer + sizeof(nint), *(int*)pointer);
            foreach (ref readonly var group in groups)
            {
                if ((group.Attributes & (GroupEnabled | GroupDenyOnly)) != 0 && AdministratorsSid.Equals(new SecurityIdentifier(group.Sid)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupEntry
    {
        public nint Sid;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(SafeAccessTokenHandle token, int kind, byte* information, uint length, out uint returned);

    private static string NameOf(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
