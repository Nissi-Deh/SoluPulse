using System.Reflection;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Security;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows;

namespace SoluPulse.Agent.Tests;

/// <summary>Le contrat gRPC comparé à ce que le service déclare : une méthode oubliée ou relâchée se voit ici.</summary>
public sealed class RpcContractTests
{
    /// <summary>
    /// Figée exprès. Une méthode qui agit sur tout le PC s'ajoute ici ; en retirer une ouvre une opération du
    /// compte SYSTEM à tous les utilisateurs du PC, et doit rester une décision explicite.
    /// </summary>
    private static readonly string[] AdministratorMethods =
    [
        "AnalyzeOfflineWindows",
        "CancelDiskTest",
        "CloseRecoveryScan",
        "CreateSnapshot",
        "GetRecoveryScan",
        "InstallUpdate",
        "ListDeletedFiles",
        "ListRecoveryVolumes",
        "ReadDeletedFile",
        "SetProcessorMode",
        "SetSimpleMode",
        "StartDiskTest",
        "StartRecoveryScan",
    ];

    /// <summary>Figée exprès : les seules corrections qu'un compte standard peut lancer, avec les guides.</summary>
    private static readonly string[] StandardUserActions =
    [
        "ACT-CLEAN-DEV-CACHES",
        "ACT-CLEAN-DO-CACHE",
        "ACT-CLEAN-RECYCLE-BIN",
        "ACT-CLEAN-TEMP",
        "ACT-CLEAN-UPDATE-LEFTOVERS",
        "ACT-DISK-LARGE-FILES",
        "ACT-DISK-MOVE-FOLDER",
    ];

    public static TheoryData<string> ContractMethods() => [.. AgentService.Descriptor.Methods.Select(m => m.Name)];

    [Theory]
    [MemberData(nameof(ContractMethods))]
    public void EveryMethodIsImplementedAndDeclaresWhoMayCallIt(string name)
    {
        var method = Declared(name);

        Assert.True(method is not null, $"{name} n'est pas surchargée par AgentGrpcService.");
        Assert.Equal(typeof(AgentService.AgentServiceBase), method.GetBaseDefinition().DeclaringType);
        var requires = method.GetCustomAttribute<RequiresAttribute>();
        Assert.True(requires is not null, $"{name} ne déclare pas [Requires].");
        Assert.True(Enum.IsDefined(requires.Access));
        Assert.Equal(requires.Access, RpcAccessTable.Find($"/{AgentService.Descriptor.FullName}/{name}"));
    }

    [Fact]
    public void TheListOfAdministratorMethodsIsFrozen()
    {
        var actual = AgentService.Descriptor.Methods
            .Select(m => m.Name)
            .Where(name => Declared(name)?.GetCustomAttribute<RequiresAttribute>()?.Access == RpcAccess.Administrateur)
            .Order(StringComparer.Ordinal);

        Assert.Equal(AdministratorMethods, actual);
    }

    [Fact]
    public void OnlyMethodsOfTheContractDeclareAnAccess()
    {
        var contract = AgentService.Descriptor.Methods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var declared = typeof(AgentGrpcService)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<RequiresAttribute>() is not null)
            .Select(m => m.Name);

        Assert.Equal(contract.Order(StringComparer.Ordinal), declared.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(FakeCallContext.ServicePrefix + "Inconnue")]
    [InlineData(FakeCallContext.ServicePrefix + "getstatus")]
    [InlineData(FakeCallContext.ServicePrefix + "ToString")]
    [InlineData(FakeCallContext.ServicePrefix)]
    [InlineData("/autre.Service/GetStatus")]
    [InlineData("GetStatus")]
    [InlineData("")]
    public void AnUnknownMethodHasNoAccess(string method) => Assert.Null(RpcAccessTable.Find(method));

    /// <summary>Le vrai catalogue, lu sans exécuter une seule action.</summary>
    [Fact]
    public void TheListOfActionsOpenToStandardAccountsIsFrozen()
    {
        var open = WindowsPlatform.Actions()
            .Select(a => a.Descriptor)
            .Where(d => d.Kind == ActionKind.Systeme && !d.RequiresAdministrator)
            .Select(d => d.Id)
            .Order(StringComparer.Ordinal);

        Assert.Equal(StandardUserActions, open);
    }

    private static MethodInfo? Declared(string name) =>
        typeof(AgentGrpcService).GetMethod(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
}
