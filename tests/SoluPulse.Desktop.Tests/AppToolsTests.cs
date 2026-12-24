using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

public sealed class AppToolsTests
{
    private const string FrenchOutput = """
           -    \    |
        Nom                                 ID                         Version   Disponible Source
        -------------------------------------------------------------------------------------------
        7-Zip 24.08 (x64)                   7zip.7zip                  24.08     25.01      winget
        Microsoft Visual C++ v14 Redist…    Microsoft.VCRedist.2015+.x64 14.51   14.52      winget
        Python Launcher                     Python.Launcher            < 3.11.8  3.15.2     winget
        3 mises à niveau disponibles.
        """;

    [Fact]
    public void ReadsTheWingetTableWhateverTheLanguage()
    {
        var upgrades = Winget.Parse(FrenchOutput);

        Assert.Equal(3, upgrades.Count);
        Assert.Equal(new WingetUpgrade("7-Zip 24.08 (x64)", "7zip.7zip", "24.08", "25.01"), upgrades[0]);
        Assert.Equal("Python.Launcher", upgrades[2].Id);
        Assert.Empty(Winget.Parse("Aucune mise à niveau disponible."));
    }

    [Theory]
    [InlineData("Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe", true)]
    [InlineData("--all", false)]
    [InlineData("Gyan.FFmpeg --all", false)]
    [InlineData("Gyan.FFmpeg\n", false)]
    [InlineData(@"..\Run", false)]
    [InlineData("", false)]
    public void OnlyAPlainIdentifierIsGivenToWinget(string id, bool valid) => Assert.Equal(valid, Winget.IsPackageId(id));

    [Fact]
    public async Task WingetIsNeverStartedWithAnInvalidIdentifier()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Winget.UninstallAsync("--all", CancellationToken.None));

        var arguments = Winget.UninstallArguments("Gyan.FFmpeg_Source");
        Assert.Equal(["uninstall", "--product-code", "Gyan.FFmpeg_Source"], arguments.Take(3));
        Assert.DoesNotContain("--silent", arguments);
        Assert.DoesNotContain("--force", arguments);
    }
}
