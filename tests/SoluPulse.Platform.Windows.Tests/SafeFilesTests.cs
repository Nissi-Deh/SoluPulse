using System.Diagnostics;
using System.Security.Principal;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Actions;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>
/// Le service tourne sous SYSTEM dans des dossiers où un utilisateur peut écrire : un dossier remplacé par
/// une jonction ne doit jamais l'amener à agir ailleurs.
/// </summary>
public sealed class SafeFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"solupulse-liens-{Guid.NewGuid():N}");
    private readonly string _user;
    private readonly string _protected;

    public SafeFilesTests()
    {
        _user = Directory.CreateDirectory(Path.Combine(_folder, "utilisateur")).FullName;
        _protected = Directory.CreateDirectory(Path.Combine(_folder, "protege")).FullName;
    }

    public void Dispose()
    {
        // Les jonctions d'abord, pour ne jamais supprimer à travers elles.
        foreach (var link in Directory.EnumerateDirectories(_user).Where(d => File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)))
        {
            Directory.Delete(link);
        }

        Directory.Delete(_folder, recursive: true);
    }

    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact]
    public void AFolderSwappedForAJunctionAfterListingProtectsItsTarget()
    {
        var victim = Path.Combine(_protected, "important.dll");
        File.WriteAllText(victim, "système");
        var listed = Path.Combine(_user, "cache", "important.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(listed)!);
        File.WriteAllText(listed, "leurre");

        // Le parcours a vu « cache\important.dll » ; l'utilisateur remplace alors le dossier.
        Directory.Delete(Path.GetDirectoryName(listed)!, recursive: true);
        Junction(Path.GetDirectoryName(listed)!, _protected);

        Assert.True(File.Exists(listed));
        Assert.False(SafeFiles.Delete(listed));
        Assert.False(Files.TryDelete(listed));
        Assert.False(SafeFiles.IsGenuine(listed));
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void DeletingAWholeFolderNeverFollowsAPlantedJunction()
    {
        var victim = Path.Combine(_protected, "important.dll");
        File.WriteAllText(victim, "système");
        var root = Path.Combine(_user, "Temp");
        Junction(root, _protected);

        var result = Files.Delete([root]);

        Assert.Equal(0, result.Count);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void NewFilesAreNeverLeftBehindAJunction()
    {
        var link = Path.Combine(_user, "SoluPulse-test");
        Junction(link, _protected);

        Assert.Throws<IOException>(() => SafeFiles.CreateNew(Path.Combine(link, "bloc-00000.bin"), FileOptions.None, 1024).Dispose());

        Assert.Empty(Directory.EnumerateFileSystemEntries(_protected));
        Assert.Null(SafeFiles.Pin(link));
    }

    [Fact]
    public void APinnedFolderCannotBeReplaced()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_user, "test")).FullName;
        using (SafeFiles.Pin(folder))
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-ancien"));
        }

        Assert.True(SafeFiles.Delete(folder));
    }

    [Fact]
    public void DeletesReadOnlyFilesButOnlyEmptyFolders()
    {
        var file = Path.Combine(_user, "lecture-seule.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Assert.False(SafeFiles.Delete(_user));
        Assert.True(SafeFiles.Delete(file));
        Assert.False(File.Exists(file));
        Assert.False(SafeFiles.Delete(file));
    }

    [Fact]
    public void TheMoveTargetIsRefusedThroughAJunction()
    {
        var security = new System.Security.AccessControl.DirectorySecurity();
        using var self = WindowsIdentity.GetCurrent();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(self.User!, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        var link = Path.Combine(_user, "Alice");
        Junction(link, _protected);

        Assert.Throws<IOException>(() => SafeFiles.CreateDirectory(Path.Combine(link, "Documents"), security));

        var direct = Path.Combine(_user, "Bob", "Documents");
        SafeFiles.CreateDirectory(direct, security);
        var rules = new DirectoryInfo(direct).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
        Assert.Equal(self.User, Assert.Single(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>()).IdentityReference);
    }

    [Fact]
    public void AnInterruptedDiskTestIsCleanedWithoutTouchingOtherFolders()
    {
        var leftover = Directory.CreateDirectory(Path.Combine(_user, $"SoluPulse-test-{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(leftover, "bloc-00000.bin"), "x");
        var other = Directory.CreateDirectory(Path.Combine(_user, "SoluPulse-test-photos")).FullName;

        DiskTests.RemoveLeftovers(_user);

        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void WorkForAnotherUserIsNeverDoneWithTheRightsOfTheService()
    {
        using var self = WindowsIdentity.GetCurrent();
        Assert.Equal(7, UserSession.Run(self.User!.Value, () => 7));

        var ran = false;
        Assert.Throws<ActionParameterException>(() => UserSession.Run("S-1-5-21-1000-1000-1000-1001", () => ran = true));
        Assert.False(ran);
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\Documents", @"C:\Users\Alice", true)]
    [InlineData(@"C:\Users\Alice2\Documents", @"C:\Users\Alice", false)]
    [InlineData(@"C:\Users\Alice\..\..\Windows", @"C:\Users\Alice", false)]
    public void RecoveryStaysInsideTheProfile(string path, string profile, bool expected) =>
        Assert.Equal(expected, MoveUserFolderAction.IsInside(path, profile));
}
