using System.Globalization;
using Grpc.Core;
using SoluPulse.Contracts;

namespace SoluPulse.Desktop.Services;

/// <summary>Fichier supprimé que l'utilisateur a coché. Le nom et le dossier sont ceux du support, jamais utilisés sans nettoyage.</summary>
/// <param name="Partial">Chance « Partielle » : le service peut rendre le bon nombre d'octets, mais pas forcément les bons.</param>
public sealed record RecoveryItem(int Index, string Name, string Folder, long Size, DateTimeOffset? ModifiedAt, bool Partial = false);

public enum CopyResult
{
    Copied,

    /// <summary>Copié en entier, mais une partie a pu être remplacée par un autre fichier avant la copie : seul l'utilisateur peut le voir.</summary>
    ToCheck,

    /// <summary>Copié en entier, mais des parties illisibles du support ont été remplacées par du vide.</summary>
    Damaged,
    Failed,

    /// <summary>La copie s'est arrêtée avant ce fichier, ou pendant : rien n'en reste dans le dossier.</summary>
    NotCopied,
}

public sealed record CopyOutcome(RecoveryItem Item, CopyResult Result, string Reason = "");

/// <summary>Avancement affiché pendant la copie.</summary>
public sealed record CopyProgress(string CurrentName, int Files, int TotalFiles, long Bytes, long TotalBytes)
{
    /// <summary>De 0 à 100, d'après les octets ; d'après les fichiers s'ils sont tous vides.</summary>
    public double Percent =>
        TotalBytes > 0 ? Math.Clamp(100d * Bytes / TotalBytes, 0, 100)
        : TotalFiles > 0 ? 100d * Files / TotalFiles
        : 0;
}

/// <param name="Interruption">Ce qui a empêché de continuer (support débranché, disque plein…), ou vide.</param>
/// <param name="Stopped">L'utilisateur a cliqué sur « Arrêter ».</param>
/// <param name="ResultsLost">Le service a oublié la recherche : réessayer ne servirait à rien.</param>
public sealed record CopyReport(string Folder, IReadOnlyList<CopyOutcome> Outcomes, string Interruption, bool Stopped, bool ResultsLost = false)
{
    public int Copied => Count(CopyResult.Copied);

    public int ToCheck => Count(CopyResult.ToCheck);

    public int Damaged => Count(CopyResult.Damaged);

    public int Failed => Count(CopyResult.Failed);

    public int NotCopied => Count(CopyResult.NotCopied);

    /// <summary>Fichiers présents dans le dossier, bons ou non.</summary>
    public int Written => Copied + ToCheck + Damaged;

    /// <summary>Tout ce qui était demandé est dans le dossier, sans réserve connue.</summary>
    public bool IsComplete => Copied == Outcomes.Count;
    public string Title =>
        Stopped ? "Copie arrêtée avant la fin"
        : Interruption.Length > 0 ? "Copie interrompue"
        : Written == 0 ? "Aucun fichier n'a pu être copié"
        : Failed > 0 ? "Copie terminée, mais des fichiers manquent"
        : Damaged > 0 ? "Copie terminée, avec des fichiers abîmés"
        : ToCheck > 0 ? "Copie terminée, avec des fichiers à vérifier"
        : "Copie terminée";

    private int Count(CopyResult result) => Outcomes.Count(o => o.Result == result);
}

/// <summary>
/// Copie les fichiers cochés dans un dossier neuf, avec les droits de l'utilisateur. Chaque fichier s'écrit sous un nom
/// en « .partiel » et ne prend le sien qu'une fois entier : même après une coupure de courant, un fichier incomplet
/// ne peut pas passer pour un bon. Rien n'est jamais écrasé, et rien n'est ouvert.
/// </summary>
/// <param name="read">Contenu d'un fichier supprimé, lu par le service.</param>
/// <param name="accepts">Le système de fichiers de destination accepte-t-il un fichier de cette taille ?</param>
public sealed class RecoveryCopier(Func<int, CancellationToken, IAsyncEnumerable<DeletedFileChunk>> read, Func<long, bool> accepts)
{
    private const string PartialSuffix = ".partiel";
    private const string Redirected = "Refusé : un sous-dossier de la copie est un raccourci vers un autre endroit.";
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);

    /// <summary>Dossiers déjà créés, d'après leur chemin d'origine nettoyé.</summary>
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Prochain numéro d'un nom déjà pris : des milliers de fichiers du même nom ne sont pas recomptés à chaque fois.</summary>
    private readonly Dictionary<string, int> _numbers = new(StringComparer.OrdinalIgnoreCase);

    public CopyProgress Progress { get; private set; } = new("", 0, 0, 0, 0);

    /// <summary>Crée un fichier neuf. Remplacé par les essais, pour simuler un disque plein.</summary>
    internal Func<string, FileStream> Create { get; init; } =
        path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);

    /// <summary>« Fichiers récupérés 2026-12-23 14h05 », toujours neuf : rien d'autre ne peut s'y trouver.</summary>
    public static string CreateFolder(string parent, string label, DateTime now)
    {
        var name = RecoveryNames.Free(
            string.Create(CultureInfo.InvariantCulture, $"{label} {now:yyyy-MM-dd HH'h'mm}"),
            candidate => Path.Exists(Path.Combine(parent, candidate)));
        return Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
    }

    public async Task<CopyReport> RunAsync(IReadOnlyList<RecoveryItem> items, string folder, CancellationToken cancellationToken)
    {
        var outcomes = new List<CopyOutcome>(items.Count);
        var interruption = "";
        var lost = false;
        var realRoot = RecoveryDestination.RealPath(folder);
        var total = items.Sum(i => i.Size);
        long before = 0;
        Progress = new CopyProgress("", 0, items.Count, 0, total);
        foreach (var item in items)
        {
            if (interruption.Length > 0 || cancellationToken.IsCancellationRequested)
            {
                outcomes.Add(new CopyOutcome(item, CopyResult.NotCopied));
                continue;
            }

            Progress = new CopyProgress(RecoveryNames.File(item.Name), outcomes.Count, items.Count, before, total);
            try
            {
                var damaged = await CopyAsync(item, folder, realRoot, before, cancellationToken).ConfigureAwait(false);
                outcomes.Add(damaged ? new CopyOutcome(item, CopyResult.Damaged, "Abîmé : des parties du support étaient illisibles.")
                    : item.Partial ? new CopyOutcome(item, CopyResult.ToCheck, "À vérifier : une partie a pu être remplacée par un autre fichier.")
                    : new CopyOutcome(item, CopyResult.Copied));
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
            {
                outcomes.Add(new CopyOutcome(item, CopyResult.NotCopied));
            }
            catch (Exception ex) when (ex is RpcException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                interruption = Interruption(ex, folder);
                lost = ex is RpcException { StatusCode: StatusCode.NotFound };
                outcomes.Add(interruption.Length > 0
                    ? new CopyOutcome(item, CopyResult.NotCopied)
                    : new CopyOutcome(item, CopyResult.Failed, Reason(ex)));
            }

            before += item.Size;
            Progress = Progress with { Files = outcomes.Count, Bytes = before };
        }

        var stopped = interruption.Length == 0 && cancellationToken.IsCancellationRequested && outcomes.Any(o => o.Result == CopyResult.NotCopied);
        return new CopyReport(folder, outcomes, interruption, stopped, lost);
    }

    private async Task<bool> CopyAsync(RecoveryItem item, string root, string realRoot, long before, CancellationToken cancellationToken)
    {
        if (!accepts(item.Size))
        {
            throw new InvalidDataException("Trop grand pour ce disque : FAT32 s'arrête à 4 Go par fichier. Choisissez un disque en NTFS ou en exFAT.");
        }

        var (folders, name) = RecoveryNames.Place(root, item.Folder, item.Name);
        var folder = Folder(root, folders);
        var partial = Path.Combine(folder, RecoveryNames.Free(name + PartialSuffix, candidate => Path.Exists(Path.Combine(folder, candidate))));
        if (!RecoveryNames.IsInside(root, partial))
        {
            throw new InvalidDataException("Nom de fichier refusé.");
        }

        var damaged = false;
        var stream = Create(partial);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                // Le fichier ouvert dit où il est vraiment : un dossier remplacé par un raccourci juste avant ne trompe pas.
                if (realRoot.Length == 0 || !RecoveryNames.IsInside(realRoot, RecoveryDestination.RealPath(stream.SafeFileHandle)))
                {
                    throw new InvalidDataException(Redirected);
                }

                long written = 0;
                await foreach (var chunk in read(item.Index, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    written += chunk.Data.Length;
                    if (written > item.Size)
                    {
                        break;
                    }

                    await stream.WriteAsync(chunk.Data.Memory, cancellationToken).ConfigureAwait(false);
                    damaged |= chunk.Damaged;
                    Progress = Progress with { Bytes = before + written };
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (written != item.Size)
                {
                    throw new InvalidDataException("Incomplet : le support n'a pas rendu tout le contenu.");
                }

                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            Finish(partial, folder, name, item.ModifiedAt);
            return damaged;
        }
        catch
        {
            Discard(partial);
            throw;
        }
    }

    /// <summary>Le fichier est entier : il prend son nom, ou « nom (2) » si un autre l'a déjà.</summary>
    private void Finish(string partial, string folder, string name, DateTimeOffset? modifiedAt)
    {
        if (modifiedAt is { } date)
        {
            try
            {
                File.SetLastWriteTimeUtc(partial, date.UtcDateTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Une date impossible sur le support ne doit pas faire perdre le fichier.
            }
        }

        var key = Path.Combine(folder, name);
        var number = _numbers.GetValueOrDefault(key, 1);
        var target = key;
        while (Path.Exists(target = number == 1 ? key : Path.Combine(folder, RecoveryNames.Numbered(name, number))))
        {
            number++;
        }

        File.Move(partial, target, overwrite: false);
        _numbers[key] = number + 1;
    }

    private string Folder(string root, IReadOnlyList<string> folders)
    {
        var path = root;
        var origin = "";
        foreach (var name in folders)
        {
            origin += @"\" + name;
            if (!_folders.TryGetValue(origin, out var known))
            {
                // Un fichier récupéré peut déjà porter le nom de ce dossier.
                var parent = path;
                known = Path.Combine(parent, RecoveryNames.Free(name, candidate => File.Exists(Path.Combine(parent, candidate))));
                Directory.CreateDirectory(known);
                _folders[origin] = known;
            }

            path = known;

            // À chaque fichier, pas seulement à la création : une copie dure, et le dossier reste ouvert aux autres programmes.
            if (new DirectoryInfo(path).LinkTarget is not null)
            {
                throw new InvalidDataException(Redirected);
            }
        }

        return path;
    }

    private static void Discard(string partial)
    {
        try
        {
            File.Delete(partial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disque de destination retiré : le fichier y reste, mais son nom en « .partiel » dit qu'il est incomplet.
        }
    }

    /// <summary>Ce qui condamne toute la copie, et pas seulement le fichier en cours ; vide sinon.</summary>
    private static string Interruption(Exception ex, string folder) => ex switch
    {
        RpcException { StatusCode: StatusCode.NotFound or StatusCode.FailedPrecondition, Status.Detail: "" } =>
            "Le support ou la recherche n'est plus disponible.",
        RpcException { StatusCode: StatusCode.Unavailable or StatusCode.NotFound or StatusCode.FailedPrecondition or StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.Unimplemented } =>
            AgentClient.Describe(ex),
        IOException { HResult: DiskFull or HandleDiskFull } => "Le disque de destination est plein.",
        IOException or UnauthorizedAccessException when !Directory.Exists(folder) => "Le dossier de destination n'est plus accessible.",
        _ => "",
    };

    private static string Reason(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        RpcException { Status.Detail.Length: > 0 } rpc => rpc.Status.Detail,
        RpcException => "Le support n'a pas pu être lu à cet endroit.",
        UnauthorizedAccessException => "Windows a refusé d'écrire ce fichier. Un antivirus l'a peut-être bloqué.",
        _ => "Ce fichier n'a pas pu être écrit.",
    };
}
