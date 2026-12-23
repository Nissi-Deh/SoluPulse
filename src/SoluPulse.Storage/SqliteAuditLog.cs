using System.Data.Common;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.Sqlite;
using SoluPulse.Core.Audit;

namespace SoluPulse.Storage;

/// <param name="FirstBroken">Première entrée modifiée ou supprimée ; <c>null</c> si tout concorde.</param>
/// <param name="Entries">Entrées présentes dans la base.</param>
/// <param name="Anchors">Empreintes de contrôle retrouvées dans le journal de Windows et comparées.</param>
public sealed record AuditVerification(long? FirstBroken, int Entries, int Anchors)
{
    public bool Intact => FirstBroken is null;
}

/// <summary>
/// Journal d'audit chaîné par empreintes SHA-256 (ENF-SEC-06). La chaîne seule ne suffit pas : qui peut
/// écrire dans la base peut la recalculer, ou retirer les dernières entrées. L'empreinte de chaque entrée est
/// donc recopiée ailleurs (<see cref="IAuditAnchor"/>), et la vérification compare les deux.
/// </summary>
public sealed class SqliteAuditLog(SqliteDatabase database, IAuditAnchor? anchor = null) : IAuditLog, IDisposable
{
    private readonly SemaphoreSlim _appendLock = new(1, 1);

    public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        await _appendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenDurableAsync(cancellationToken).ConfigureAwait(false);
            await AppendAsync(connection, entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _appendLock.Release();
        }
    }

    /// <summary>
    /// Retire les entrées plus anciennes que la durée de conservation. L'empreinte de la dernière entrée
    /// retirée est gardée comme nouveau départ de la chaîne, et la purge est elle-même inscrite au journal.
    /// </summary>
    public async Task<int> PurgeAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _appendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenDurableAsync(cancellationToken).ConfigureAwait(false);

            // Seulement le début de la chaîne : jamais une entrée ancienne placée après une plus récente.
            var firstKept = await connection.ExecuteScalarAsync<long?>(
                "SELECT COALESCE(MIN(CASE WHEN ts >= @Before THEN seq END), MAX(seq)) FROM audit", new { Before = SqliteDatabase.ToUnix(before) }).ConfigureAwait(false);
            var last = (await connection.QueryAsync<(long Seq, string Hash)>(
                "SELECT seq, hash FROM audit WHERE seq < @First ORDER BY seq DESC LIMIT 1", new { First = firstKept ?? 0 }).ConfigureAwait(false)).ToList();
            if (last.Count == 0)
            {
                return 0;
            }

            int removed;
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                removed = await connection.ExecuteAsync("DELETE FROM audit WHERE seq <= @Seq", new { last[0].Seq }, transaction).ConfigureAwait(false);
                await connection.ExecuteAsync(
                    "INSERT INTO audit_checkpoint (id, seq, hash) VALUES (1, @Seq, @Hash) ON CONFLICT (id) DO UPDATE SET seq = excluded.seq, hash = excluded.hash",
                    new { last[0].Seq, last[0].Hash }, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var details = $"{removed} entrées antérieures au {before:yyyy-MM-dd} retirées, jusqu'à l'entrée {last[0].Seq} (empreinte {last[0].Hash}).";
            await AppendAsync(connection, new AuditEntry(now, "Purge du journal", null, null, null, "Automatique", null, null, "Réussie", details), CancellationToken.None).ConfigureAwait(false);
            return removed;
        }
        finally
        {
            _appendLock.Release();
        }
    }

    public void Dispose() => _appendLock.Dispose();

    public async Task<IReadOnlyList<ChainedAuditEntry>> ReadAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        return (await ReadRowsAsync(connection).ConfigureAwait(false)).Select(r => new ChainedAuditEntry(r.Seq, AuditChain.Deserialize(r.Payload), r.Prev, r.Hash)).ToList();
    }

    /// <summary>Vérifie la chaîne, puis la compare aux empreintes recopiées hors de la base.</summary>
    public async Task<AuditVerification> VerifyAsync(CancellationToken cancellationToken)
    {
        await _appendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
            var rows = await ReadRowsAsync(connection).ConfigureAwait(false);
            var checkpoint = await CheckpointAsync(connection, null).ConfigureAwait(false);
            var broken = AuditChain.FindFirstBrokenEntry(rows.Select(r => (r.Seq, r.Payload, r.Prev, r.Hash)), checkpoint.Hash, checkpoint.Seq + 1);

            var key = await KeyAsync(connection, null, create: false).ConfigureAwait(false);
            var anchors = key is null || anchor is null
                ? []
                : anchor.Read().Select(t => AuditSeal.TryRead(t, key)).Where(a => a?.Sequence > checkpoint.Seq).Select(a => a!.Value).ToList();
            var hashes = rows.ToDictionary(r => r.Seq, r => r.Hash);
            foreach (var (sequence, hash) in anchors)
            {
                if (hashes.GetValueOrDefault(sequence) != hash && (broken is null || sequence < broken))
                {
                    broken = sequence;
                }
            }

            return new AuditVerification(broken, rows.Count, anchors.Count);
        }
        finally
        {
            _appendLock.Release();
        }
    }

    private async Task AppendAsync(SqliteConnection connection, AuditEntry entry, CancellationToken cancellationToken)
    {
        var payload = AuditChain.Serialize(entry);
        long sequence;
        string hash;
        byte[] key;
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var last = (await connection.QueryAsync<(long Seq, string Hash)>(
                "SELECT seq, hash FROM audit ORDER BY seq DESC LIMIT 1", transaction: transaction).ConfigureAwait(false)).ToList();
            var previous = last.Count > 0 ? last[0] : await CheckpointAsync(connection, transaction).ConfigureAwait(false);
            sequence = previous.Seq + 1;
            hash = AuditChain.ComputeHash(sequence, previous.Hash, payload);
            await connection.ExecuteAsync(
                "INSERT INTO audit (seq, ts, payload_json, prev_hash, hash) VALUES (@Seq, @Ts, @Payload, @Prev, @Hash)",
                new { Seq = sequence, Ts = SqliteDatabase.ToUnix(entry.Timestamp), Payload = payload, Prev = previous.Hash, Hash = hash },
                transaction).ConfigureAwait(false);
            key = (await KeyAsync(connection, transaction, create: true).ConfigureAwait(false))!;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        anchor?.Write(AuditSeal.Format(sequence, hash, key));
    }

    /// <summary>
    /// Écriture synchrone complète : après une coupure de courant, la base ne doit pas avoir perdu une entrée
    /// dont l'empreinte est déjà dans le journal de Windows, sinon elle passerait pour supprimée.
    /// </summary>
    private async Task<SqliteConnection> OpenDurableAsync(CancellationToken cancellationToken)
    {
        var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync("PRAGMA synchronous = FULL;").ConfigureAwait(false);
        return connection;
    }

    private static async Task<(long Seq, string Hash)> CheckpointAsync(SqliteConnection connection, DbTransaction? transaction)
    {
        var rows = (await connection.QueryAsync<(long Seq, string Hash)>("SELECT seq, hash FROM audit_checkpoint WHERE id = 1", transaction: transaction).ConfigureAwait(false)).ToList();
        return rows.Count > 0 ? rows[0] : (0, AuditChain.GenesisHash);
    }

    private static async Task<byte[]?> KeyAsync(SqliteConnection connection, DbTransaction? transaction, bool create)
    {
        var key = await connection.ExecuteScalarAsync<byte[]?>("SELECT key FROM audit_key WHERE id = 1", transaction: transaction).ConfigureAwait(false);
        if (key is null && create)
        {
            key = RandomNumberGenerator.GetBytes(32);
            await connection.ExecuteAsync("INSERT INTO audit_key (id, key) VALUES (1, @Key)", new { Key = key }, transaction).ConfigureAwait(false);
        }

        return key;
    }

    private static async Task<IReadOnlyList<(long Seq, string Payload, string Prev, string Hash)>> ReadRowsAsync(SqliteConnection connection) =>
        (await connection.QueryAsync<(long Seq, string Payload, string Prev, string Hash)>(
            "SELECT seq, payload_json, prev_hash, hash FROM audit ORDER BY seq").ConfigureAwait(false)).ToList();
}
