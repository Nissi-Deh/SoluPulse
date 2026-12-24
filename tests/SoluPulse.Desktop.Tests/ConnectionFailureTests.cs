using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

public sealed class ConnectionFailureTests
{
    [Fact]
    public void ARefusalSaysWhichWindowToOpen()
    {
        // Réponse du service à une copie lancée depuis un autre dossier que celui de l'installation.
        var failure = ConnectionFailure.From(new RpcException(new Status(StatusCode.PermissionDenied, "Le service SoluPulse a refusé l'accès à cette application.")));

        Assert.True(failure.Refused);
        Assert.Contains("menu Démarrer", failure.Message);
        Assert.DoesNotContain("ne répond pas", failure.Message);
        Assert.Equal("Accès refusé", failure.Label);
    }

    [Fact]
    public void AStoppedServiceIsStillReportedAsNotResponding()
    {
        Exception[] causes =
        [
            new RpcException(new Status(StatusCode.Unavailable, "")),
            new RpcException(new Status(StatusCode.DeadlineExceeded, "")),
            new TimeoutException(),
            new IOException(),
        ];

        Assert.All(causes, cause => Assert.Equal(ConnectionFailure.NotResponding, ConnectionFailure.From(cause)));
    }

    [Fact]
    public void AnImpostorServiceKeepsItsOwnWarning()
    {
        var untrusted = new UntrustedServerException();
        var failure = ConnectionFailure.From(new RpcException(new Status(StatusCode.Unavailable, "", untrusted)));

        Assert.Equal(untrusted.Message, failure.Message);
        Assert.False(failure.Refused);
    }
}
