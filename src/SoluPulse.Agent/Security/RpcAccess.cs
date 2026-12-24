using System.Collections.Frozen;
using System.Reflection;
using SoluPulse.Agent.Grpc;

namespace SoluPulse.Agent.Security;

/// <summary>Qui peut appeler une méthode du service.</summary>
internal enum RpcAccess
{
    /// <summary>Toute personne connectée au PC : consulter, ou agir sur ses propres fichiers.</summary>
    Utilisateur,

    /// <summary>Un membre du groupe Administrateurs : la méthode agit sur tout le PC avec les droits du système.</summary>
    Administrateur,
}

/// <summary>Obligatoire sur chaque méthode du service : une méthode sans cette mention est refusée à tous.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiresAttribute(RpcAccess access) : Attribute
{
    public RpcAccess Access { get; } = access;
}

internal static class RpcAccessTable
{
    private static readonly FrozenDictionary<string, RpcAccess> Methods = typeof(AgentGrpcService)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Select(m => (m.Name, Attribute: m.GetCustomAttribute<RequiresAttribute>()))
        .Where(m => m.Attribute is not null)
        .ToFrozenDictionary(m => m.Name, m => m.Attribute!.Access, StringComparer.Ordinal);

    /// <param name="method">« /solupulse.v1.AgentService/GetStatus ».</param>
    /// <returns><c>null</c> si la méthode est inconnue ou n'a rien déclaré.</returns>
    public static RpcAccess? Find(string method)
    {
        const string prefix = "/solupulse.v1.AgentService/";
        return method.StartsWith(prefix, StringComparison.Ordinal) && Methods.TryGetValue(method[prefix.Length..], out var access) ? access : null;
    }
}
