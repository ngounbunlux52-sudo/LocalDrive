using System.Text.Json;
using LocalDrive.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalDrive.Infrastructure.Persistence;

public sealed class LocalDriveDatabase
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public LocalDriveDatabase(AppPaths paths)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS accounts (
                id TEXT PRIMARY KEY,
                json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mount_configs (
                account_id TEXT PRIMARY KEY,
                drive_letter TEXT NOT NULL,
                json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS transfer_jobs (
                id TEXT PRIMARY KEY,
                status TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS backup_jobs (
                id TEXT PRIMARY KEY,
                json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS offline_pins (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL,
                json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS activity_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                severity INTEGER NOT NULL,
                category TEXT NOT NULL,
                summary TEXT NOT NULL,
                details TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_logs_timestamp ON activity_logs(timestamp_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_transfers_created ON transfer_jobs(created_utc DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<IReadOnlyList<CloudAccount>> LoadAccountsAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM accounts ORDER BY rowid ASC;";
        var list = new List<CloudAccount>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var item = JsonSerializer.Deserialize<CloudAccount>(reader.GetString(0), JsonOpts);
            if (item is not null)
            {
                list.Add(item);
            }
        }
        return list;
    }

    public async Task UpsertAccountAsync(CloudAccount account, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO accounts (id, json, updated_utc)
                VALUES ($id, $json, $utc)
                ON CONFLICT(id) DO UPDATE SET json = excluded.json, updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", account.Id);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(account, JsonOpts));
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteAccountAsync(string accountId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM accounts WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", accountId);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM mount_configs WHERE account_id = $id;";
                cmd.Parameters.AddWithValue("$id", accountId);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM offline_pins WHERE account_id = $id;";
                cmd.Parameters.AddWithValue("$id", accountId);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<MountConfiguration>> LoadMountConfigsAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM mount_configs ORDER BY drive_letter ASC;";
        var list = new List<MountConfiguration>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var cfg = JsonSerializer.Deserialize<MountConfiguration>(reader.GetString(0), JsonOpts);
            if (cfg is not null)
            {
                list.Add(cfg);
            }
        }
        return list;
    }

    public async Task UpsertMountConfigAsync(MountConfiguration config, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO mount_configs (account_id, drive_letter, json, updated_utc)
                VALUES ($id, $letter, $json, $utc)
                ON CONFLICT(account_id) DO UPDATE SET
                    drive_letter = excluded.drive_letter,
                    json = excluded.json,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", config.AccountId);
            cmd.Parameters.AddWithValue("$letter", char.ToUpperInvariant(config.DriveLetter).ToString());
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(config, JsonOpts));
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<TransferJob>> LoadTransferJobsAsync(int limit = 300, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM transfer_jobs ORDER BY created_utc DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", limit);
        var list = new List<TransferJob>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var job = JsonSerializer.Deserialize<TransferJob>(reader.GetString(0), JsonOpts);
            if (job is not null)
            {
                list.Add(job);
            }
        }
        return list;
    }

    public async Task UpsertTransferJobAsync(TransferJob job, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO transfer_jobs (id, status, created_utc, json)
                VALUES ($id, $status, $created, $json)
                ON CONFLICT(id) DO UPDATE SET status = excluded.status, json = excluded.json;
                """;
            cmd.Parameters.AddWithValue("$id", job.Id);
            cmd.Parameters.AddWithValue("$status", job.Status.ToString());
            cmd.Parameters.AddWithValue("$created", job.CreatedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job, JsonOpts));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteCompletedTransfersAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM transfer_jobs WHERE status IN ('Completed', 'Canceled');";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<BackupJob>> LoadBackupJobsAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM backup_jobs ORDER BY rowid ASC;";
        var list = new List<BackupJob>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var job = JsonSerializer.Deserialize<BackupJob>(reader.GetString(0), JsonOpts);
            if (job is not null)
            {
                list.Add(job);
            }
        }
        return list;
    }

    public async Task UpsertBackupJobAsync(BackupJob job, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO backup_jobs (id, json, updated_utc)
                VALUES ($id, $json, $utc)
                ON CONFLICT(id) DO UPDATE SET json = excluded.json, updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", job.Id);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job, JsonOpts));
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteBackupJobAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM backup_jobs WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<OfflinePinnedItem>> LoadOfflinePinsAsync(string? accountId = null, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(accountId))
        {
            cmd.CommandText = "SELECT json FROM offline_pins ORDER BY updated_utc DESC;";
        }
        else
        {
            cmd.CommandText = "SELECT json FROM offline_pins WHERE account_id = $aid ORDER BY updated_utc DESC;";
            cmd.Parameters.AddWithValue("$aid", accountId);
        }

        var list = new List<OfflinePinnedItem>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var item = JsonSerializer.Deserialize<OfflinePinnedItem>(reader.GetString(0), JsonOpts);
            if (item is not null)
            {
                list.Add(item);
            }
        }
        return list;
    }

    public async Task UpsertOfflinePinAsync(OfflinePinnedItem item, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO offline_pins (id, account_id, json, updated_utc)
                VALUES ($id, $aid, $json, $utc)
                ON CONFLICT(id) DO UPDATE SET json = excluded.json, updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$aid", item.AccountId);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(item, JsonOpts));
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteOfflinePinAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM offline_pins WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ActivityLogEntry InsertLogEntrySync(LogSeverity severity, string category, string summary, string? details)
    {
        _writeLock.Wait();
        try
        {
            var now = DateTimeOffset.UtcNow;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO activity_logs (timestamp_utc, severity, category, summary, details)
                VALUES ($ts, $sev, $cat, $sum, $det);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$ts", now.ToString("O"));
            cmd.Parameters.AddWithValue("$sev", (int)severity);
            cmd.Parameters.AddWithValue("$cat", category);
            cmd.Parameters.AddWithValue("$sum", summary);
            cmd.Parameters.AddWithValue("$det", (object?)details ?? DBNull.Value);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new ActivityLogEntry(id, now, severity, category, summary, details);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<ActivityLogEntry>> QueryLogsAsync(
        int maxCount = 250,
        LogSeverity? minSeverity = null,
        string? searchFilter = null,
        CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var clauses = new List<string>();
        if (minSeverity.HasValue)
        {
            clauses.Add("severity >= $sev");
            cmd.Parameters.AddWithValue("$sev", (int)minSeverity.Value);
        }
        if (!string.IsNullOrWhiteSpace(searchFilter))
        {
            clauses.Add("(summary LIKE $q OR category LIKE $q OR IFNULL(details, '') LIKE $q)");
            cmd.Parameters.AddWithValue("$q", $"%{searchFilter.Trim()}%");
        }

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        cmd.CommandText = $"""
            SELECT id, timestamp_utc, severity, category, summary, details
            FROM activity_logs
            {where}
            ORDER BY id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", maxCount);

        var list = new List<ActivityLogEntry>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            var ts = DateTimeOffset.TryParse(reader.GetString(1), out var parsed) ? parsed : DateTimeOffset.UtcNow;
            var sev = (LogSeverity)reader.GetInt32(2);
            var cat = reader.GetString(3);
            var sum = reader.GetString(4);
            var det = reader.IsDBNull(5) ? null : reader.GetString(5);
            list.Add(new ActivityLogEntry(id, ts, sev, cat, sum, det));
        }
        return list;
    }

    public async Task ClearLogsAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM activity_logs;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
