using System.Diagnostics.Eventing.Reader;
using System.Text;
using System.Text.Json;
using System.Xml;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Actions;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Disques et clés branchés : leur contenu n'est pas sûr, et une même lettre peut passer à un autre disque.</summary>
public sealed class ExternalSafetyTests : IDisposable
{
    private static readonly DiskIdentity Disk = new(@"\\?\Volume{11111111-1111-1111-1111-111111111111}\", "SERIE-1", @"\\?\Volume{22222222-2222-2222-2222-222222222222}\");

    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // --- Démarrage ------------------------------------------------------------------------------

    [Theory]
    [InlineData("UEFI")]
    [InlineData("BIOS")]
    public void TheBootConfigurationIsPutBackOnTheSameDisk(string firmware)
    {
        var bcd = RepairOfflineBootAction.BcdPath(_folder.Path, firmware);
        Directory.CreateDirectory(Path.GetDirectoryName(bcd)!);
        File.WriteAllText(bcd, "avant");
        var saved = JsonSerializer.Deserialize<RepairOfflineBootAction.Backup>(JsonSerializer.Serialize(RepairOfflineBootAction.Save(_folder.Path, firmware, Disk)))!;
        File.WriteAllText(bcd, "après la réparation");

        Assert.True(RepairOfflineBootAction.Restore(saved, _folder.Path, firmware, Disk with { }).Success);
        Assert.Equal("avant", File.ReadAllText(bcd));
    }

    [Fact]
    public void AnotherDiskIsNeverWritten()
    {
        var bcd = _folder.File("autre disque", "EFI", "Microsoft", "Boot", "BCD");
        var saved = new RepairOfflineBootAction.Backup(Convert.ToBase64String("avant"u8), Disk);

        foreach (var other in new[] { Disk with { Serial = "SERIE-2" }, Disk with { Volume = @"\\?\Volume{3}\" }, Disk with { Boot = @"\\?\Volume{3}\" } })
        {
            Assert.Throws<ActionParameterException>(() => RepairOfflineBootAction.Restore(saved, _folder.Path, "UEFI", other));
        }

        // Sauvegarde d'une version précédente : un chemin, sans identité.
        var old = JsonSerializer.Deserialize<RepairOfflineBootAction.Backup>($$"""{"Path":{{JsonSerializer.Serialize(bcd)}},"Content":"YXZhbnQ="}""")!;
        var error = Assert.Throws<ActionParameterException>(() => RepairOfflineBootAction.Restore(old, _folder.Path, "UEFI", Disk));
        Assert.Contains("version précédente", error.Message, StringComparison.Ordinal);
        Assert.Equal("autre disque", File.ReadAllText(bcd));
    }

    [Fact]
    public void TheBootConfigurationIsNeverWrittenThroughALink()
    {
        var victim = _folder.File("système", "cible", "BCD");
        Directory.CreateDirectory(_folder.At("disque", "EFI", "Microsoft"));
        _folder.Junction(_folder.At("cible"), "disque", "EFI", "Microsoft", "Boot");
        var saved = new RepairOfflineBootAction.Backup(Convert.ToBase64String("avant"u8), Disk);

        Assert.Throws<IOException>(() => RepairOfflineBootAction.Restore(saved, _folder.At("disque"), "UEFI", Disk));
        Assert.Throws<IOException>(() => RepairOfflineBootAction.Save(_folder.At("disque"), "UEFI", Disk));
        Assert.Equal("système", File.ReadAllText(victim));
    }

    [Fact]
    public void AHugeBootConfigurationStopsTheRepair()
    {
        var bcd = _folder.File("", "Boot", "BCD");
        using (var stream = File.OpenWrite(bcd))
        {
            stream.SetLength(RepairOfflineBootAction.MaxBcdSize + 1);
        }

        Assert.Throws<IOException>(() => RepairOfflineBootAction.Save(_folder.Path, "BIOS", Disk));
        File.Delete(bcd);
        Assert.Null(RepairOfflineBootAction.Save(_folder.Path, "BIOS", Disk).Content);
    }

    // --- Windows hors ligne ---------------------------------------------------------------------

    [Theory]
    [InlineData(@"..\..\..\Windows\System32\drivers\pilote.cat")]
    [InlineData("*.cat")]
    [InlineData(@"C:\pilote.cat")]
    [InlineData("pilote.cat:flux")]
    [InlineData("..")]
    public void ADriverNameNeverLeavesItsFolder(string catalog)
    {
        var driver = OfflineWindows.ParseInf("oem1.inf", ["[Version]", $"CatalogFile={catalog}", $"Provider={new string('x', 5000)}"], DateTime.UnixEpoch);

        Assert.Equal("oem1.inf", driver.OriginalName);
        Assert.True(driver.Provider.Length <= 101);
    }

    [Fact]
    public void ReadsAnsiAndUnicodeDriverFilesButNotHugeOrLinkedOnes()
    {
        const string Inf = "[Version]\r\nClass=Display\r\nProvider=\"Société\"\r\nCatalogFile=pilote.cat\r\n";
        var folder = _folder.Folder("Windows", "INF");
        File.WriteAllText(Path.Combine(folder, "oem1.inf"), Inf, Encoding.Unicode);
        File.WriteAllText(Path.Combine(folder, "oem2.inf"), Inf, Encoding.Latin1);
        using (var huge = File.Create(Path.Combine(folder, "oem3.inf")))
        {
            huge.SetLength(20 << 20);
        }

        var drivers = OfflineWindows.Drivers(_folder.Path);

        Assert.Equal(["oem1.inf", "oem2.inf"], drivers.Select(d => d.PublishedName).Order());
        Assert.All(drivers, d => Assert.Equal(("Société", "Display", "pilote.inf"), (d.Provider, d.Class, d.OriginalName)));

        _folder.Junction(_folder.At("Windows"), "autre", "Windows");
        Assert.Empty(OfflineWindows.Drivers(_folder.At("autre")));
    }

    [Fact]
    public void ADriverIsCopiedWithoutItsLinks()
    {
        _folder.File("inf", "pilote", "pilote.inf");
        _folder.File("sys", "pilote", "x64", "pilote.sys");
        _folder.File("secret", "ailleurs", "secret.txt");
        _folder.Junction(_folder.At("ailleurs"), "pilote", "lien");

        OfflineWindows.CopyDriver(_folder.At("pilote"), _folder.At("copie"), long.MaxValue);

        Assert.Equal("inf", File.ReadAllText(_folder.At("copie", "pilote.inf")));
        Assert.Equal("sys", File.ReadAllText(_folder.At("copie", "x64", "pilote.sys")));
        Assert.False(Directory.Exists(_folder.At("copie", "lien")));

        Assert.Throws<IOException>(() => OfflineWindows.CopyDriver(_folder.At("pilote"), _folder.At("copie2"), 1 << 20));
        Assert.False(Directory.Exists(_folder.At("copie2")));
    }

    [Fact]
    public void ADamagedEventDoesNotStopTheDiagnosis()
    {
        var when = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        const string BugCheck = "Microsoft-Windows-WER-SystemErrorReporting";

        Assert.Null(OfflineWindows.Describe(() => (null, BugCheck, 1001), () => "<Event/>"));
        Assert.Null(OfflineWindows.Describe(() => (DateTime.MinValue, BugCheck, 1001), () => "<Event/>"));
        Assert.Null(OfflineWindows.Describe(() => (DateTime.UtcNow.AddYears(5), "disk", 7), () => "<Event/>"));
        Assert.Null(OfflineWindows.Describe(() => (when, BugCheck, 1001), () => "<Event>\u0001"));
        Assert.Null(OfflineWindows.Describe(() => throw new EventLogException("abîmé"), () => ""));
        Assert.Equal(when, OfflineWindows.Describe(() => (when, "disk", 7), () => throw new XmlException())!.When);
    }

    // --- Tests de disque ------------------------------------------------------------------------

    [Theory]
    [InlineData(1167, true, true)] // Appareil non connecté.
    [InlineData(433, true, true)]
    [InlineData(1006, true, true)]
    [InlineData(23, true, false)] // Secteur illisible sur un disque présent : une vraie panne.
    [InlineData(1117, true, false)]
    [InlineData(1117, false, true)]
    [InlineData(21, false, true)]
    public void ADisconnectedDiskIsNotADefectiveDisk(int code, bool present, bool unplugged)
    {
        var error = new IOException("erreur", unchecked((int)0x80070000) | code);

        Assert.Equal(unplugged, DiskTests.IsUnplugged(error, () => present));
        var thrown = Assert.Throws<IOException>(() => DiskTests.WhilePluggedIn(() => throw error, () => present));
        Assert.Equal(unplugged ? "Le disque a été débranché pendant le test." : "erreur", thrown.Message);
    }

    [Fact]
    public void AUsbKeyIsRecognisedByMoreThanItsLetter()
    {
        var system = VolumeIdentity.Of(ExternalDisks.SystemRoot + @"\");
        Assert.NotNull(system);
        Assert.Equal(system, VolumeIdentity.Of(ExternalDisks.SystemRoot + @"\"));

        Assert.Equal((@"E:\", "12AB34CD-1000"), CleanUsbDriveAction.Target(@"E:\#12AB34CD-1000"));
        foreach (var value in new[] { @"E:\", @"E:\#", @"E:\x#1", "#1", @"\\x#1", "" })
        {
            Assert.Throws<ActionParameterException>(() => CleanUsbDriveAction.Target(value));
        }

        var plan = new CleanUsbDriveAction.UsbCleanPlan("q", [new(@"E:\photos.lnk", @"q\photos.lnk")], [new(@"E:\photos", FileAttributes.Hidden)], "A-1");
        Assert.True(CleanUsbDriveAction.IsSameKey(plan, root => root == @"E:\" ? "A-1" : null));
        Assert.False(CleanUsbDriveAction.IsSameKey(plan, _ => "B-2"));
        Assert.False(CleanUsbDriveAction.IsSameKey(plan, _ => null));
        Assert.False(CleanUsbDriveAction.IsSameKey(plan with { Identity = null }, _ => null));
        Assert.False(CleanUsbDriveAction.IsSameKey(plan with { Files = [new(@"E:\sous\a.lnk", "q")] }, _ => "A-1"));
    }

    [Fact]
    public void CopiesAreCompleteAndNeverOverwrite()
    {
        var source = _folder.At("source.bin");
        var content = new byte[(1 << 20) + 12345];
        Random.Shared.NextBytes(content);
        File.WriteAllBytes(source, content);

        Assert.True(SafeFiles.Copy(source, _folder.At("copie.bin")));
        Assert.Equal(content, File.ReadAllBytes(_folder.At("copie.bin")));

        var existing = _folder.File("déjà là", "existant.bin");
        Assert.Throws<IOException>(() => SafeFiles.Copy(source, existing));
        Assert.Equal("déjà là", File.ReadAllText(existing));
        Assert.False(SafeFiles.Copy(source, _folder.At("trop-gros.bin"), 1000));
        Assert.False(File.Exists(_folder.At("trop-gros.bin")));
    }
}
