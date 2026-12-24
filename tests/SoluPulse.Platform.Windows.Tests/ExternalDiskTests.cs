using System.Buffers.Binary;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Actions;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

public sealed class ExternalDiskTests
{
    [Fact]
    public void SmartRequestIsAnAtaPassThroughReadOnly()
    {
        var buffer = new byte[56 + 32 + 512];
        DeviceIo.BuildSmartReadRequest(buffer);

        Assert.Equal(56, BinaryPrimitives.ReadUInt16LittleEndian(buffer));
        Assert.Equal(12, buffer[6]);
        Assert.Equal(1, buffer[8]);
        Assert.Equal(512u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(12)));
        Assert.Equal(88ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(24)));
        Assert.Equal(56u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(32)));
        Assert.Equal([0xA1, 0x08, 0x0E, 0xD0, 0x01, 0x00, 0x4F, 0xC2, 0x00, 0xB0], buffer.AsSpan(36, 10).ToArray());
    }

    [Fact]
    public void PendingSectorsMeanABadDisk()
    {
        var verdict = ExternalDisks.Evaluate(new DiskHealthData
        {
            Smart = new Dictionary<byte, long> { [5] = 0, [197] = 8, [198] = 0 },
        });

        Assert.Equal(DiskHealth.Mauvais, verdict.Health);
        Assert.Contains(verdict.Findings, f => f.Contains("illisible", StringComparison.Ordinal));
    }

    [Fact]
    public void LinkErrorsPointToTheCableNotTheDisk()
    {
        var verdict = ExternalDisks.Evaluate(new DiskHealthData { Smart = new Dictionary<byte, long> { [199] = 12 } });

        Assert.Equal(DiskHealth.Attention, verdict.Health);
        Assert.Contains(verdict.Findings, f => f.Contains("câble", StringComparison.Ordinal));
    }

    [Fact]
    public void ACleanDiskIsGoodAndAMuteEnclosureIsUnknown()
    {
        Assert.Equal(DiskHealth.Bon, ExternalDisks.Evaluate(new DiskHealthData { HealthStatus = 0, Smart = new Dictionary<byte, long> { [5] = 0 } }).Health);
        var unknown = ExternalDisks.Evaluate(new DiskHealthData { HealthStatus = 5 });
        Assert.Equal(DiskHealth.Inconnu, unknown.Health);
        Assert.Contains("test de surface", unknown.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void AWornOutNvmeIsBad()
    {
        var nvme = new NvmeHealth(0, 40, 100, 10, 100, 1000, 3, 0);
        Assert.Equal(DiskHealth.Mauvais, ExternalDisks.Evaluate(new DiskHealthData { Nvme = nvme, HealthStatus = 0 }).Health);
    }

    [Fact]
    public void ReadsTheBugCheckOfA64BitDump()
    {
        var header = new byte[0x40];
        "PAGEDU64"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x38), 0x7B);

        Assert.Equal(0x7Bu, OfflineWindows.DumpBugCheck(header));
        Assert.Null(OfflineWindows.DumpBugCheck(new byte[0x40]));
    }

    [Fact]
    public void ParsesAnInfWithLocalizedStrings()
    {
        string[] lines =
        [
            "; Copyright",
            "[Version]",
            "Signature=\"$WINDOWS NT$\"",
            "Class=Display",
            "Provider=%NVIDIA% ; fabricant",
            "CatalogFile=nv_dispi.cat",
            "DriverVer=05/10/2026,32.0.15.6094",
            "[Strings]",
            "NVIDIA=\"NVIDIA Corporation\"",
        ];

        var driver = OfflineWindows.ParseInf("oem42.inf", lines, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal("oem42.inf", driver.PublishedName);
        Assert.Equal("nv_dispi.inf", driver.OriginalName);
        Assert.Equal("NVIDIA Corporation", driver.Provider);
        Assert.Equal("Display", driver.Class);
    }

    [Fact]
    public void ControlDataCatchesAFakeDriveThatWrapsAround()
    {
        var block = new byte[1024 * 1024];
        DiskTests.Fill(block, 64L * 1024 * 1024);
        Assert.True(DiskTests.Check(block, 64L * 1024 * 1024));

        // Une fausse clé relit, au-delà de sa vraie capacité, ce qui a été écrit au début.
        Assert.False(DiskTests.Check(block, 8L * 1024 * 1024 * 1024 + 64L * 1024 * 1024));
        block[5000] ^= 1;
        Assert.False(DiskTests.Check(block, 64L * 1024 * 1024));
    }

    [Fact]
    public void SlowReadsSuggestUsb2()
    {
        Assert.Contains("USB 2", DiskTests.UsbAdvice(32), StringComparison.Ordinal);
        Assert.Equal("", DiskTests.UsbAdvice(380));
    }

    [Theory]
    [InlineData("E:", true)]
    [InlineData("e:", false)]
    [InlineData("E:\\", false)]
    [InlineData("E:\\Windows", false)]
    [InlineData("\\\\?\\Volume{x}\\", false)]
    public void OnlyPlainDriveLettersAreAccepted(string value, bool expected) =>
        Assert.Equal(expected, ExternalDisks.IsDriveLetter(value));

    [Fact]
    public void TheRunningWindowsCanNeverBeTargeted()
    {
        Assert.Throws<ActionParameterException>(() => ExternalTargets.RequireWindows(ExternalDisks.SystemRoot.ToUpperInvariant()));
        Assert.Throws<ActionParameterException>(() => ExternalTargets.RequireWindows("C:\\Windows"));
    }

    [Theory]
    [InlineData("E:oem12.inf", true)]
    [InlineData("E:oem12.inf & del", false)]
    [InlineData("E:..\\oem1.inf", false)]
    [InlineData("E:nvlddmkm.sys", false)]
    public void DriverChoicesAreStrict(string value, bool expected) =>
        Assert.Equal(expected, ExternalTargets.DriverValue().IsMatch(value));

    [Fact]
    public void NamesWindowsFromItsBuild()
    {
        Assert.StartsWith("Windows 11", ExternalDisks.WindowsName("10.0.26100.2314"), StringComparison.Ordinal);
        Assert.StartsWith("Windows 10", ExternalDisks.WindowsName("10.0.19045.5131"), StringComparison.Ordinal);
    }

    [Fact]
    public void ExternalRepairsNeverTouchThisPcAndAreRegistered()
    {
        var actions = WindowsPlatform.Actions().Where(a => a.Descriptor.Id.StartsWith("ACT-EXT-", StringComparison.Ordinal)).ToList();

        Assert.Equal(8, actions.Count);
        Assert.All(actions, a => Assert.False(a.Descriptor.TouchesSystem));
        Assert.All(actions.Where(a => a.Descriptor.Kind == ActionKind.Systeme), a => Assert.True(a.Descriptor.Risk >= RiskLevel.Moyen));
    }

    /// <summary>Sans disque branché, la liste est vide et seul le cas du disque absent est vérifié.</summary>
    [Fact]
    public void FindingOneDiskGivesTheSameAnswerAsTheWholeList()
    {
        foreach (var disk in ExternalDisks.List())
        {
            Assert.Equal((disk.Model, disk.Serial, disk.Size), ExternalDisks.Find(disk.Number) is { } found ? (found.Model, found.Serial, found.Size) : default);
            foreach (var volume in disk.Volumes.Where(v => v.Letter.Length > 0))
            {
                Assert.Equal(disk.Number, ExternalDisks.FindVolume(volume.Letter)?.Disk.Number);
            }
        }

        Assert.Null(ExternalDisks.Find(9999));
        Assert.Null(ExternalDisks.FindVolume(ExternalDisks.SystemRoot));
    }
}
