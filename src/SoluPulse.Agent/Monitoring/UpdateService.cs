using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Core.Updates;
using SoluPulse.Platform.Windows;
using SoluPulse.Platform.Windows.Interop;

namespace SoluPulse.Agent.Monitoring;

/// <param name="Checked">Les versions publiées ont pu être consultées depuis le démarrage du service.</param>
public sealed record UpdateState(ReleaseInfo? Available, string ListsDescription, string? LastError, bool Checked = false);

/// <param name="Folder">Dossier protégé du service : listes reçues, et sous-dossier des installeurs.</param>
/// <param name="PublicKeyPem">Clé qui vérifie les listes et la fiche de chaque version.</param>
public sealed record UpdateOptions(string Folder, string PublicKeyPem)
{
    public static UpdateOptions Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoluPulse"), ThreatLists.PublicKeyPem);
}

/// <summary>
/// Une fois par jour : nouvelle version de SoluPulse sur GitHub, et nouvelles listes de détection signées.
/// Seules des pages publiques de GitHub sont lues, et l'utilisateur peut couper cette vérification.
/// SoluPulse n'installe lui-même qu'un installeur décrit par une fiche signée hors ligne et signé par
/// l'éditeur attendu ; sinon l'utilisateur est seulement prévenu.
/// </summary>
public sealed class UpdateService(
    IHttpClientFactory httpFactory,
    IAuditLog audit,
    SettingsService settings,
    UpdateOptions options,
    TimeProvider time,
    ILogger<UpdateService> logger) : BackgroundService
{
    public const string Repository = "Nissi-Deh/SoluPulse";

    /// <summary>Éditeur exigé dans la signature de l'installeur pour l'installer sans intervention.</summary>
    public const string TrustedPublisher = "SignPath Foundation";

    private static readonly Uri ListsUrl = new($"https://raw.githubusercontent.com/{Repository}/main/data/{ThreatLists.FileName}");
    private static readonly Uri ReleasesUrl = new($"https://api.github.com/repos/{Repository}/releases?per_page=10");

    /// <summary>Taille maximale acceptée pour les listes et la page des versions.</summary>
    private const int MaxTextBytes = 4 * 1024 * 1024;

    /// <summary>Le téléchargement s'arrête si rien n'arrive pendant ce temps, quelle que soit sa durée totale.</summary>
    private static readonly TimeSpan DownloadIdle = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _installing = new(1, 1);

    private string InstallerFolder => Path.Combine(options.Folder, "maj");

    private UpdateState _state = new(null, Describe(ThreatLists.Current), null);

    public UpdateState State => Volatile.Read(ref _state);

    public static Version Current => typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LoadCachedLists();
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(15), time, stoppingToken).ConfigureAwait(false);

            // Laissé par une installation terminée : l'installeur a servi, Windows en garde sa propre copie.
            await _installing.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                CleanInstallers();
            }
            finally
            {
                _installing.Release();
            }

            using var timer = new PeriodicTimer(TimeSpan.FromHours(24), time);
            do
            {
                if ((await settings.GetAsync(stoppingToken).ConfigureAwait(false)).AutomaticUpdateChecks)
                {
                    await CheckSafelyAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du service.
        }
    }

    /// <summary>Une réponse inattendue de GitHub ne doit pas arrêter les vérifications des jours suivants.</summary>
    private async Task CheckSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            await CheckAsync(stoppingToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Tâche de fond : l'erreur est inscrite au journal technique et la vérification reprend demain.
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Vérification des mises à jour en échec.");
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        string? error = null;
        try
        {
            await UpdateListsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            error = "listes de détection injoignables";
            logger.LogInformation("Listes de détection injoignables : {Message}", ex.Message);
        }

        ReleaseInfo? release = null;
        var consulted = false;
        try
        {
            release = await LatestReleaseAsync(cancellationToken).ConfigureAwait(false);
            consulted = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            error = "GitHub injoignable (réseau bloqué ?)";
            logger.LogInformation("Vérification des mises à jour impossible : {Message}", ex.Message);
        }

        Volatile.Write(ref _state, new UpdateState(release is { } r && r.Version > Current ? r : null, Describe(ThreatLists.Current), error, consulted || State.Checked));
    }

    /// <summary>Télécharge l'installeur, le vérifie, puis lance l'installation. Le moindre doute la refuse.</summary>
    public async Task<(bool Started, string Message)> InstallAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (State.Available is not { } release)
        {
            return (false, "Aucune nouvelle version à installer.");
        }

        if (!await _installing.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return (false, "Une installation est déjà en cours.");
        }

        try
        {
            CleanInstallers();
            var path = Path.Combine(InstallerFolder, ReleaseManifest.FileName(release.Version));
            var refusal = await FetchAsync(release, path, cancellationToken).ConfigureAwait(false) ?? CheckSignature(path, release);
            if (refusal is not null)
            {
                CleanInstallers();
                await AuditAsync(caller, release, "Refusée", refusal).ConfigureAwait(false);
                return (false, $"{refusal} SoluPulse ne l'installe pas lui-même : téléchargez la version {release.Version} depuis sa page.");
            }

            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                ArgumentList = { "/i", path, "/qn", "/norestart" },
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
            await AuditAsync(caller, release, "Lancée", path).ConfigureAwait(false);
            return (true, $"Installation de la version {release.Version} lancée : SoluPulse redémarre dans une minute.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException or CryptographicException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "Installation de la version {Version} impossible.", release.Version);
            CleanInstallers();
            await AuditAsync(caller, release, "Échec", "téléchargement ou lancement impossible").ConfigureAwait(false);
            return (false, "L'installation n'a pas pu être lancée. Vérifiez la connexion, puis réessayez.");
        }
        finally
        {
            _installing.Release();
        }
    }

    public override void Dispose()
    {
        _installing.Dispose();
        base.Dispose();
    }

    /// <summary>Télécharge la fiche signée, puis l'installeur qu'elle décrit. Renvoie la raison d'un refus.</summary>
    private async Task<string?> FetchAsync(ReleaseInfo release, string path, CancellationToken cancellationToken)
    {
        if (!release.CanInstall)
        {
            return "La fiche signée de cette version n'est pas publiée.";
        }

        if (!new[] { release.MsiUrl, release.ManifestUrl, release.SignatureUrl }.All(u => ReleaseFeed.IsOfficialDownload(u, Repository)))
        {
            return "L'adresse de téléchargement n'est pas celle de SoluPulse.";
        }

        using var http = Client();
        http.MaxResponseContentBufferSize = ReleaseManifest.MaxManifestBytes;
        var content = await http.GetByteArrayAsync(new Uri(release.ManifestUrl!), cancellationToken).ConfigureAwait(false);
        var signature = await http.GetStringAsync(new Uri(release.SignatureUrl!), cancellationToken).ConfigureAwait(false);
        if (!ThreatLists.Verify(content, signature, options.PublicKeyPem) || ReleaseManifest.Read(content, release.Version) is not { } manifest)
        {
            return "La fiche de cette version n'est pas valide.";
        }

        Directory.CreateDirectory(InstallerFolder);
        await using var source = await http.GetStreamAsync(new Uri(release.MsiUrl!), cancellationToken).ConfigureAwait(false);
        await using var target = File.Create(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(DownloadIdle);
        while ((read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false)) > 0)
        {
            idle.CancelAfter(DownloadIdle);
            total += read;
            if (total > manifest.Size)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return total == manifest.Size && Convert.ToHexStringLower(hash.GetHashAndReset()) == manifest.Sha256
            ? null
            : "L'installeur téléchargé ne correspond pas à la fiche de cette version.";
    }

    private static string? CheckSignature(string path, ReleaseInfo release) => Authenticode.Check(path, online: true) switch
    {
        SignatureState.Valide when Authenticode.IsSignedBy(path, TrustedPublisher) => null,
        SignatureState.RevocationInconnue => "Impossible de vérifier que le certificat de l'installeur est toujours valable.",
        _ => $"L'installeur de la version {release.Version} n'est pas signé par {TrustedPublisher}.",
    };

    private void CleanInstallers()
    {
        try
        {
            if (Directory.Exists(InstallerFolder))
            {
                Directory.Delete(InstallerFolder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("Ancien installeur encore utilisé : {Message}", ex.Message);
        }
    }

    private async Task<ReleaseInfo?> LatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var http = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ReleaseFeed.Pick(document.RootElement);
    }

    private async Task UpdateListsAsync(CancellationToken cancellationToken)
    {
        using var http = Client();
        var content = await http.GetByteArrayAsync(ListsUrl, cancellationToken).ConfigureAwait(false);
        var signature = await http.GetStringAsync(new Uri(ListsUrl + ".sig"), cancellationToken).ConfigureAwait(false);
        if (ThreatLists.TryApply(content, signature, options.PublicKeyPem, out var reason))
        {
            Directory.CreateDirectory(options.Folder);
            await File.WriteAllBytesAsync(Path.Combine(options.Folder, ThreatLists.FileName), content, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(options.Folder, ThreatLists.SignatureName), signature, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Nouvelles listes de détection : {Reason}.", reason);
        }
        else
        {
            logger.LogInformation("Listes de détection inchangées : {Reason}.", reason);
        }
    }

    /// <summary>Au démarrage : la dernière liste reçue, de nouveau vérifiée.</summary>
    private void LoadCachedLists()
    {
        var file = Path.Combine(options.Folder, ThreatLists.FileName);
        var signature = Path.Combine(options.Folder, ThreatLists.SignatureName);
        try
        {
            if (File.Exists(file) && File.Exists(signature)
                && !ThreatLists.TryApply(File.ReadAllBytes(file), File.ReadAllText(signature), options.PublicKeyPem, out var reason))
            {
                logger.LogInformation("Liste de détection en cache ignorée : {Reason}.", reason);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        {
            logger.LogWarning(ex, "Liste de détection en cache illisible.");
        }

        Volatile.Write(ref _state, State with { ListsDescription = Describe(ThreatLists.Current) });
    }

    private HttpClient Client()
    {
        var http = httpFactory.CreateClient("mises-a-jour");
        http.Timeout = TimeSpan.FromSeconds(60);
        http.MaxResponseContentBufferSize = MaxTextBytes;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SoluPulse/{Current.ToString(3)}");
        return http;
    }

    private Task AuditAsync(CallerIdentity caller, ReleaseInfo release, string result, string details)
    {
        var now = time.GetUtcNow();
        return audit.AppendAsync(new AuditEntry(now, "Mise à jour de SoluPulse", null, null, null, "Utilisateur", caller.UserName, now, result, $"{release.Version} : {details}"), CancellationToken.None);
    }

    private static string Describe(ThreatListData lists) =>
        $"Listes de détection : version {lists.Version} du {lists.Date.ToString("d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("fr-FR"))}.";
}
