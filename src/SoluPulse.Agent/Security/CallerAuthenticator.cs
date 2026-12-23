using System.Diagnostics;
using System.Runtime.InteropServices;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.Extensions.Options;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Agent.Security;

internal interface ICallerAuthenticator
{
    /// <summary>L'utilisateur Windows qui appelle ; une erreur s'il n'est pas accepté.</summary>
    CallerIdentity Authenticate(ServerCallContext context);
}

/// <summary>
/// Authentifie l'appelant du canal nommé (ENF-SEC-02, §7.1) : utilisateur Windows connecté localement
/// (jeton de l'appelant obtenu par emprunt d'identité en mode « Identification »), et, en production,
/// processus client qui est bien l'application SoluPulse installée.
/// </summary>
/// <remarks>
/// La vérification du processus écarte les appels accidentels, pas un programme malveillant : un utilisateur
/// peut injecter du code dans sa propre copie de l'application. Ce qui limite un compte, ce sont ses droits
/// (<see cref="RpcAccess"/>), jamais le programme qui appelle.
/// </remarks>
internal sealed partial class CallerAuthenticator(IOptions<AgentOptions> options, ILogger<CallerAuthenticator> logger) : ICallerAuthenticator
{
    public CallerIdentity Authenticate(ServerCallContext context)
    {
        var pipe = context.GetHttpContext().Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe
            ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "Seul le canal nommé local est accepté."));

        var identity = PipeCaller.Identify(pipe);
        var caller = identity is null ? null : new CallerIdentity(identity.User.Value, identity.UserName, identity.Administrator);
        if (caller is null || !caller.UserSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || identity?.Interactive != true)
        {
            logger.LogWarning("Appel refusé : appelant non interactif ou inconnu ({Caller}).", caller?.UserName);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Le service SoluPulse a refusé l'accès à cette application."));
        }

        if (options.Value.RequireTrustedClient)
        {
            VerifyClientProcess(pipe.SafePipeHandle, caller);
        }

        return caller;
    }

    private void VerifyClientProcess(Microsoft.Win32.SafeHandles.SafePipeHandle handle, CallerIdentity caller)
    {
        string? path = null;
        if (GetNamedPipeClientProcessId(handle, out var pid))
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                path = process.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                path = null;
            }
        }

        if (!string.Equals(path, options.Value.ExpectedClientPath, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Appel refusé : client {Path} (utilisateur {User}) n'est pas l'application SoluPulse.", path ?? "inconnu", caller.UserName);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Le service SoluPulse a refusé l'accès à cette application."));
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);
}
