using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security;
using SoluPulse.Core.Audit;

namespace SoluPulse.Platform.Windows;

/// <summary>
/// Copie les empreintes du journal d'audit dans le journal « Application » de Windows. Effacer ce journal
/// demande un administrateur et laisse une trace (événement 104 du journal « Système »).
/// </summary>
public sealed class EventLogAuditAnchor : IAuditAnchor
{
    public const string Source = "SoluPulse-Audit";
    private const string LogName = "Application";
    private const int EventId = 1000;
    private const int MaxRead = 5000;

    public void Write(string text)
    {
        try
        {
            // Sans les droits, chercher une source absente lève une SecurityException : cas du développement.
            if (!EventLog.SourceExists(Source))
            {
                EventLog.CreateEventSource(new EventSourceCreationData(Source, LogName));
            }

            EventLog.WriteEntry(Source, text, EventLogEntryType.Information, EventId);
        }
        catch (Exception ex) when (ex is SecurityException or InvalidOperationException or Win32Exception or UnauthorizedAccessException or IOException)
        {
            // La vérification du journal signale l'absence d'empreinte de contrôle.
        }
    }

    public IReadOnlyList<AuditCopy> Read()
    {
        var texts = new List<AuditCopy>();
        try
        {
            var query = new EventLogQuery(LogName, PathType.LogName, $"*[System[Provider[@Name='{Source}'] and (EventID={EventId})]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            while (texts.Count < MaxRead && reader.ReadEvent() is { } record)
            {
                using (record)
                {
                    if (record.Properties.Count > 0 && record.Properties[0].Value is string text)
                    {
                        texts.Add(new AuditCopy(record.TimeCreated ?? DateTime.MinValue.ToUniversalTime(), text));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            // Journal de Windows illisible : ce qui a été lu reste utilisable.
        }

        return texts;
    }
}
