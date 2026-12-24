using System.ComponentModel;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using SoluPulse.Contracts;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Tests;

/// <summary>La page « Applications », sans écran, face à un faux service, un faux registre et un faux lanceur.</summary>
public sealed class AppsViewModelTests
{
    private static readonly string Notepad = $"\"{Path.Combine(Environment.SystemDirectory, "notepad.exe")}\" /x";

    private readonly FakeService _service = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeLauncher _launcher = new();
    private readonly List<string> _iconsRead = [];

    public AppsViewModelTests()
    {
        Add("lecteur", "Lecteur vidéo", "VideoLAN", 160, unused: true);
        Add("montage", "Atelier de montage", "Éditions Étoile", 4096, unused: true, lastUsed: DateTimeOffset.UtcNow.AddDays(-300));
        Add("notes", "Notes", "Petit éditeur", 40, unused: false, lastUsed: DateTimeOffset.UtcNow.AddDays(-3));
        Add("vieux", "Vieil outil", null, null, unused: false, command: "");
    }

    private void Add(string key, string name, string? publisher, double? size, bool unused, DateTimeOffset? lastUsed = null, string? command = null)
    {
        _registry.Set(key, new ProgramEntry(name, command ?? Notepad));
        _service.Apps.Add(new { name, publisher, sizeMb = size, unused, lastUsed, canUninstall = true, origin = "utilisateur", key });
    }

    private AppsViewModel Page() => new(_service, new AppsTools(_registry, _launcher, UninstallTests.Fast, (entry, key, size) =>
    {
        lock (_iconsRead)
        {
            _iconsRead.Add($"{key}:{size}");
        }

        return key == "vieux" ? null : new IconPixels(1, [0, 0, 0, 255]);
    }));

    private async Task<AppsViewModel> LoadedAsync()
    {
        var page = Page();
        await page.RefreshAsync();
        Assert.Null(page.Error);
        return page;
    }

    private static string[] Names(AppsViewModel page) => [.. page.Rows.Select(r => r.Name)];

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(done());
    }

    [Fact]
    public async Task TheThreeListsAreSortedByWhatTheyShow()
    {
        var page = await LoadedAsync();

        Assert.Equal(AppView.Unused, page.Filter?.View);
        Assert.Equal(["Atelier de montage", "Lecteur vidéo"], Names(page));
        Assert.Equal("2 applications n'ont pas servi depuis plus de six mois. Elles prennent environ 4,2 Go.", page.Summary);
        page.Filter = page.Filters[1];
        Assert.Equal(["Atelier de montage", "Lecteur vidéo", "Notes"], Names(page));
        page.Filter = page.Filters[2];
        Assert.Equal(["Atelier de montage", "Lecteur vidéo", "Notes", "Vieil outil"], Names(page));
        Assert.Equal([2, 3, 4], page.Filters.Select(f => f.Count));
    }

    [Fact]
    public async Task TheSearchIgnoresAccentsAndLeadsToTheFullList()
    {
        var page = await LoadedAsync();
        page.Search = "etoile";
        Assert.Equal(["Atelier de montage"], Names(page));
        Assert.False(page.CanSearchAll);

        page.Search = "NOTES";
        Assert.True(page.IsEmpty);
        Assert.True(page.CanSearchAll);
        page.SearchAllCommand.Execute(null);
        Assert.Equal(["Notes"], Names(page));
        Assert.False(page.CanSearchAll);

        page.Search = "rien de tel";
        Assert.Equal("Aucune application ne porte ce nom.", page.EmptyText);
    }

    [Fact]
    public async Task AnApplicationRemovedSinceTheServiceLookedIsNotListed()
    {
        _registry.Remove("lecteur");
        Assert.Equal(["Atelier de montage"], Names(await LoadedAsync()));
    }

    [Fact]
    public async Task AReadingWithoutChangeKeepsTheList()
    {
        var page = await LoadedAsync();
        var (rows, first) = (page.Rows, page.Rows[0]);
        page.AskUninstallCommand.Execute(first);
        await page.RefreshAsync();

        Assert.Same(rows, page.Rows); // La demande de confirmation et la place dans la liste ne sont pas perdues.
        Assert.True(first.IsConfirming);
    }

    [Fact]
    public async Task IconsAreReadOnceForEachSize()
    {
        var page = Page();
        page.SetIconSize(48);
        await page.RefreshAsync();
        page.Filter = page.Filters[2];
        await UntilAsync(() => page.Rows.All(r => r.IconRead));

        Assert.NotNull(page.Rows[0].Icon);
        Assert.True(page.Rows[^1].ShowInitial);
        Assert.Equal("V", page.Rows[^1].Initial);
        await page.RefreshAsync();
        Assert.Equal(4, _iconsRead.Count);
        page.SetIconSize(64);
        await UntilAsync(() => _iconsRead.Count == 8);
        Assert.All(_iconsRead.Skip(4), i => Assert.EndsWith(":64", i, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFirstClickAsksAndStartsNothing()
    {
        var page = await LoadedAsync();
        page.AskUninstallCommand.Execute(page.Rows[0]);

        Assert.Equal("Désinstaller « Atelier de montage » ?", page.Rows[0].Question);
        Assert.Contains("Éditions Étoile · 4 Go", page.Rows[0].Description, StringComparison.Ordinal);
        page.AskUninstallCommand.Execute(page.Rows[1]);
        Assert.False(page.Rows[0].IsActive); // Une seule question à la fois.
        page.CloseCommand.Execute(page.Rows[1]);
        Assert.False(page.Rows[1].IsActive);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AnUninstalledApplicationLeavesTheListByItself()
    {
        var page = await LoadedAsync();
        var (item, steps) = (page.Rows[0], new List<UninstallStage>());
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppItem.Stage))
            {
                steps.Add(item.Stage);
            }
        };
        page.AskUninstallCommand.Execute(item);
        var work = page.UninstallCommand.ExecuteAsync(item);
        await UntilAsync(() => item.Stage == UninstallStage.Open);
        Assert.StartsWith("Le désinstalleur est ouvert, suivez ses étapes.", item.Message, StringComparison.Ordinal);
        await page.UninstallCommand.ExecuteAsync(item); // Double clic : rien de plus.
        _registry.Remove("montage");
        await work;

        Assert.Equal([UninstallStage.Confirm, UninstallStage.Starting, UninstallStage.Open, UninstallStage.Removed], steps);
        Assert.Equal(["Lecteur vidéo"], Names(page));
        Assert.Equal([1, 2, 3], page.Filters.Select(f => f.Count));
        Assert.Single(_launcher.Started);
        Assert.Equal(1, _service.Refreshes);
    }

    [Fact]
    public async Task ASilentServiceDoesNotBringTheApplicationBack()
    {
        var page = await LoadedAsync();
        _service.RefreshFails = true;
        _registry.Remove("montage");
        await page.UninstallCommand.ExecuteAsync(page.Rows[0]);

        Assert.Equal(["Lecteur vidéo"], Names(page));
        Assert.Null(page.Error);
    }

    [Fact]
    public async Task AnApplicationStillInstalledSaysSoThenLeavesIfWindowsRemovesIt()
    {
        var page = await LoadedAsync();
        var item = page.Rows[0];
        _launcher.Run = new FakeRun { Running = false, HasChildren = true };
        var work = page.UninstallCommand.ExecuteAsync(item);
        await UntilAsync(() => item.Stage == UninstallStage.Kept);

        Assert.Contains("toujours installée", item.Message, StringComparison.Ordinal);
        Assert.True(item.CanRetry && item.CanOpenWindows);
        var windows = page.OpenInWindowsCommand.ExecuteAsync(item);
        Assert.Equal(1, _launcher.WindowsOpened);
        Assert.Equal(UninstallStage.Kept, item.Stage);
        _registry.Remove("montage");
        await Task.WhenAll(work, windows);
        Assert.DoesNotContain(item, page.Rows);
    }

    [Fact]
    public async Task ARefusalIsShownOnTheLineAndCanBeRetried()
    {
        var page = await LoadedAsync();
        var item = page.Rows[0];
        _launcher.Failure = new Win32Exception(1223);
        var first = page.UninstallCommand.ExecuteAsync(item);
        await UntilAsync(() => item.Stage == UninstallStage.Kept);
        Assert.Contains("refusé", item.Message, StringComparison.Ordinal);
        Assert.Same(Palette.InformationBrush, item.MessageBrush);
        Assert.Null(page.Error);

        _launcher.Failure = null;
        var second = page.UninstallCommand.ExecuteAsync(item);
        await UntilAsync(() => item.Stage == UninstallStage.Open);
        await first; // La surveillance de la première tentative s'est arrêtée.
        page.CheckNowCommand.Execute(item);
        await UntilAsync(() => item.Stage == UninstallStage.Kept);
        page.CloseCommand.Execute(item);
        await second;
        Assert.False(item.IsActive);
        Assert.Contains(item, page.Rows);
    }

    [Fact]
    public async Task WithoutACommandTheButtonOpensTheWindowsSettings()
    {
        var page = await LoadedAsync();
        page.Filter = page.Filters[2];
        var item = page.Rows.Single(r => r.Name == "Vieil outil");
        Assert.True(item.ShowInWindows);
        Assert.False(item.ShowUninstall);

        var work = page.OpenInWindowsCommand.ExecuteAsync(item);
        Assert.Equal(1, _launcher.WindowsOpened);
        Assert.Contains("n'indique pas comment", item.Message, StringComparison.Ordinal);
        _registry.Remove("vieux");
        await work;
        Assert.DoesNotContain(item, page.Rows);
        Assert.Empty(_launcher.Started);
    }

    [Theory]
    [InlineData(null, true, "Jamais lancée")]
    [InlineData(null, false, "Aucun lancement connu")]
    [InlineData(0, false, "Utilisée aujourd'hui")]
    [InlineData(1, false, "Utilisée hier")]
    [InlineData(20, false, "Utilisée il y a 20 jours")]
    [InlineData(240, true, "Utilisée il y a 8 mois")]
    [InlineData(800, true, "Utilisée il y a 2 ans")]
    public void TheLastUseIsSaidSimply(int? days, bool unused, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(expected, AppItem.DescribeUsage(days is { } d ? now.AddDays(-d) : null, unused, now));
    }

    [Fact]
    public async Task EveryMessageOfTheLineHasItsEnglishText()
    {
        Loc.Load();
        var page = await LoadedAsync();
        var item = page.Rows[0];
        foreach (var stage in System.Enum.GetValues<UninstallStage>())
        {
            item.Enter(stage);
            foreach (var text in new[] { stage == UninstallStage.Kept ? "" : item.Message ?? "", item.Question, item.Consequence, item.UninstallName, item.InWindowsName, item.Usage, item.Size, page.Summary }.Where(t => t.Length > 0))
            {
                Assert.True(Loc.TryTranslate(text, out _), text);
            }
        }
    }

    private sealed class FakeService : AgentService.AgentServiceClient
    {
        public List<object> Apps { get; } = [];

        public int Refreshes { get; private set; }

        public bool RefreshFails { get; set; }

        public override AsyncUnaryCall<InventoryReply> GetInventoryAsync(Empty request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            Reply(Task.FromResult(new InventoryReply { Items = { new InventoryItem { Kind = "applications", Json = JsonSerializer.Serialize(Apps) } } }));

        public override AsyncUnaryCall<Empty> RefreshApplicationsAsync(Empty request, Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Refreshes++;
            return Reply(RefreshFails ? Task.FromException<Empty>(new RpcException(new Status(StatusCode.Unavailable, ""))) : Task.FromResult(new Empty()));
        }

        private static AsyncUnaryCall<T> Reply<T>(Task<T> answer) => new(answer, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
    }
}
