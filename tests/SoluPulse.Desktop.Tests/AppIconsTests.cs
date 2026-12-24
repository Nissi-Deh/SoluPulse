using System.Runtime.InteropServices;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

public sealed class AppIconsTests : IDisposable
{
    private static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    private readonly string _folder = Directory.CreateTempSubdirectory("solupulse-icones").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Create(string name, byte[] content)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Theory]
    [InlineData(@"C:\App\app.exe,0", @"C:\App\app.exe", 0)]
    [InlineData(@"""C:\Program Files\App, Inc\app.exe"",1", @"C:\Program Files\App, Inc\app.exe", 1)]
    [InlineData(@"C:\App\setup.exe,-101", @"C:\App\setup.exe", -101)]
    [InlineData(@"""C:\App\icon.ico""", @"C:\App\icon.ico", 0)]
    [InlineData(@"C:\App, Inc\app.exe", @"C:\App, Inc\app.exe", 0)]
    public void ReadsTheIconDeclaredToWindows(string icon, string path, int index) => Assert.Equal((path, index), AppIcons.Parse(icon));

    [Fact]
    public void NoIconIsNotAnError()
    {
        Assert.Null(AppIcons.Parse(null));
        Assert.Null(AppIcons.Parse("  "));
        Assert.Null(AppIcons.Load(new ProgramEntry("Jeu", null), "Jeu", 32));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(40)]
    [InlineData(48)]
    [InlineData(64)]
    public void ExtractsTheSizeOfTheScreen(int size)
    {
        var icon = AppIcons.Extract(Explorer, 0, size)!;

        Assert.Equal(size, icon.Size);
        Assert.Equal(size * size * 4, icon.Pixels.Length);
        var opacity = icon.Pixels.Where((_, i) => i % 4 == 3).ToList();
        Assert.Contains((byte)0, opacity); // Un fond transparent, et un dessin.
        Assert.Contains((byte)255, opacity);
    }

    [Fact]
    public void AnOldIconUsesItsMask()
    {
        var icon = AppIcons.Extract(Create("ancienne.ico", OldIcon()), 0, 16)!;

        Assert.Equal(16, icon.Size);
        Assert.Equal([0, 0, 255, 255], icon.Pixels[..4]); // En haut à gauche : rouge opaque.
        Assert.Equal(0, icon.Pixels[^1]); // En bas à droite : transparent.
    }

    [Fact]
    public void ADamagedFileGivesNoIcon()
    {
        var garbage = new byte[4000];
        new Random(1).NextBytes(garbage);
        var truncated = File.ReadAllBytes(Explorer).AsSpan(0, 3000).ToArray();

        Assert.Null(AppIcons.Extract(Create("vide.ico", []), 0, 32));
        Assert.Null(AppIcons.Extract(Create("abime.ico", garbage), 0, 32));
        Assert.Null(AppIcons.Extract(Create("abime.exe", garbage), 0, 32));
        Assert.Null(AppIcons.Extract(Create("coupe.exe", truncated), 0, 32));
        Assert.Null(AppIcons.Extract(Create("coupe.ico", OldIcon()[..100]), 0, 32));
        Assert.Null(AppIcons.Extract(Path.Combine(_folder, "absent.exe"), 0, 32));
        Assert.Null(AppIcons.Extract(_folder, 0, 32));
    }

    [Fact]
    public void ANetworkPathIsNeverOpened()
    {
        var share = $@"\\localhost\{Explorer[0]}$\{Explorer[3..]}";

        Assert.Null(AppIcons.Extract(share, 0, 32));
        Assert.Null(AppIcons.Extract(@"\\?\" + Explorer, 0, 32));
        Assert.Null(AppIcons.Load(new ProgramEntry("Explorateur", null, share + ",0", Path.GetDirectoryName(share)), "Explorateur", 32));
        Assert.Empty(AppIcons.MainPrograms(new ProgramEntry("Explorateur", null, null, Path.GetDirectoryName(share))));
    }

    [Fact]
    public void TheMainProgramIsPreferredToTheUninstaller()
    {
        var uninstaller = Create("unins000.exe", new byte[900]);
        Create("grand-outil.exe", new byte[800]);
        Create("jeu_updater.exe", new byte[700]);
        var game = Create(@"bin\MonJeu.exe", new byte[10]);
        Create(@"bin\outil.exe", new byte[600]);
        var entry = new ProgramEntry("Mon Jeu 2", null, uninstaller + ",0", _folder);

        Assert.Equal([game, Path.Combine(_folder, "grand-outil.exe")], AppIcons.MainPrograms(entry));
        Assert.Equal((uninstaller, 0), AppIcons.Sources(entry, "Jeu").Last());
        Assert.Equal((game, 0), AppIcons.Sources(entry with { Icon = game }, "Jeu").First());
    }

    [Fact]
    public void WindowsHandlesAreReleased()
    {
        AppIcons.Extract(Explorer, 0, 48);
        var (gdi, user) = (GetGuiResources(-1, 0), GetGuiResources(-1, 1));
        for (var i = 0; i < 300; i++)
        {
            Assert.NotNull(AppIcons.Extract(Explorer, 0, 48));
        }

        // Une marge pour les autres tests, qui tournent en même temps.
        Assert.InRange(GetGuiResources(-1, 0), 0u, gdi + 60);
        Assert.InRange(GetGuiResources(-1, 1), 0u, user + 60);
    }

    /// <summary>Icône de 16 pixels en 24 bits, sans opacité : moitié haute rouge, moitié basse masquée.</summary>
    private static byte[] OldIcon()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        const int Colors = 16 * 16 * 3;
        const int Mask = 16 * 4;
        writer.Write([0, 0, 1, 0, 1, 0, 16, 16, 0, 0, 1, 0, 24, 0]);
        writer.Write(40 + Colors + Mask);
        writer.Write(22);
        writer.Write(40);
        writer.Write(16);
        writer.Write(32);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(new byte[24]);
        for (var row = 0; row < 16; row++) // De bas en haut.
        {
            for (var x = 0; x < 16; x++)
            {
                writer.Write(row < 8 ? [0, 0, 0] : new byte[] { 0, 0, 255 });
            }
        }

        for (var row = 0; row < 16; row++)
        {
            writer.Write(row < 8 ? 0xFFFF : 0);
        }

        return stream.ToArray();
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetGuiResources(nint process, uint kind);
}
