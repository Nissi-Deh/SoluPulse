using System.Text.Json;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows.Collectors;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Platform.Windows.Tests;

/// <summary>Un compte standard ne voit que ses données et celles du PC.</summary>
public sealed class PersonalDataTests
{
    private const string Alice = "S-1-5-21-1-2-3-1001";
    private const string Bob = "S-1-5-21-1-2-3-1002";

    private static readonly CallerIdentity User = new(Alice, @"PC\Alice");
    private static readonly CallerIdentity Admin = new(Alice, @"PC\Alice", Administrator: true);

    private static string[] One(string value) => [value];

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static string Threats() => Json(new PersonalSnapshot
    {
        Machine = new { Hosts = One("hosts modifié"), DemarrageSuspects = One("du PC") },
        Administrateurs = new Dictionary<string, object?> { ["ExclusionsDefender"] = One("dossier exclu") },
        Comptes = new Dictionary<string, object>
        {
            [Alice] = new { SitesNotifications = One("site-alice"), DemarrageSuspects = One("d'Alice") },
            [Bob] = new { SitesNotifications = One("site-bob"), DemarrageSuspects = One("de Bob") },
        },
    });

    [Fact]
    public void AStandardAccountOnlySeesItsOwnDataAndThePcs()
    {
        var view = JsonDocument.Parse(PersonalData.For("menaces", Threats(), User)!).RootElement;

        Assert.Equal("hosts modifié", view.GetProperty("hosts")[0].GetString());
        Assert.Equal(["du PC", "d'Alice"], view.GetProperty("demarrageSuspects").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("site-alice", Assert.Single(view.GetProperty("sitesNotifications").EnumerateArray()).GetString());
        Assert.False(view.TryGetProperty("exclusionsDefender", out _) || view.TryGetProperty("ExclusionsDefender", out _));
        Assert.DoesNotContain(Bob, view.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Alice, view.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAdministratorSeesEverything()
    {
        var view = PersonalData.For("menaces", Threats(), Admin)!;

        Assert.Contains("site-bob", view, StringComparison.Ordinal);
        Assert.Contains("site-alice", view, StringComparison.Ordinal);
        Assert.Contains("dossier exclu", view, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"proxy":["ancien"]}""")]
    [InlineData("""[{"name":"ancien"}]""")]
    [InlineData("illisible")]
    public void OldSnapshotsThatMixedAccountsAreHidden(string old)
    {
        Assert.Null(PersonalData.For("menaces", old, User));
        Assert.Equal(old, PersonalData.For("menaces", old, Admin));

        // L'ancienne liste des applications contenait les commandes de désinstallation de tous les comptes.
        Assert.Null(PersonalData.For("applications", old, Admin));
        Assert.Equal(old, PersonalData.For("materiel", old, User));
    }

    [Fact]
    public void ProgramsOfAnotherAccountAreNeverSentNorTheirCommand()
    {
        InstalledPrograms.Program Program(string name, string? sid) => new(
            name, "1.0", null, null, $@"C:\{name}\{name}.exe", 1024, new DateOnly(2025, 1, 10), true, $"cle-{name}",
            sid is null ? InstalledPrograms.Machine : InstalledPrograms.User, sid);

        var apps = AppUsageCollector.Installed([Program("Commun", null), Program("Alice", Alice), Program("Bob", Bob)], new Dictionary<string, DateTimeOffset>(), DateTimeOffset.UtcNow);
        var json = Json(PersonalSnapshot.Of(apps, a => a.UserSid, a => a.App));

        foreach (var caller in new[] { User, Admin })
        {
            var view = JsonDocument.Parse(PersonalData.For(PersonalData.Applications, json, caller)!).RootElement.EnumerateArray().ToList();
            Assert.Equal(["Commun", "Alice"], view.Select(a => a.GetProperty("name").GetString()));
            Assert.Equal(["machine", "utilisateur"], view.Select(a => a.GetProperty("origin").GetString()));
            Assert.All(view, a => Assert.False(a.TryGetProperty("uninstallCommand", out _)));
        }
    }

    [Fact]
    public void CorrectionsOfAnotherAccountLoseItsNameAndMessage()
    {
        ExecutionRecord Record(CallerIdentity by, ExecutionOrigin origin = ExecutionOrigin.Utilisateur) => new(
            Guid.NewGuid(), "ACT", null, origin, new Dictionary<string, string> { ["dossier"] = "documents" }, by,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, ExecutionState.Reussie, "{}", @"Déplacé vers D:\Bob", VerificationResult.NonApplicable, null);

        var bobs = Record(new CallerIdentity(Bob, @"PC\Bob"));
        var seen = PersonalData.For(bobs, User);
        Assert.Equal(PersonalData.OtherAccount, seen.ValidatedBy.UserName);
        Assert.Equal("", seen.ValidatedBy.UserSid);
        Assert.Null(seen.Message);
        Assert.Null(seen.Backup);
        Assert.Empty(seen.Parameters);

        Assert.Same(bobs, PersonalData.For(bobs, Admin));
        var own = Record(User);
        Assert.Same(own, PersonalData.For(own, User));
        var automatic = Record(CallerIdentity.Automatic, ExecutionOrigin.Automatique);
        Assert.Same(automatic, PersonalData.For(automatic, User));
    }

    [Theory]
    [InlineData(@"C:\Users\A\AppData\Roaming\outil.exe", @"C:\Users\A\AppData\Roaming\outil.exe")]
    [InlineData("powershell.exe", "powershell.exe")]
    [InlineData(@"C:\Outils\envoi.exe --motdepasse=secret", "envoi.exe")]
    [InlineData("envoi --motdepasse=secret", "envoi")]
    public void OnlyTheProgramIsRecorded(string command, string expected)
    {
        Assert.Equal(expected, ProgramPaths.Display(command));
        Assert.DoesNotContain("secret", ThreatCollector.Describe("Envoi", command, "raison"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheReasonNeverQuotesTheArguments()
    {
        var reason = ProgramPaths.SuspicionOf("powershell.exe", "-enc bW90ZGVwYXNzZQ== -token secret", _ => SignatureState.Valide);

        Assert.NotNull(reason);
        Assert.DoesNotContain("secret", reason, StringComparison.Ordinal);
        Assert.Null(ProgramPaths.SuspicionOf(@"C:\Program Files\App\app.exe", "-token secret", _ => SignatureState.Valide));
    }

    [Fact]
    public void ADamagedBrowserFileDoesNotStopTheOthers()
    {
        using var folder = new TestFolder();
        string[] damaged =
        [
            """{"extensions":{"settings":{"a":{"location":99999999999,"manifest":{"name":5}}}}}""",
            """{"extensions":{"settings":[1]}}""",
            """{"profile":{"content_settings":{"exceptions":{"notifications":{"x":1,"y":{"setting":1.5},"z":{"setting":99999999999}}}}}}""",
            "[]",
        ];
        foreach (var content in damaged)
        {
            var file = folder.File(content, "Preferences");
            Assert.NotNull(ThreatCollector.ReadJson(file));
            Assert.Empty(Browsers.SuspiciousExtensions(ThreatCollector.ReadJson(file)));
            Assert.Empty(Browsers.NotificationSites(ThreatCollector.ReadJson(file)));
        }
    }
}
