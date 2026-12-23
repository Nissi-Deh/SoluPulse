using System.Collections.Concurrent;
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
internal sealed class ExternalDiskService(IAuditLog audit, IHostApplicationLifetime lifetime, ILogger<ExternalDiskService> logger)
{
    public static readonly string[] Kinds = ["surface_rapide", "surface_complete", "fichiers", "ecriture", "capacite"];

    private readonly ConcurrentDictionary<int, TestJob> _jobs = new();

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
        reply.Tests.AddRange(_jobs.Values.OrderBy(j => j.Disk).Select(j => j.ToInfo()));
        return reply;
    }

    public async Task<DiskTestList> StartAsync(DiskTestRequest request, CallerIdentity caller, CancellationToken cancellationToken)
    {
        if (!Kinds.Contains(request.Kind))
        {
            throw new ArgumentException($"Test inconnu : {request.Kind}.");
        }

        var disk = ExternalDisks.Find(request.Disk) ?? throw new ArgumentException("Ce disque n'est plus branché.");
        DiskVolume? volume = null;
        if (request.Kind is "fichiers" or "ecriture" or "capacite")
        {
            volume = disk.Volumes.FirstOrDefault(v => v.Letter.Length > 0 && v.Letter == request.Volume && !v.Locked)
                ?? throw new ArgumentException("Choisissez un volume avec une lettre sur ce disque.");
        }

        var job = new TestJob(disk.Number, request.Kind, volume?.Letter ?? "", CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping));
        if (_jobs.TryGetValue(disk.Number, out var running) && running.State == "en_cours")
        {
            throw new InvalidOperationException("Un test est déjà en cours sur ce disque.");
        }

        _jobs[disk.Number] = job;
        var now = DateTimeOffset.UtcNow;
        await audit.AppendAsync(new AuditEntry(now, "Test de disque", null, null, null, "Utilisateur", caller.UserName, now, "Lancé", $"{Label(request.Kind)} · {disk.Model}{(volume is null ? "" : " " + volume.Letter)}"), cancellationToken).ConfigureAwait(false);
        _ = Task.Run(() => RunAsync(job, disk, volume), CancellationToken.None);
        return Tests();
    }

    public DiskTestList Cancel(int disk)
    {
        if (_jobs.TryGetValue(disk, out var job) && job.State == "en_cours")
        {
            try
            {
                job.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Le test vient de se terminer.
            }
        }

        return Tests();
    }

    private async Task RunAsync(TestJob job, ExternalDisk disk, DiskVolume? volume)
    {
        var progress = new Progress<double>(p => job.Progress = Math.Clamp(p, 0, 1));
        try
        {
            var token = job.Cancellation.Token;
            var outcome = job.Kind switch
            {
                "surface_rapide" => await Task.Run(() => DiskTests.ScanSurface(disk.Number, disk.Size, full: false, progress, token), token).ConfigureAwait(false),
                "surface_complete" => await Task.Run(() => DiskTests.ScanSurface(disk.Number, disk.Size, full: true, progress, token), token).ConfigureAwait(false),
                "ecriture" => await Task.Run(() => DiskTests.VerifyWrite(volume!.Letter, 1024L * 1024 * 1024, progress, token), token).ConfigureAwait(false),
                "capacite" => await Task.Run(() => DiskTests.VerifyWrite(volume!.Letter, null, progress, token), token).ConfigureAwait(false),
                _ => await DiskTests.CheckFileSystemAsync(volume!.Letter, volume.FileSystem, token).ConfigureAwait(false),
            };
            job.Finish("terminee", outcome.Result, Verdict(outcome.Verdict));
        }
        catch (OperationCanceledException)
        {
            job.Finish("annulee", "Test arrêté avant la fin.", "inconnu");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Test {Kind} du disque {Disk} en échec.", job.Kind, job.Disk);
            job.Finish("echouee", $"Le test n'a pas pu aller au bout : {ex.Message}", "inconnu");
        }
    }

    private static string Verdict(DiskHealth health) => health switch
    {
        DiskHealth.Bon => "bon",
        DiskHealth.Attention => "attention",
        DiskHealth.Mauvais => "mauvais",
        _ => "inconnu",
    };

    private static string Label(string kind) => kind switch
    {
        "surface_rapide" => "Test de surface rapide",
        "surface_complete" => "Test de surface complet",
        "fichiers" => "Vérification du système de fichiers",
        "ecriture" => "Test d'écriture",
        _ => "Vérification de la capacité réelle",
    };

    private sealed class TestJob(int disk, string kind, string volume, CancellationTokenSource cancellation)
    {
        public int Disk { get; } = disk;

        public string Kind { get; } = kind;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        public volatile string State = "en_cours";

        public double Progress { get; set; }

        private string _result = "";
        private string _verdict = "";

        public void Finish(string state, string result, string verdict)
        {
            _result = result;
            _verdict = verdict;
            Progress = state == "terminee" ? 1 : Progress;
            State = state;
            Cancellation.Dispose();
        }

        public DiskTestInfo ToInfo() => new()
        {
            Disk = Disk,
            Kind = Kind,
            Volume = volume,
            State = State,
            Progress = Progress,
            Result = _result,
            Verdict = _verdict,
            StartedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(StartedAt),
        };
    }
}
