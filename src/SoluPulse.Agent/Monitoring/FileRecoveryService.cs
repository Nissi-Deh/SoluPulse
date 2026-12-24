using System.Diagnostics.CodeAnalysis;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using SoluPulse.Contracts;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows;
using SoluPulse.Platform.Windows.Recovery;
using DeletedFile = SoluPulse.Platform.Windows.Recovery.DeletedFile;
using RecoveryChance = SoluPulse.Platform.Windows.Recovery.RecoveryChance;

namespace SoluPulse.Agent.Monitoring;

/// <summary>La recherche demandée n'existe pas, n'existe plus, ou appartient à un autre compte : la réponse est la même.</summary>
internal sealed class RecoveryNotFoundException() : Exception("Cette recherche n'est plus disponible. Relancez-la.");

/// <summary>Un seul fichier est en cause : la copie des autres peut continuer.</summary>
internal sealed class RecoveryContentException(string message) : Exception(message);

/// <summary>
/// Fichiers supprimés : une seule recherche à la fois, dont les résultats n'appartiennent qu'au compte qui l'a
/// lancée. Le support est seulement lu et le service n'écrit aucun fichier. Les noms trouvés restent en mémoire :
/// ils n'apparaissent ni dans le journal d'audit, ni dans les journaux techniques.
/// </summary>
internal sealed class FileRecoveryService(
    IAuditLog audit,
    IRecoveryPlatform platform,
    RecoveryScanners scanners,
    DiskActivity activity,
    TimeProvider time,
    ILogger<FileRecoveryService> logger) : BackgroundService
{
    public const int MaxFiles = 200_000;
    public const int ChunkSize = 256 * 1024;

    /// <summary>
    /// Résultats oubliés après autant de minutes sans demande, comptées par la minuterie et non par l'horloge : le temps
    /// passé en veille ne compte pas, et un changement d'heure n'efface rien.
    /// </summary>
    public const int ExpiryMinutes = 30;

    private const int MaxPage = 500;
    private const int MaxReaders = 4;
    private const string AuditScan = "Recherche de fichiers supprimés";
    private const string AuditRecovery = "Récupération de fichiers supprimés";
    private const string RepairRunning = "Une réparation est en cours sur un disque branché. Attendez sa fin, puis réessayez.";
    private const string Copying = "Des fichiers sont en cours de copie. Attendez la fin, puis relancez la recherche.";
    private const string Replaced = "Un autre support a pris la place de celui qui était affiché. Actualisez la page, puis choisissez le support.";

    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private Session? _session;

    /// <summary>Vrai tant qu'une recherche utilise le support, même si ses résultats ont déjà été oubliés.</summary>
    private bool _scanning;
    private bool _stopped;

    /// <summary>Mémoire donnée aux résultats, en octets.</summary>
    internal long MemoryLimit { get; init; } = 192L * 1024 * 1024;

    internal int FileLimit { get; init; } = MaxFiles;

    /// <summary>
    /// Une copie est terminée après ce temps sans lecture. D'ici là, le support reste réservé : une réparation entre deux
    /// fichiers écraserait les suivants. Une clé lente peut demander plusieurs secondes pour finir d'écrire un gros fichier.
    /// </summary>
    internal TimeSpan BatchPause { get; init; } = TimeSpan.FromSeconds(30);

    public RecoveryVolumeList Volumes()
    {
        var reply = new RecoveryVolumeList();
        reply.Volumes.AddRange(platform.List().Select(v => new RecoveryVolume
        {
            Letter = v.Letter,
            Label = v.Label,
            FileSystem = v.FileSystem,
            Size = v.Size,
            Disk = v.Disk,
            External = v.External,
            Ssd = v.Ssd,
            System = v.System,
            Locked = v.Locked,
            Fingerprint = v.Fingerprint,
        }));
        return reply;
    }

    public async Task<RecoveryScanInfo> StartAsync(RecoveryScanRequest request, CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (!ExternalDisks.IsDriveLetter(request.Letter))
        {
            throw new ArgumentException("Choisissez un support avec une lettre.");
        }

        if (request.Deep && scanners.Content is null)
        {
            throw new InvalidOperationException("La recherche approfondie n'est pas disponible dans cette version.");
        }

        var session = new Session(caller, request);
        Session? previous;
        lock (_gate)
        {
            if (_stopped)
            {
                throw new InvalidOperationException("Le service SoluPulse s'arrête.");
            }

            previous = _session;
            if (_scanning)
            {
                throw new InvalidOperationException(previous is null || previous.Owner == caller.UserSid
                    ? "Une recherche est déjà en cours."
                    : "Une recherche lancée depuis un autre compte est en cours. Attendez sa fin, puis réessayez.");
            }

            // Entre deux fichiers, seul le compte qui copie peut abandonner sa copie.
            if (previous is { Readers: > 0 } || (previous is { Reserved: true } && previous.Owner != caller.UserSid))
            {
                throw new InvalidOperationException(Copying);
            }

            if (!activity.TryBeginRecovery())
            {
                throw new InvalidOperationException(RepairRunning);
            }

            _scanning = true;
            _session = session;
        }

        IVolumeSource? source = null;
        try
        {
            RecoverableVolume volume;
            (volume, source, session.Identity) = await Task.Run(() => OpenChecked(request), cancellationToken).ConfigureAwait(false);
            session.Ssd = volume.Ssd;
            session.Readable = volume.FileSystem.Length > 0;
            session.AuditLabel = $"{volume.Letter} {volume.Disk}";
            await AppendAsync(AuditScan, caller.UserName, "Lancé", $"{(request.Deep ? "Approfondie" : "Rapide")} · {session.AuditLabel}", cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Pas de trace au journal, pas de recherche : la place est rendue et les résultats précédents reviennent.
            source?.Dispose();
            lock (_gate)
            {
                _scanning = false;
                if (_session == session)
                {
                    _session = previous;
                }
            }

            activity.EndRecovery();
            session.Finish(RecoveryScanState.Echouee, "");
            throw;
        }

        if (previous is not null)
        {
            lock (_gate)
            {
                previous.Pause?.Dispose();
                Release(previous);
            }

            await FinishBatchAsync(previous).ConfigureAwait(false);
            previous.Forget();
        }

        _ = Task.Factory.StartNew(() => Run(session, source), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return session.ToInfo();
    }

    /// <param name="id">Vide : la recherche de ce compte, pour une application rouverte entre-temps.</param>
    public RecoveryScanInfo Get(string id, CallerIdentity caller) => Require(id, caller).ToInfo();

    public DeletedFileList Files(DeletedFilesRequest request, CallerIdentity caller)
    {
        if (request.Category.Length > 0 && !RecoveryText.IsCategory(request.Category))
        {
            throw new ArgumentException("Catégorie inconnue.");
        }

        if (request.Search.Length > 200)
        {
            throw new ArgumentException("Texte recherché trop long.");
        }

        var session = Require(request.Id, caller);
        var search = request.Search.Trim();
        var offset = Math.Max(0, request.Offset);
        var limit = request.Limit <= 0 ? MaxPage : Math.Min(request.Limit, MaxPage);
        var reply = new DeletedFileList();
        var files = session.Files;
        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            if ((!request.IncludeLost && file.Chance == RecoveryChance.Perdu)
                || (request.Category.Length > 0 && RecoveryText.Category(file.Name) != request.Category)
                || (search.Length > 0 && !file.Name.Contains(search, StringComparison.OrdinalIgnoreCase) && !file.Folder.Contains(search, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (reply.Total++ >= offset && reply.Files.Count < limit)
            {
                reply.Files.Add(ToInfo(i, file));
            }
        }

        return reply;
    }

    /// <summary>Envoie le contenu d'un fichier. Une erreur interrompt l'envoi : l'application ne doit pas garder un fichier incomplet.</summary>
    public async Task ReadAsync(DeletedFileRequest request, CallerIdentity caller, Func<DeletedFileChunk, Task> write, CancellationToken cancellationToken)
    {
        var session = Require(request.Id, caller);
        var files = session.Files;
        if (request.Index < 0 || request.Index >= files.Length)
        {
            throw new ArgumentException("Fichier inconnu.");
        }

        var file = files[request.Index];
        if (!DeletedFileStream.HasContent(file))
        {
            throw new RecoveryContentException("Le contenu de ce fichier n'est plus récupérable.");
        }

        CancellationTokenSource linked;
        lock (_gate)
        {
            if (_session != session)
            {
                throw new RecoveryNotFoundException();
            }

            if (session.Readers >= MaxReaders)
            {
                throw new InvalidOperationException("Trop de fichiers sont demandés à la fois.");
            }

            if (!session.Reserved && !(session.Reserved = activity.TryBeginRecovery()))
            {
                throw new InvalidOperationException(RepairRunning);
            }

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Cancellation.Token);
            session.Readers++;
        }

        try
        {
            using (linked)
            {
                await BeginBatchAsync(session, linked.Token).ConfigureAwait(false);
                await SendAsync(session, file, write, linked.Token).ConfigureAwait(false);
            }

            Interlocked.Increment(ref session.Recovered);
        }
        finally
        {
            lock (_gate)
            {
                session.IdleMinutes = 0;
                if (--session.Readers == 0)
                {
                    if (_session == session && session.BatchOpen)
                    {
                        session.Pause ??= time.CreateTimer(_ => _ = EndBatchAsync(session), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        session.Pause.Change(BatchPause, Timeout.InfiniteTimeSpan);
                    }
                    else
                    {
                        Release(session);
                    }
                }
            }
        }
    }

    /// <summary>Arrête la recherche et oublie ses résultats ; sans effet si elle n'existe plus.</summary>
    public async Task CloseAsync(string id, CallerIdentity caller)
    {
        Session session;
        try
        {
            session = Require(id, caller);
        }
        catch (RecoveryNotFoundException)
        {
            return;
        }

        await ForgetAsync(session).ConfigureAwait(false);
    }

    /// <summary>
    /// Appelée chaque minute. Oublie ce que plus personne ne demande, même une recherche en cours : l'application demande
    /// l'avancement chaque seconde, fenêtre fermée comprise, donc sans demande elle s'est arrêtée brusquement.
    /// </summary>
    internal async Task SweepAsync()
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
            if (session is null || session.Readers > 0)
            {
                return;
            }

            if (++session.IdleMinutes <= ExpiryMinutes)
            {
                return;
            }
        }

        await ForgetAsync(session).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _batchGate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepEvery, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await SweepAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Le service s'arrête.
        }

        Session? session;
        lock (_gate)
        {
            _stopped = true;
            session = _session;
        }

        if (session is not null)
        {
            await ForgetAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ouvre d'abord, compare ensuite : un support échangé entre les deux ne serait plus celui du handle ouvert, dont
    /// les lectures échoueraient.
    /// </summary>
    private (RecoverableVolume Volume, IVolumeSource Source, string Identity) OpenChecked(RecoveryScanRequest request)
    {
        var opened = Open(request.Letter);
        try
        {
            var volume = platform.Find(request.Letter) ?? throw new ArgumentException("Ce support n'est plus branché.");
            if (volume.Fingerprint != request.Fingerprint)
            {
                throw new ArgumentException(Replaced);
            }

            return volume.Locked
                ? throw new InvalidOperationException("Ce support est verrouillé par BitLocker. Déverrouillez-le dans l'Explorateur, puis réessayez.")
                : (volume, opened.Source, opened.Identity);
        }
        catch
        {
            opened.Source.Dispose();
            throw;
        }
    }

    private OpenedVolume Open(string letter)
    {
        try
        {
            return platform.Open(letter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VolumeRemovedException)
        {
            throw new InvalidOperationException("Ce support ne peut pas être lu. Vérifiez qu'il est bien branché, puis réessayez.", ex);
        }
    }

    private void Run(Session session, IVolumeSource source)
    {
        var state = RecoveryScanState.Echouee;
        var message = "";
        try
        {
            using (source)
            {
                var token = session.Cancellation.Token;
                token.ThrowIfCancellationRequested();
                var scanner = !session.Deep ? scanners.FileSystems.FirstOrDefault(s => s.Recognizes(source, token))
                    : session.Readable ? scanners.Content
                    : scanners.UnreadableContent ?? scanners.Content;
                if (scanner is null)
                {
                    message = "Le contenu de ce support n'est pas reconnu : il a peut-être été formaté ou abîmé. Essayez la recherche approfondie.";
                }
                else
                {
                    scanner.Scan(source, file => Keep(session, source, file, ref message), session, token);
                    token.ThrowIfCancellationRequested();
                    session.LowerShared();
                    state = RecoveryScanState.Terminee;
                }
            }
        }
        catch (OperationCanceledException)
        {
            state = RecoveryScanState.Annulee;
            message = "Recherche arrêtée avant la fin.";
        }
        catch (VolumeRemovedException)
        {
            message = "Le support a été débranché pendant la recherche.";
        }
#pragma warning disable CA1031 // Tâche de fond : une erreur non prévue laisserait la recherche « en cours » et le support bloqué.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Le message de l'erreur n'est pas écrit : il pourrait citer un nom de fichier lu sur le support.
            logger.LogWarning("Recherche de fichiers supprimés en échec : {Error}{NewLine}{Stack}", ex.GetType().FullName, Environment.NewLine, ex.StackTrace);
            state = RecoveryScanState.Echouee;
            message = ex is IOException
                ? "Le support n'a pas pu être lu jusqu'au bout. Il est peut-être abîmé : essayez la recherche approfondie."
                : "La recherche n'a pas pu aller au bout. Essayez la recherche approfondie.";
        }

        activity.EndRecovery();
        lock (_gate)
        {
            _scanning = false;
            session.IdleMinutes = 0;
        }

        session.Finish(state, message);
    }

    /// <returns><c>false</c> pour arrêter la recherche : la limite est atteinte.</returns>
    private bool Keep(Session session, IVolumeSource source, DeletedFile file, ref string message)
    {
        session.Cancellation.Token.ThrowIfCancellationRequested();
        if (file.Size < 0)
        {
            return true;
        }

        var lost = !DeletedFileStream.HasContent(file)
            || (session.Ssd && file.Chance != RecoveryChance.Perdu && DeletedFileStream.LooksErased(source, file));
        var kept = file with
        {
            Name = RecoveryText.CleanName(file.Name),
            Folder = session.Share(RecoveryText.CleanFolder(session.Letter, file.Folder)),
            Chance = lost ? RecoveryChance.Perdu : file.Chance,
        };
        if (!session.TryAdd(kept, MemoryLimit))
        {
            message = $"Recherche arrêtée après {session.Files.Length:N0} fichiers : il y en a trop pour les montrer tous.";
            return false;
        }

        if (session.Files.Length < FileLimit)
        {
            return true;
        }

        message = $"Limite de {FileLimit:N0} fichiers atteinte : les suivants ne sont pas montrés.";
        return false;
    }

    private async Task SendAsync(Session session, DeletedFile file, Func<DeletedFileChunk, Task> write, CancellationToken cancellationToken)
    {
        var opened = await Task.Run(() => Open(session.Letter), cancellationToken).ConfigureAwait(false);
        using var source = opened.Source;
        if (!await Task.Run(() => IsSameSupport(session, opened), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(Replaced);
        }

        if (await Task.Run(() => DeletedFileStream.IsOverwritten(source, file, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            throw new RecoveryContentException("Un autre fichier a pris la place de celui-ci depuis la recherche. Il n'est plus récupérable.");
        }

        await using var content = new DeletedFileStream(source, file, cancellationToken);

        // Réutilisé d'un morceau à l'autre : gRPC a fini de le copier quand l'écriture se termine.
        var buffer = new byte[(int)Math.Min(ChunkSize, file.Size)];
        for (var remaining = file.Size; remaining > 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await Task.Run(() => content.Read(buffer, 0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new RecoveryContentException("Le contenu de ce fichier s'arrête trop tôt.");
            }

            await write(new DeletedFileChunk { Data = UnsafeByteOperations.UnsafeWrap(buffer.AsMemory(0, count)), Damaged = content.TakeDamaged() }).ConfigureAwait(false);
            remaining -= count;
        }
    }

    /// <summary>Premier secteur illisible : le support est reconnu par Windows (disque, numéro de série, volume), plus lentement.</summary>
    private bool IsSameSupport(Session session, OpenedVolume opened) =>
        opened.Identity.Length > 0 && session.Identity.Length > 0
            ? opened.Identity == session.Identity
            : platform.Find(session.Letter)?.Fingerprint == session.Fingerprint;

    /// <summary>Une entrée au journal avant le premier fichier d'une copie, une autre à la fin avec leur nombre : pas une par fichier.</summary>
    private async Task BeginBatchAsync(Session session, CancellationToken cancellationToken)
    {
        await _batchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!session.BatchOpen)
            {
                await AppendAsync(AuditRecovery, session.User, "Commencé", session.AuditLabel, cancellationToken).ConfigureAwait(false);
                session.BatchOpen = true;
            }
        }
        finally
        {
            _batchGate.Release();
        }
    }

    private async Task EndBatchAsync(Session session)
    {
        lock (_gate)
        {
            if (session.Readers > 0)
            {
                return;
            }

            Release(session);
        }

        await FinishBatchAsync(session).ConfigureAwait(false);
    }

    /// <summary>Rend le support à une réparation. Appelé sous le verrou du service.</summary>
    private void Release(Session session)
    {
        if (session.Reserved)
        {
            session.Reserved = false;
            activity.EndRecovery();
        }
    }

    private async Task FinishBatchAsync(Session session)
    {
        await _batchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                // Une lecture vient de reprendre : la copie continue.
                if (!session.BatchOpen || (session.Readers > 0 && _session == session))
                {
                    return;
                }
            }

            var count = Interlocked.Exchange(ref session.Recovered, 0);
            session.BatchOpen = false;
            await AppendAsync(AuditRecovery, session.User, "Terminé", $"{count} fichier(s) · {session.AuditLabel}", CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // L'entrée « Commencé » existe déjà : un journal indisponible ne doit pas garder les résultats en mémoire.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Fin d'une récupération non inscrite au journal d'audit.");
        }
        finally
        {
            _batchGate.Release();
        }
    }

    private Task AppendAsync(string kind, string user, string result, string details, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return audit.AppendAsync(new AuditEntry(now, kind, null, null, null, "Utilisateur", user, now, result, details), cancellationToken);
    }

    private async Task ForgetAsync(Session session)
    {
        lock (_gate)
        {
            if (_session == session)
            {
                _session = null;
            }

            session.Pause?.Dispose();
            if (session.Readers == 0)
            {
                Release(session); // Sinon, la dernière lecture s'en charge en s'arrêtant.
            }
        }

        await session.Cancellation.CancelAsync().ConfigureAwait(false);

        // La recherche rend le support entre deux lectures ; un disque abîmé peut demander quelques secondes.
        await Task.WhenAny(session.Finished, Task.Delay(StopWait)).ConfigureAwait(false);
        await FinishBatchAsync(session).ConfigureAwait(false);
        session.Forget();
    }

    private Session Require(string id, CallerIdentity caller)
    {
        lock (_gate)
        {
            if (_session is not { } session || session.Owner != caller.UserSid || (id.Length > 0 && id != session.Id))
            {
                throw new RecoveryNotFoundException();
            }

            session.IdleMinutes = 0;
            return session;
        }
    }

    private static DeletedFileInfo ToInfo(int index, DeletedFile file) => new()
    {
        Index = index,
        Name = file.Name,
        Folder = file.Folder,
        Size = (ulong)file.Size,
        ModifiedAt = file.ModifiedAt is { } date ? Timestamp.FromDateTimeOffset(date) : null,
        Category = RecoveryText.Category(file.Name),
        Chance = file.Chance switch
        {
            RecoveryChance.Bonne => Contracts.RecoveryChance.Bonne,
            RecoveryChance.Partielle => Contracts.RecoveryChance.Partielle,
            _ => Contracts.RecoveryChance.Perdu,
        },
    };

    /// <summary>
    /// Une recherche et ses résultats. Un seul fil ajoute des fichiers ; les autres lisent sans attendre la partie
    /// déjà remplie, qui ne change plus.
    /// </summary>
    [SuppressMessage("Design", "CA1001", Justification = "La source d'annulation n'a ni minuterie ni handle ; une copie peut encore s'en servir à la fermeture. La minuterie est rendue avec les résultats.")]
    private sealed class Session(CallerIdentity caller, RecoveryScanRequest request) : IProgress<double>
    {
        private readonly Lock _lock = new();
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
        private DeletedFile[] _files = [];
        private int _count;
        private long _memory;
        private double _progress;
        private RecoveryScanState _state = RecoveryScanState.EnCours;
        private string _message = "";
        private bool _mayExist;

        public string Id { get; } = Guid.NewGuid().ToString("N");

        public string Owner { get; } = caller.UserSid;

        public string User { get; } = caller.UserName;

        public string Letter { get; } = request.Letter;

        public string Fingerprint { get; } = request.Fingerprint;

        public bool Deep { get; } = request.Deep;

        public CancellationTokenSource Cancellation { get; } = new();

        public Task Finished => _finished.Task;

        public string Identity { get; set; } = "";

        public string AuditLabel { get; set; } = "";

        public bool Ssd { get; set; }

        /// <summary>Windows reconnaît le système de fichiers du support.</summary>
        public bool Readable { get; set; }

        /// <summary>Minutes depuis la dernière demande. Lu et modifié sous le verrou du service, comme les trois suivants.</summary>
        public int IdleMinutes { get; set; }

        public int Readers { get; set; }

        /// <summary>Le support est réservé à la copie en cours, y compris entre deux fichiers.</summary>
        public bool Reserved { get; set; }

        /// <summary>Termine la copie quand plus aucun fichier n'est demandé.</summary>
        public ITimer? Pause { get; set; }

        /// <summary>Modifié par une seule copie à la fois.</summary>
        public bool BatchOpen { get; set; }

        public int Recovered;

        public ReadOnlySpan<DeletedFile> Files
        {
            get
            {
                lock (_lock)
                {
                    return _files.AsSpan(0, _count);
                }
            }
        }

        /// <summary>Des milliers de fichiers ont le même dossier : un seul texte est gardé.</summary>
        public string Share(string folder)
        {
            if (_folders.TryGetValue(folder, out var known))
            {
                return known;
            }

            _folders.Add(folder);
            _memory += 100 + (folder.Length * sizeof(char));
            return folder;
        }

        public bool TryAdd(DeletedFile file, long memoryLimit)
        {
            _memory += file.MemoryCost() - (file.Folder.Length * sizeof(char));
            if (_memory > memoryLimit)
            {
                return false;
            }

            lock (_lock)
            {
                if (_count == _files.Length)
                {
                    Array.Resize(ref _files, Math.Max(256, _count * 2));
                }

                _files[_count++] = file;
                _mayExist |= file.MayExist;
                return true;
            }
        }

        /// <summary>Deux fichiers au même endroit ne peuvent pas être tous les deux entiers.</summary>
        public void LowerShared()
        {
            var shared = RecoveryOverlaps.Find(Files);
            lock (_lock)
            {
                for (var i = 0; i < Math.Min(shared.Length, _count); i++)
                {
                    if (shared[i] && _files[i].Chance == RecoveryChance.Bonne)
                    {
                        _files[i] = _files[i] with { Chance = RecoveryChance.Partielle };
                    }
                }
            }
        }

        public void Report(double value)
        {
            lock (_lock)
            {
                _progress = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : _progress;
            }
        }

        public void Finish(RecoveryScanState state, string message)
        {
            lock (_lock)
            {
                _state = state;
                _message = message;
                _progress = state == RecoveryScanState.Terminee ? 1 : _progress;
            }

            _finished.TrySetResult();
        }

        public void Forget()
        {
            lock (_lock)
            {
                _files = [];
                _count = 0;
            }
        }

        public RecoveryScanInfo ToInfo()
        {
            lock (_lock)
            {
                return new RecoveryScanInfo { Id = Id, Letter = Letter, State = _state, Percent = _progress * 100, Found = _count, Message = _message, Deep = Deep, MayIncludeExisting = _mayExist };
            }
        }
    }
}
