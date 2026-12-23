using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;

namespace SoluPulse.Platform.Windows.Interop;

public sealed record ToolResult(int ExitCode, string Output, bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>
/// Lance un outil Windows de System32 avec des arguments fixes passés un par un (cahier des charges
/// §6.1) : aucun interpréteur de commandes, aucune chaîne construite à partir d'une saisie libre.
/// </summary>
public static class SystemTools
{
    private static readonly HashSet<string> AllowedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "sfc.exe", "dism.exe", "defrag.exe", "fsutil.exe", "ipconfig.exe", "netsh.exe", "powercfg.exe", "reagentc.exe", "pnputil.exe",
        "chkdsk.exe", "bcdboot.exe", "mountvol.exe",
    };

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    static SystemTools()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static async Task<ToolResult> RunAsync(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!AllowedTools.Contains(tool))
        {
            throw new InvalidOperationException($"Outil non autorisé : {tool}");
        }

        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ConsoleEncoding,
            StandardErrorEncoding = ConsoleEncoding,
            WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return await RunAsync(startInfo, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Attend la fin du programme. S'il dépasse le délai ou si l'appelant annule, il est arrêté et sa fin est
    /// attendue : l'appelant peut alors remettre le PC en état sans qu'un outil y travaille encore.
    /// </summary>
    internal static async Task<ToolResult> RunAsync(ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken, Action<int>? started = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Impossible de lancer {Path.GetFileName(startInfo.FileName)}.");
        started?.Invoke(process.Id);
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).WaitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAsync(process).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new ToolResult(-1, "Délai dépassé.", TimedOut: true);
        }

        var text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        return new ToolResult(process.ExitCode, text.Replace("\0", string.Empty, StringComparison.Ordinal).Trim(), TimedOut: false);
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Déjà terminé, ou un processus enfant ne peut pas être arrêté : on attend quand même la fin.
        }

        // Un outil bloqué sur un disque mourant peut ne jamais s'arrêter : l'attente est bornée.
        using var limit = new CancellationTokenSource(StopTimeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Les outils console écrivent dans la page de code OEM (850 en français).</summary>
    private static Encoding ConsoleEncoding =>
        Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
}

public static class Wmi
{
    public static IReadOnlyList<ManagementBaseObject> Query(string scope, string query, TimeSpan? timeout = null)
    {
        var options = new System.Management.EnumerationOptions { Timeout = timeout ?? TimeSpan.FromSeconds(30), ReturnImmediately = false };
        using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query), options);
        using var results = searcher.Get();
        return results.Cast<ManagementBaseObject>().ToList();
    }

    public static ManagementBaseObject? QueryFirst(string scope, string query)
    {
        var rows = Query(scope, query);
        return rows.Count > 0 ? rows[0] : null;
    }

    public static T? Get<T>(ManagementBaseObject item, string property)
    {
        var value = item[property];
        if (value is null)
        {
            return default;
        }

        return value is T typed ? typed : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}
