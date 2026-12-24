using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using SoluPulse.Agent.Security;
using SoluPulse.Agent.Tests.Support;
using SoluPulse.Contracts;

namespace SoluPulse.Agent.Tests;

/// <summary>
/// Le dossier de données peut avoir été créé par un autre compte avant le service. Les tests ne tournent pas en
/// SYSTEM : le compte courant joue le propriétaire accepté, ou l'intrus quand il ne figure pas dans la liste.
/// </summary>
public sealed class DataDirectoryTests : IDisposable
{
    private static readonly SecurityIdentifier Nobody = new(WellKnownSidType.LocalSystemSid, null);

    private readonly TempFolder _temp = new();
    private readonly string _data;

    public DataDirectoryTests() => _data = Path.Combine(_temp.Path, "SoluPulse");

    public void Dispose()
    {
        // Les jonctions d'abord, une par une : la suppression récursive de .NET échoue sur elles.
        foreach (var link in Directory.GetDirectories(_temp.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, AttributesToSkip = 0 })
            .Where(d => File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)).ToList())
        {
            Directory.Delete(link);
        }

        _temp.Dispose();
    }

    /// <summary>Propriétaire réel des fichiers créés ici : le compte, ou « Administrateurs » s'il est élevé.</summary>
    private SecurityIdentifier Owner() =>
        (SecurityIdentifier)new DirectoryInfo(_temp.Path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))!;

    private static DirectorySecurity Security()
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(self.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private IReadOnlyList<string> Prepare(SecurityIdentifier trusted) => new DataDirectory(_data, [trusted], TimeProvider.System).Prepare(Security());

    [Fact]
    public void AFolderOfTheServiceIsKeptWithItsContent()
    {
        Directory.CreateDirectory(Path.Combine(_data, "data"));
        File.WriteAllText(Path.Combine(_data, "data", "solupulse.db"), "base");

        Assert.Empty(Prepare(Owner()));

        Assert.Equal("base", File.ReadAllText(Path.Combine(_data, "data", "solupulse.db")));
        Assert.True(new DirectoryInfo(_data).GetAccessControl().AreAccessRulesProtected);
    }

    [Fact]
    public void AFolderOfAnotherAccountIsSetAsideAndNeverUsed()
    {
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "piege.txt"), "x");

        // Même le dossier neuf appartient ici au compte du test : le service refuse alors de démarrer.
        Assert.Throws<IOException>(() => Prepare(Nobody));

        var aside = Directory.GetDirectories(_temp.Path, "SoluPulse.ecarte-*");
        Assert.Contains(aside, d => File.Exists(Path.Combine(d, "piege.txt")));
        Assert.False(File.Exists(Path.Combine(_data, "piege.txt")));
    }

    [Fact]
    public void ALinkIsMovedWithoutTouchingItsTarget()
    {
        var target = Directory.CreateDirectory(Path.Combine(_temp.Path, "ailleurs")).FullName;
        File.WriteAllText(Path.Combine(target, "document.txt"), "à garder");
        Junction(_data, target);

        Assert.Single(Prepare(Owner()));

        Assert.False(new DirectoryInfo(_data).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Empty(Directory.GetFileSystemEntries(_data));
        Assert.Equal("à garder", File.ReadAllText(Path.Combine(target, "document.txt")));
    }

    [Fact]
    public void ALinkInsideTheFolderIsSetAside()
    {
        var target = Directory.CreateDirectory(Path.Combine(_temp.Path, "ailleurs")).FullName;
        Directory.CreateDirectory(Path.Combine(_data, "logs"));
        Junction(Path.Combine(_data, "data"), target);

        Assert.Contains("data.ecarte-", Assert.Single(Prepare(Owner())), StringComparison.Ordinal);

        Assert.False(Directory.Exists(Path.Combine(_data, "data")));
        Assert.True(Directory.Exists(Path.Combine(_data, "logs")));
        Assert.True(Directory.Exists(target));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TheInstalledApplicationOnlyTalksToAPipeOfTheSystem(bool installed, bool accepted)
    {
        var name = $"solupulse-agent-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000));

        // Compte élevé : le canal appartient aux administrateurs, comme celui du service.
        var elevated = AccessControl.IsSystemOrElevated();
        if (accepted || elevated)
        {
            AgentPipe.RequireTrustedServer(client, installed);
        }
        else
        {
            Assert.Throws<UntrustedServerException>(() => AgentPipe.RequireTrustedServer(client, installed));
        }
    }

    [Fact]
    public void OnlyProgramFilesCountsAsInstalled()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.True(AgentPipe.IsInstalled(Path.Combine(programs, "SoluPulse", "App") + Path.DirectorySeparatorChar));
        Assert.False(AgentPipe.IsInstalled(programs + "2" + Path.DirectorySeparatorChar));
        Assert.False(AgentPipe.IsInstalled(AppContext.BaseDirectory));
    }

    /// <summary>Une jonction ne demande aucun droit particulier, contrairement à un lien symbolique.</summary>
    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
