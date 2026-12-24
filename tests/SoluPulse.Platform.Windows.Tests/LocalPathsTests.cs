using System.Diagnostics;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Actions;
using SoluPulse.Platform.Windows.Collectors;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Les chemins écrits par un utilisateur, vérifiés avant que le service y accède.</summary>
public sealed class LocalPathsTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData(@"\\serveur\partage\Documents")]
    [InlineData("//serveur/partage/Documents")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\UNC\serveur\partage")]
    [InlineData(@"\??\C:\Windows")]
    [InlineData(@"C:\Users\A\..\B\Documents")]
    [InlineData(@"C:Documents")]
    [InlineData("Documents")]
    [InlineData("C:\\Docu\0ments")]
    [InlineData(@"C:\Documents|x")]
    [InlineData(@"C:\Documents:flux")]
    [InlineData("")]
    [InlineData(null)]
    public void OnlyPlainLocalPathsAreAccepted(string? path) =>
        Assert.Null(LocalPaths.Fixed(path, _ => throw new InvalidOperationException("Le lecteur ne doit pas être interrogé.")));

    [Fact]
    public void NetworkAndRemovableDrivesAreRefused()
    {
        Assert.Null(LocalPaths.Fixed(@"Z:\Documents", _ => DriveType.Network));
        Assert.Null(LocalPaths.Fixed(@"E:\Documents", _ => DriveType.Removable));
        Assert.Equal(@"D:\Mes documents\a", LocalPaths.Fixed(@" d:/Mes documents//a\ ", root => root == @"D:\" ? DriveType.Fixed : DriveType.Network));
    }

    [Fact]
    public void UserFoldersOutsideThisPcAreLeftOut()
    {
        var values = new Dictionary<string, object> { ["Personal"] = @"\\serveur\partage\Documents", ["Desktop"] = 42, ["My Pictures"] = @"C:\Im|ages", ["My Video"] = @"%USERPROFILE%\Videos" };

        var folders = UserFolders.FromRegistry(values.GetValueOrDefault, @"C:\Users\A", _ => DriveType.Fixed);

        Assert.DoesNotContain(folders, f => f.ValueName is "Personal" or "My Pictures");
        Assert.Contains(folders, f => f.ValueName == "Desktop" && f.Path == @"C:\Users\A\Desktop");
        Assert.Contains(folders, f => f.ValueName == "My Video" && f.Path == @"C:\Users\A\Videos");
        Assert.Empty(UserFolders.FromRegistry(_ => @"Z:\Documents", @"C:\Users\A", _ => DriveType.Network));
    }

    [Fact]
    public void LinksAreSeenAnywhereInAPath()
    {
        var target = _folder.Folder("cible", "sous-dossier");
        var link = _folder.Junction(_folder.At("cible"), "lien");

        Assert.Equal(false, LocalPaths.HasLink(target));
        Assert.Equal(true, LocalPaths.HasLink(link));
        Assert.Equal(true, LocalPaths.HasLink(Path.Combine(link, "sous-dossier")));
        Assert.Null(LocalPaths.HasLink(_folder.At("absent")));
        Assert.False(LocalPaths.IsDirectory(link));
        Assert.Empty(LocalPaths.List(link, "*", 10, directories: true));
        Assert.DoesNotContain(link, LocalPaths.List(_folder.Path, "*", 10, directories: true));
    }

    [Fact]
    public void ListsAreLimitedInNumber()
    {
        for (var i = 0; i < 5; i++)
        {
            _folder.File("x", $"{i}.txt");
        }

        Assert.Equal(3, LocalPaths.List(_folder.Path, "*.txt", 3).Count);
    }

    [Fact]
    public void ACacheReplacedByALinkIsNeitherMeasuredNorEmptied()
    {
        var victim = _folder.File("important", "cible", "fichier.txt");
        var cache = _folder.Junction(_folder.At("cible"), "cache");

        Assert.Equal((0, 0), Files.Measure([cache]));
        Assert.Equal(0, Files.Delete([cache]).Count);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void AProgramFolderThatIsALinkIsNotRead()
    {
        _folder.File("x", "cible", "secret.exe");
        var link = _folder.Junction(_folder.At("cible"), "programme");

        Assert.Empty(AppUsageCollector.Executables(new InstalledPrograms.Program("Jeu", null, null, link)));
        Assert.Empty(AppUsageCollector.Executables(new InstalledPrograms.Program("Jeu", null, null, "C:\\Je\0u")));
        Assert.Equal(["SECRET.EXE"], AppUsageCollector.Executables(new InstalledPrograms.Program("Jeu", null, null, _folder.At("cible"))));
    }

    [Fact]
    public void MovingAFolderCreatesNothingBehindALink()
    {
        _folder.File("x", "source", "sous", "a.txt");
        var target = _folder.Folder("destination");
        var elsewhere = _folder.Folder("ailleurs");
        _folder.Junction(elsewhere, "destination", "sous");

        var result = Files.MoveTree(_folder.At("source"), target);

        Assert.Equal(1, result.Skipped);
        Assert.True(File.Exists(_folder.At("source", "sous", "a.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Throws<IOException>(() => Files.MoveTree(_folder.At("source"), _folder.At("destination", "sous", "neuf")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void ReadingIsBoundedAndNeverFollowsALink()
    {
        var file = _folder.File("0123456789", "cible", "a.txt");
        var link = _folder.Junction(_folder.At("cible"), "lien");

        Assert.Equal("0123456789"u8.ToArray(), SafeFiles.Read(file, 10));
        Assert.Null(SafeFiles.Read(file, 9));
        Assert.Null(SafeFiles.Read(Path.Combine(link, "a.txt"), 10));
        Assert.Null(SafeFiles.Read(_folder.At("absent"), 10));
        Assert.Null(ThreatCollector.ReadJson(_folder.File("{", "Preferences")));
    }


    [Fact]
    public void WritingReplacesTheFileButNeverBehindALink()
    {
        var file = _folder.File("ancien et plus long", "cible", "a.txt");
        var link = _folder.Junction(_folder.At("cible"), "lien");

        SafeFiles.Write(file, "neuf"u8);
        Assert.Equal("neuf", File.ReadAllText(file));
        SafeFiles.Write(_folder.At("cible", "b.txt"), "b"u8);
        Assert.Equal("b", File.ReadAllText(_folder.At("cible", "b.txt")));

        Assert.Throws<IOException>(() => SafeFiles.Write(Path.Combine(link, "a.txt"), "x"u8));
        Assert.Throws<IOException>(() => SafeFiles.Write(_folder.At("absent", "a.txt"), "x"u8));
        Assert.Equal("neuf", File.ReadAllText(file));
    }

    [Fact]
    public void AFileWithASecondNameElsewhereIsNotWritten()
    {
        var file = _folder.File("système", "protege.txt");
        var other = _folder.At("lien-physique.txt");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{other}\" \"{file}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            process.WaitForExit();
        }

        Assert.Throws<IOException>(() => SafeFiles.Write(other, "x"u8));
        Assert.Equal("système", File.ReadAllText(file));
    }

    [Fact]
    public void RegistryLinksAreRecognised()
    {
        using var software = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SOFTWARE")!;
        using var link = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet")!;

        Assert.True(UserHive.IsGenuine(software));
        Assert.False(UserHive.IsGenuine(link)); // CurrentControlSet est un lien vers ControlSet001.
        Assert.Null(UserHive.OpenWritable("S-1-5-21-1-2-3-99999", "Environment"));
    }

    [Theory]
    [InlineData(1008, true)]
    [InlineData(2, true)]
    [InlineData(1312, true)] // Session fermée entre la liste et la demande.
    [InlineData(7022, true)]
    [InlineData(1314, false)] // Droit manquant : une vraie erreur.
    [InlineData(5, false)]
    public void AClosedSessionIsNotAnError(int error, bool expected) => Assert.Equal(expected, UserSession.IsWithoutUser(error));

    [Fact]
    public async Task AFolderOnAMissingDiskIsPutBackLater()
    {
        var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
        var letter = "ZYXWVUTSRQP".First(c => !used.Contains(c));
        var old = _folder.Folder("Documents");
        var backup = System.Text.Json.JsonSerializer.Serialize(new
        {
            Sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value,
            Key = "documents",
            ValueName = "Personal",
            AliasValueName = "",
            OldPath = old,
            NewPath = $@"{letter}:\Documents",
        });
        var context = new ActionContext(new Dictionary<string, string>(), CallerIdentity.Automatic, backup, Recovery: true);

        await Assert.ThrowsAsync<RecoveryPostponedException>(() => new MoveUserFolderAction().UndoAsync(context, backup, default));

        var outcome = await new MoveUserFolderAction().UndoAsync(context with { Recovery = false }, backup, default);
        Assert.False(outcome.Success);
        Assert.Contains($@"{letter}:\", outcome.Message, StringComparison.Ordinal);
    }
}
