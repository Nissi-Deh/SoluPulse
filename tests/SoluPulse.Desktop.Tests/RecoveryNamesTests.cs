using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Tests;

/// <summary>Les noms viennent d'un support qui n'est pas de confiance : aucun ne doit mener hors du dossier choisi.</summary>
public sealed class RecoveryNamesTests
{
    private const string Root = @"D:\Copies\Fichiers récupérés 2026-12-23 14h05";

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("Été à la mer.mp3", "Été à la mer.mp3")]
    [InlineData("履歴書.pdf", "履歴書.pdf")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("photo.jpg:flux", "photo.jpg_flux")]
    [InlineData(@"..\..\Windows\System32\evil.dll", ".._.._Windows_System32_evil.dll")]
    [InlineData("C:/Windows/evil.exe", "C__Windows_evil.exe")]
    [InlineData("rapport.pdf. . ", "rapport.pdf")]
    [InlineData("  début.txt", "début.txt")]
    [InlineData("photo\u202Egpj.exe", "photogpj.exe")]
    [InlineData("a\u200Bb\u2066c\u0000d\r\ne.txt", "abcde.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("NUL .txt", "_NUL .txt")]
    [InlineData("Aux.tar.gz", "_Aux.tar.gz")]
    [InlineData("com1", "_com1")]
    [InlineData("LPT\u00B2.log", "_LPT\u00B2.log")]
    [InlineData("CONIN$", "_CONIN$")]
    [InlineData("COM10.txt", "COM10.txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("", RecoveryNames.Unnamed)]
    [InlineData(null, RecoveryNames.Unnamed)]
    [InlineData(".", RecoveryNames.Unnamed)]
    [InlineData("..", RecoveryNames.Unnamed)]
    [InlineData(" . . ", RecoveryNames.Unnamed)]
    [InlineData("\u202E", RecoveryNames.Unnamed)]
    public void NamesAreCleaned(string? raw, string expected) => Assert.Equal(expected, RecoveryNames.File(raw));

    [Theory]
    [InlineData(@"DCIM\100CANON", @"DCIM|100CANON")]
    [InlineData("/home/moi/photos/", "home|moi|photos")]
    [InlineData(@"E:\Photos\2024", "Photos|2024")]
    [InlineData(@"..\..\Windows", "Windows")]
    [InlineData(@"a\..\..\b\.\c", "a|b|c")]
    [InlineData(@"\\serveur\partage", "serveur|partage")]
    [InlineData(@"Photos\C:\x", "Photos|C_|x")]
    [InlineData(@"nul\fin. ", "_nul|fin")]
    [InlineData("\u202E.\u202E.\\x", "x")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void FoldersAreCleaned(string? raw, string expected) => Assert.Equal(expected, string.Join('|', RecoveryNames.Folders(raw)));

    /// <summary>Hors de la liste ci-dessus : xUnit y remplacerait le demi-caractère avant l'essai.</summary>
    [Fact]
    public void HalfACharacterIsReplaced() => Assert.Equal("demi_.txt", RecoveryNames.File("demi\uD83D.txt"));

    [Fact]
    public void LongNamesKeepTheirExtensionAndNeverCutACharacterInTwo()
    {
        var name = RecoveryNames.File(string.Concat(Enumerable.Repeat("😀", 200)) + ".jpeg");

        Assert.True(name.Length <= 150);
        Assert.EndsWith(".jpeg", name, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', name);
        Assert.False(char.IsHighSurrogate(name[^6]));
    }

    [Fact]
    public void ATooLongPathLosesItsDeepestFoldersThenPartOfItsName()
    {
        var folder = string.Join('\\', Enumerable.Range(0, 60).Select(i => $"dossier numéro {i}"));

        var (folders, name) = RecoveryNames.Place(Root, folder, new string('n', 300) + ".docx");

        Assert.True(Path.Combine([Root, .. folders, name]).Length <= 240);
        Assert.EndsWith(".docx", name, StringComparison.Ordinal);
        Assert.All(folders, (f, i) => Assert.Equal($"dossier numéro {i}", f));
    }

    [Fact]
    public void NothingEverLeavesTheChosenFolder()
    {
        string[] pieces = ["..", ".", "C:", @"\", "/", @"\\?\C:", "NUL", " ", "\u202E", "a", ":", "..\\", "%TEMP%", "\0", "~", "...", "CON.", "\uD800"];
        var random = new Random(20261223);
        for (var i = 0; i < 5000; i++)
        {
            string Draw() => string.Concat(Enumerable.Range(0, random.Next(1, 8)).Select(_ => pieces[random.Next(pieces.Length)]));
            var (folders, name) = RecoveryNames.Place(Root, Draw(), Draw());
            var path = Path.Combine([Root, .. folders, name]);

            Assert.True(RecoveryNames.IsInside(Root, path), path);
            Assert.Equal(path, Path.GetFullPath(path)); // Windows ne le réinterprète pas.
        }
    }

    [Theory]
    [InlineData(@"D:\Copies\x\a.txt", true)]
    [InlineData(@"D:\Copies\..\a.txt", false)]
    [InlineData(@"D:\Copies bis\a.txt", false)]
    [InlineData(@"D:\Copies", false)]
    public void TheLastCheckComparesWholeFolderNames(string path, bool inside) => Assert.Equal(inside, RecoveryNames.IsInside(@"D:\Copies", path));

    [Theory]
    [InlineData("photo.jpg", 2, "photo (2).jpg")]
    [InlineData("sans extension", 3, "sans extension (3)")]
    [InlineData(".gitignore", 2, ".gitignore (2)")]
    [InlineData("archive.tar.gz", 2, "archive.tar (2).gz")]
    public void DuplicatesAreNumberedBeforeTheExtension(string name, int number, string expected) => Assert.Equal(expected, RecoveryNames.Numbered(name, number));

    [Fact]
    public void TheFirstFreeNameIsTaken()
    {
        HashSet<string> taken = ["a.txt", "a (2).txt"];

        Assert.Equal("a (3).txt", RecoveryNames.Free("a.txt", taken.Contains));
        Assert.Equal("b.txt", RecoveryNames.Free("b.txt", taken.Contains));
    }
}
