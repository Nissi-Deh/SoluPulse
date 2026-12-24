using System.Text.Json;
using Microsoft.Extensions.Options;
using SoluPulse.Core.Audit;
using SoluPulse.Core.Corrections;
using SoluPulse.Core.Power;
using SoluPulse.Platform.Windows;

namespace SoluPulse.Agent.Monitoring;

/// <summary>
/// Mode du processeur choisi par l'utilisateur. Les réglages d'origine de Windows sont enregistrés au
/// premier changement, pour pouvoir y revenir à tout moment ; chaque changement est inscrit au journal.
/// </summary>
internal sealed class ProcessorModeService(IOptions<AgentOptions> options, IAuditLog audit, ILogger<ProcessorModeService> logger) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string OriginalFile => Path.Combine(options.Value.DataDirectory, "data", "processeur-origine.json");

    /// <summary>Mode actuel, ou null si Windows n'expose pas ces réglages sur ce PC.</summary>
    public string? Current()
    {
        var current = ProcessorPower.Read();
        return current is null ? null : ProcessorModes.Identify(current, LoadOriginal());
    }

    public async Task<string> SetAsync(string modeId, CallerIdentity caller, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = ProcessorPower.Read()
                ?? throw new InvalidOperationException("Ce PC ne permet pas de régler le turbo du processeur.");
            var original = LoadOriginal();
            var target = ProcessorModes.Target(modeId, current, original)
                ?? throw new ArgumentException($"Mode du processeur inconnu : {modeId}.");

            if (original is null && modeId != ProcessorModes.Original)
            {
                SaveOriginal(current);
            }

            ProcessorPower.Write(target);
            var label = ProcessorModes.Find(modeId)?.Label ?? modeId;
            logger.LogInformation("Mode du processeur : {Mode} ({User}).", label, caller.UserName);
            var now = DateTimeOffset.UtcNow;
            await audit.AppendAsync(new AuditEntry(now, "Mode du processeur", null, null, null, "Utilisateur", caller.UserName, now, "Réussie", label), cancellationToken).ConfigureAwait(false);
            return ProcessorModes.Identify(target, LoadOriginal());
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();

    private ProcessorSettings? LoadOriginal()
    {
        try
        {
            return File.Exists(OriginalFile) ? JsonSerializer.Deserialize<ProcessorSettings>(File.ReadAllText(OriginalFile)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Réglages d'origine du processeur illisibles.");
            return null;
        }
    }

    private void SaveOriginal(ProcessorSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OriginalFile)!);
        File.WriteAllText(OriginalFile, JsonSerializer.Serialize(settings));
    }
}
