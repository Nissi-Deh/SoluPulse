using System.Text.Json;
using Dapper;
using SoluPulse.Core;

namespace SoluPulse.Storage;

/// <summary>Les alertes ignorées ou en observation.</summary>
public sealed class AlertHandlingStore(SqliteDatabase database)
{
    public async Task SaveAsync(AlertHandling handling, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            """
            INSERT OR REPLACE INTO alert_handling (rule_id, subject, treatment, since, until, baseline_json)
            VALUES (@RuleId, @Subject, @Treatment, @Since, @Until, @BaselineJson)
            """,
            new
            {
                handling.RuleId,
                handling.Subject,
                Treatment = (int)handling.Treatment,
                Since = SqliteDatabase.ToUnix(handling.Since),
                Until = handling.Until is { } until ? SqliteDatabase.ToUnix(until) : (long?)null,
                BaselineJson = JsonSerializer.Serialize(handling.Baseline),
            }).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string ruleId, string subject, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync("DELETE FROM alert_handling WHERE rule_id = @RuleId AND subject = @Subject", new { RuleId = ruleId, Subject = subject }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AlertHandling>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<Row>(
            "SELECT rule_id AS RuleId, subject, treatment, since, until, baseline_json AS BaselineJson FROM alert_handling").ConfigureAwait(false);
        return rows.Select(r => new AlertHandling(
            r.RuleId, r.Subject, (AlertTreatment)r.Treatment, SqliteDatabase.FromUnix(r.Since), SqliteDatabase.FromUnix(r.Until),
            JsonSerializer.Deserialize<Dictionary<string, double>>(r.BaselineJson) ?? [])).ToList();
    }

    private sealed class Row
    {
        public string RuleId { get; set; } = "";
        public string Subject { get; set; } = "";
        public long Treatment { get; set; }
        public long Since { get; set; }
        public long? Until { get; set; }
        public string BaselineJson { get; set; } = "{}";
    }
}
