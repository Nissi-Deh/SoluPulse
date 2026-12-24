using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using SoluPulse.Agent.Grpc;
using SoluPulse.Agent.Security;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;

namespace SoluPulse.Agent.Tests;

/// <summary>Un vrai client gRPC, un vrai canal nommé, le vrai serveur : ce que l'application rencontre.</summary>
public sealed class PipeEndToEndTests
{
    private static CallOptions Options => new(deadline: DateTime.UtcNow.AddSeconds(30));

    [InteractiveSessionFact]
    public async Task TheConnectedUserIsIdentifiedAndAccepted()
    {
        await using var host = await PipeHost.StartAsync(o => o.RequireTrustedClient = false);

        var settings = await host.Client.GetSettingsAsync(new Empty(), Options);
        await host.Client.GetStatusAsync(new Empty(), Options);

        Assert.Equal(InteractiveSessionFactAttribute.CurrentUserIsAdministrator(), settings.Administrator);
    }

    [InteractiveSessionFact]
    public async Task AProgramThatIsNotTheApplicationIsRefused()
    {
        await using var host = await PipeHost.StartAsync(o => o.RequireTrustedClient = true);

        var unary = await Assert.ThrowsAsync<RpcException>(async () => await host.Client.GetStatusAsync(new Empty(), Options));
        using var events = host.Client.WatchEvents(new Empty(), Options);
        var stream = await Assert.ThrowsAsync<RpcException>(() => events.ResponseStream.MoveNext(CancellationToken.None));

        Assert.Equal(StatusCode.PermissionDenied, unary.StatusCode);
        Assert.Equal(StatusCode.PermissionDenied, stream.StatusCode);
    }

    /// <summary>La contre-épreuve du test précédent : seul le chemin du programme change.</summary>
    [InteractiveSessionFact]
    public async Task TheExpectedProgramIsAccepted()
    {
        await using var host = await PipeHost.StartAsync(o =>
        {
            o.RequireTrustedClient = true;
            o.TrustedClientPath = Environment.ProcessPath;
        });

        await host.Client.GetStatusAsync(new Empty(), Options);
    }

    [InteractiveSessionFact]
    public async Task EventsAreStreamedToTheApplication()
    {
        await using var host = await PipeHost.StartAsync(o => o.RequireTrustedClient = false);

        using var events = host.Client.WatchEvents(new Empty(), Options);

        Assert.True(await events.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal("etat", events.ResponseStream.Current.Kind);
    }

    /// <summary>L'identité est ici choisie par le test : le reste de la chaîne est le vrai, sur toute machine.</summary>
    [Fact]
    public async Task RightsApplyThroughTheRealServer()
    {
        var authenticator = new StubAuthenticator(Callers.Alice);
        await using var host = await PipeHost.StartAsync(_ => { }, authenticator);
        var enable = new SimpleModeRequest { Enabled = true, TechnicianCode = "246810" };

        var refused = await Assert.ThrowsAsync<RpcException>(async () => await host.Client.SetSimpleModeAsync(enable, Options));
        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Equal(AccessInterceptor.AdministratorMessage, refused.Status.Detail);
        Assert.False((await host.Client.GetSettingsAsync(new Empty(), Options)).SimpleMode);

        authenticator.Caller = Callers.Admin;
        Assert.True((await host.Client.SetSimpleModeAsync(enable, Options)).SimpleMode);

        authenticator.Refusal = new RpcException(new Status(StatusCode.PermissionDenied, "Appelant inconnu."));
        refused = await Assert.ThrowsAsync<RpcException>(async () => await host.Client.GetStatusAsync(new Empty(), Options));
        Assert.Equal("Appelant inconnu.", refused.Status.Detail);
    }

    /// <summary>Le contenu passe par le vrai flux gRPC : le tampon du service, réutilisé, ne doit pas mélanger les morceaux.</summary>
    [Fact]
    public async Task ADeletedFileIsStreamedToItsOwnerOnly()
    {
        var authenticator = new StubAuthenticator(Callers.Admin);
        await using var host = await PipeHost.StartAsync(_ => { }, authenticator);
        var platform = host.Services.GetRequiredService<FakeRecoveryPlatform>();
        platform.Data = new byte[3_000_000];
        new Random(7).NextBytes(platform.Data);
        host.Services.GetRequiredService<FakeScanner>().Results =
        [
            new Platform.Windows.Recovery.DeletedFile("", "a.mp4", 2_500_001, null, Platform.Windows.Recovery.RecoveryChance.Bonne, [new(1000, 2_500_001)]),
            new Platform.Windows.Recovery.DeletedFile("", "b.docx", 5000, null, Platform.Windows.Recovery.RecoveryChance.Perdu, []),
        ];

        var volume = Assert.Single((await host.Client.ListRecoveryVolumesAsync(new Empty(), Options)).Volumes);
        var scan = await host.Client.StartRecoveryScanAsync(new RecoveryScanRequest { Letter = volume.Letter, Fingerprint = volume.Fingerprint }, Options);
        while (scan.State == RecoveryScanState.EnCours)
        {
            await Task.Delay(20);
            scan = await host.Client.GetRecoveryScanAsync(new RecoveryScanId { Id = scan.Id }, Options);
        }

        using var content = new MemoryStream();
        using (var call = host.Client.ReadDeletedFile(new DeletedFileRequest { Id = scan.Id }, Options))
        {
            await foreach (var chunk in call.ResponseStream.ReadAllAsync())
            {
                chunk.Data.WriteTo(content);
            }
        }

        Assert.True(content.ToArray().AsSpan().SequenceEqual(platform.Data.AsSpan(1000, 2_500_001)));

        async Task<StatusCode> ReadStatusAsync(int index = 0)
        {
            using var call = host.Client.ReadDeletedFile(new DeletedFileRequest { Id = scan.Id, Index = index }, Options);
            return (await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None))).StatusCode;
        }

        // Un seul fichier est en cause : l'application passe au suivant au lieu d'arrêter la copie.
        Assert.Equal(StatusCode.DataLoss, await ReadStatusAsync(1));

        // Support retiré : ce n'est pas le service qui ne répond pas.
        platform.Removed = true;
        Assert.Equal(StatusCode.FailedPrecondition, await ReadStatusAsync());
        platform.Removed = false;

        authenticator.Caller = Callers.OtherAdmin;
        Assert.Equal(StatusCode.NotFound, await ReadStatusAsync());
        authenticator.Caller = Callers.Alice;
        Assert.Equal(StatusCode.PermissionDenied, await ReadStatusAsync());
        authenticator.Caller = Callers.Admin;
        await host.Client.CloseRecoveryScanAsync(new RecoveryScanId { Id = scan.Id }, Options);
        Assert.Equal(StatusCode.NotFound, await ReadStatusAsync());
    }

    [Fact]
    public void ThePipeIsClosedToTheNetworkAndToOtherServices()
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = AccessControl.PipeSecurity();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        Assert.True(security.AreAccessRulesProtected);
        var denied = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.True(denied.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)));
        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.IdentityReference.Value).Distinct();
        Assert.Equal(
            new[]
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
                new SecurityIdentifier(WellKnownSidType.InteractiveSid, null).Value,
                self.User!.Value,
            }.Distinct().Order(StringComparer.Ordinal),
            allowed.Order(StringComparer.Ordinal));

        // Un utilisateur connecté parle au service, il ne peut pas créer un faux canal à sa place.
        Assert.DoesNotContain(rules, r => r.AccessControlType == AccessControlType.Allow
            && r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null))
            && r.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
    }
}
