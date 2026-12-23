using SoluPulse.Contracts;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Platform.Windows;

namespace SoluPulse.Agent.Monitoring;

/// <summary>
/// Disques branchés : inventaire et santé, diagnostic d'un Windows qui ne démarre plus, et tests longs
/// (surface, écriture, capacité réelle, système de fichiers) suivis par l'application. Un seul test à
/// la fois par disque ; chaque test lancé est inscrit au journal.
/// </summary>
internal sealed class ExternalDiskService(IAuditLog audit, IDiskTestRunner runner, IHostApplicationLifetime lifetime, ILogger<ExternalDiskService> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, TestJob> _jobs = [];

    public static ExternalDiskList List()
    {
        var reply = new ExternalDiskList();
        foreach (var disk in ExternalDisks.List())
        {
            var info = new ExternalDiskInfo
            {
                Number = disk.Number,
                Model = disk.Model,
                Serial = disk.Serial,
                Size = disk.Size,
                Bus = disk.Bus,
                Media = disk.Media,
                External = disk.External,
                Offline = disk.Offline,
                Health = Verdict(disk.Verdict.Health),
                HealthSummary = disk.Verdict.Summary,
            };
            info.Findings.AddRange(disk.Verdict.Findings);
            info.Details.AddRange(disk.Details.Select(d => new DetailRow { Label = d.Label, Value = d.Value }));
            info.Volumes.AddRange(disk.Volumes.Select(v => new ExternalVolumeInfo
            {
                Letter = v.Letter,
                Label = v.Label,
                FileSystem = v.FileSystem,
                Kind = v.Kind,
                Size = v.Size,
                Free = v.Free,
                Locked = v.Locked,
                NeedsRepair = v.Dirty == true,
                WindowsVersion = v.WindowsVersion ?? "",
            }));
            reply.Disks.Add(info);
        }

        return reply;
    }

    public static OfflineWindowsReport Analyze(string letter)
    {
        if (!ExternalDisks.IsDriveLetter(letter) || ExternalDisks.FindVolume(letter) is not { } found || found.Volume.WindowsVersion is null)
        {
            throw new ArgumentException($"Aucun Windows trouvé sur {letter} parmi les disques branchés.");
        }

        var efi = found.Disk.Volumes.FirstOrDefault(v => v.Kind == "Démarrage (EFI)")?.VolumePath;
        var report = OfflineWindows.Analyze(letter, efi);
        var reply = new OfflineWindowsReport { Letter = report.Letter, Version = ExternalDisks.WindowsName(report.Version) };
        reply.Findings.AddRange(report.Findings.Select(f => new OfflineFindingInfo { Severity = f.Severity, Title = f.Title, Text = f.Text, ActionId = f.ActionId ?? "" }));
        reply.Details.AddRange(report.Details.Select(d => new DetailRow { Label = d.Label, Value = d.Value }));
        reply.Crashes.AddRange(report.Crashes.Take(10).Select(c => new DetailRow
        {
            Label = c.When.ToLocalTime().ToString("d MMMM yyyy à HH:mm", System.Globalization.CultureInfo.CurrentCulture),
            Value = $"{c.Name} ({Platform.Windows.Collectors.BugCheck.Format(c.Code)})",
        }));
        return reply;
    }

    public DiskTestList Tests()
    {
        var reply = new DiskTestList();
        lock (_gate)
        {
            reply.Tests.AddRange(_jobs.Values.OrderBy(j => j.Disk).Select(j => j.ToInfo()));
        }

        return reply;
    }

    public async Task<DiskTestList> StartAsync(DiskTestRequest request, CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (request.Kind == DiskTestKind.Unspecified || !Enum.IsDefined(request.Kind))
        {
            throw new ArgumentException("Test inconnu.");
        }

        var disk = await Task.Run(() => runner.Find(request.Disk), cancellationToken).ConfigureAwait(false) ?? throw new ArgumentException("Ce disque n'est plus branché.");
        DiskVolume? volume = null;
        if (request.Kind is DiskTestKind.Fichiers or DiskTestKind.Ecriture or DiskTestKind.Capacite)
        {
            volume = disk.Volumes.FirstOrDefault(v => v.Letter.Length > 0 && v.Letter == request.Volume && !v.Locked)
                ?? throw new ArgumentException("Choisissez un volume avec une lettre sur ce disque.");
        }

        // La place est prise en une seule opération : deux demandes simultanées ne lancent pas deux tests.
        TestJob job;
        TestJob? previous;
        lock (_gate)
        {
            if (_jobs.TryGetValue(disk.Number, out previous) && previous.State == DiskTestState.EnCours)
            {
                throw new InvalidOperationException("Un test est déjà en cours sur ce disque.");
            }

            job = new TestJob(_gate, disk.Number, request.Kind, volume?.Letter ?? "", CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping));
            _jobs[disk.Number] = job;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            await audit.AppendAsync(new AuditEntry(now, "Test de disque", null, null, null, "Utilisateur", caller.UserName, now, "Lancé", $"{Label(request.Kind)} · {disk.Model}{(volume is null ? "" : " " + volume.Letter)}"), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Pas de trace au journal, pas de test : la place est rendue et le résultat précédent revient.
            lock (_gate)
            {
                job.Cancellation.Dispose();
                if (previous is null)
                {
                    _jobs.Remove(disk.Number);
                }
                else
                {
                    _jobs[disk.Number] = previous;
                }
            }

            throw;
        }

        _ = Task.Run(() => RunAsync(job, disk, volume), CancellationToken.None);
        return Tests();
    }

    public DiskTestList Cancel(int disk)
    {
        TestJob? job;
        lock (_gate)
        {
            _jobs.TryGetValue(disk, out job);
        }

        try
        {
            job?.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Le test est déjà terminé.
        }

        return Tests();
    }

    private async Task RunAsync(TestJob job, ExternalDisk disk, DiskVolume? volume)
    {
        try
        {
            var outcome = await runner.RunAsync(job.Kind, disk, volume, job, job.Cancellation.Token).ConfigureAwait(false);
            job.Finish(DiskTestState.Terminee, outcome.Result, Verdict(outcome.Verdict));
        }
        catch (OperationCanceledException)
        {
            job.Finish(DiskTestState.Annulee, "Test arrêté avant la fin.", DiskCondition.Inconnu);
        }
#pragma warning disable CA1031 // Tâche de fond : une erreur non prévue laisserait le test « en cours » et le disque bloqué.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogWarning(ex, "Test {Kind} du disque {Disk} en échec.", job.Kind, job.Disk);
            job.Finish(DiskTestState.Echouee, $"Le test n'a pas pu aller au bout : {ex.Message}", DiskCondition.Inconnu);
        }
    }

    private static DiskCondition Verdict(DiskHealth health) => health switch
    {
        DiskHealth.Bon => DiskCondition.Bon,
        DiskHealth.Attention => DiskCondition.Attention,
        DiskHealth.Mauvais => DiskCondition.Mauvais,
        _ => DiskCondition.Inconnu,
    };

    private static string Label(DiskTestKind kind) => kind switch
    {
        DiskTestKind.SurfaceRapide => "Test de surface rapide",
        DiskTestKind.SurfaceComplete => "Test de surface complet",
        DiskTestKind.Fichiers => "Vérification du système de fichiers",
        DiskTestKind.Ecriture => "Test d'écriture",
        _ => "Vérification de la capacité réelle",
    };

    /// <summary>État d'un test ; lu et modifié sous le verrou du service. Reçoit aussi l'avancement.</summary>
    private sealed class TestJob(Lock gate, int disk, DiskTestKind kind, string volume, CancellationTokenSource cancellation) : IProgress<double>
    {
        private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
        private double _progress;
        private string _result = "";
        private DiskCondition _verdict;

        public int Disk { get; } = disk;

        public DiskTestKind Kind { get; } = kind;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public DiskTestState State { get; private set; } = DiskTestState.EnCours;

        public void Report(double value)
        {
            lock (gate)
            {
                if (State == DiskTestState.EnCours)
                {
                    _progress = Math.Clamp(value, 0, 1);
                }
            }
        }

        public void Finish(DiskTestState state, string result, DiskCondition verdict)
        {
            lock (gate)
            {
                _result = result;
                _verdict = verdict;
                _progress = state == DiskTestState.Terminee ? 1 : _progress;
                State = state;
            }

            Cancellation.Dispose();
        }

        public DiskTestInfo ToInfo() => new()
        {
            Disk = Disk,
            Kind = Kind,
            Volume = volume,
            State = State,
            Progress = _progress,
            Result = _result,
            Verdict = _verdict,
            StartedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(_startedAt),
        };
    }
}
