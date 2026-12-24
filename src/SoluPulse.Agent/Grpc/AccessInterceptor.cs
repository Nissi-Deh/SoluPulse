using Grpc.Core;
using Grpc.Core.Interceptors;
using SoluPulse.Agent.Security;
using SoluPulse.Core.Corrections;

namespace SoluPulse.Agent.Grpc;

/// <summary>
/// Passage obligé de tous les appels (ENF-SEC-02). Refuse par défaut : l'appelant est authentifié et ses
/// droits vérifiés avant que la méthode ne commence, et une méthode qui ne déclare pas qui peut l'appeler
/// (<see cref="RequiresAttribute"/>) n'est accessible à personne.
/// </summary>
internal sealed class AccessInterceptor(ICallerAuthenticator authenticator, ILogger<AccessInterceptor> logger) : Interceptor
{
    public const string AdministratorMessage =
        "Cette opération agit sur tout le PC : elle demande un compte administrateur. Lancez SoluPulse avec « Exécuter en tant qu'administrateur », ou ouvrez une session avec un compte administrateur.";

    private static readonly object CallerKey = new();

    /// <summary>L'appelant déjà authentifié ; une erreur si l'appel n'est pas passé par l'intercepteur.</summary>
    public static CallerIdentity Caller(ServerCallContext context) =>
        context.UserState.TryGetValue(CallerKey, out var caller) && caller is CallerIdentity identity
            ? identity
            : throw new RpcException(new Status(StatusCode.PermissionDenied, "Appelant non authentifié."));

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, responseStream, context);
    }

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(requestStream, context);
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(requestStream, responseStream, context);
    }

    private void Authorize(ServerCallContext context)
    {
        var caller = authenticator.Authenticate(context);
        switch (RpcAccessTable.Find(context.Method))
        {
            case RpcAccess.Utilisateur:
            case RpcAccess.Administrateur when caller.Administrator:
                context.UserState[CallerKey] = caller;
                return;
            case RpcAccess.Administrateur:
                logger.LogWarning("Appel refusé : {Method} demande un administrateur ({User}).", context.Method, caller.UserName);
                throw new RpcException(new Status(StatusCode.PermissionDenied, AdministratorMessage));
            default:
                logger.LogError("Appel refusé : {Method} ne déclare pas qui peut l'appeler.", context.Method);
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Opération non autorisée."));
        }
    }
}
