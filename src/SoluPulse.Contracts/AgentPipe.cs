using System.IO.Pipes;
using System.Security.Principal;
using Grpc.Net.Client;

namespace SoluPulse.Contracts;

/// <summary>Le canal nommé n'a pas été ouvert par le service SoluPulse, mais par un autre programme.</summary>
public sealed class UntrustedServerException() : IOException("Un autre programme répond à la place du service SoluPulse. Redémarrez le PC ; si le message revient, lancez une analyse antivirus.");

/// <summary>Canal nommé local entre l'application et le service (cahier des charges §6.3).</summary>
public static class AgentPipe
{
    public const string Name = "SoluPulse.Agent.v1";

    /// <summary>
    /// Crée un client gRPC sur le canal nommé. Le niveau d'emprunt d'identité « Identification » permet
    /// au service de connaître l'utilisateur appelant, sans pouvoir agir en son nom.
    /// </summary>
    public static GrpcChannel CreateChannel() => CreateChannel(Name);

    internal static GrpcChannel CreateChannel(string pipeName)
    {
        var handler = new SocketsHttpHandler
        {
            // Canal local : un proxy réglé dans Windows (Psiphon, VPN, entreprise) couperait l'application du service.
            UseProxy = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.WriteThrough | PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try
                {
                    await pipe.ConnectAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    RequireTrustedServer(pipe);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            },
        };

        return GrpcChannel.ForAddress("http://solupulse.local", new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = 16 * 1024 * 1024,
        });
    }

    /// <summary>
    /// N'importe quel programme peut créer un canal de ce nom avant le service, et recevoir le code du
    /// technicien. Windows garde le propriétaire du canal : SYSTEM ou les administrateurs pour le service.
    /// </summary>
    public static void RequireTrustedServer(PipeStream pipe) => RequireTrustedServer(pipe, IsInstalled(AppContext.BaseDirectory));

    internal static void RequireTrustedServer(PipeStream pipe, bool installed)
    {
        SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (UnauthorizedAccessException)
        {
            owner = null;
        }

        if (owner?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true || owner?.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) == true)
        {
            return;
        }

        // Développement : le service tourne sous le compte du développeur, hors de Program Files.
        using var self = WindowsIdentity.GetCurrent();
        if (installed || owner is null || owner != self.User)
        {
            throw new UntrustedServerException();
        }
    }

    internal static bool IsInstalled(string directory) =>
        directory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
