using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace TicTack
{
    // Which store is being bootstrapped.
    internal enum SqliteSchema
    {
        State,
        JobRuns,
        Deferred,
        // Corpus chunk index (owned by corpus/, which source-links this file): shares open/retry/WAL/quarantine, own.
        Corpus
    }

    // Thrown when PRAGMA quick_check reports corruption.
    internal sealed class CorruptDatabaseException : Exception
    {
        public string DbPath { get; }
        public string QuarantinePath { get; }
        public CorruptDatabaseException(string dbPath, string quarantinePath)
            : base("SQLite database corrupt, quarantined to " + quarantinePath + ": " + dbPath)
        {
            DbPath = dbPath;
            QuarantinePath = quarantinePath;
        }
    }

    // One owner for the SQLite bootstrap both stores used to duplicate: directory creation, connection string, WAL.
    internal static class SqliteBootstrap
    {
        // Toggleable lazy SQLite page cache for StateDb (negative PRAGMA cache_size = KiB).
        public static int StateCacheKb { get; set; } = 8000;

        private static int ResolveCacheKb(SqliteSchema schema, int? cacheKb)
        {
            if (schema != SqliteSchema.State) return 500;
            if (cacheKb is > 0) return cacheKb.Value;
            return StateCacheKb > 0 ? StateCacheKb : 500;
        }
        // The deferred hold store deletes its own files when the last hold clears (and honors external deletion as cancel).
        internal static string ConnectionString(string dbPath, SqliteSchema schema) =>
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = schema != SqliteSchema.Deferred
            }.ConnectionString;
        private const string StateSql = @"CREATE TABLE IF NOT EXISTS state (
                path TEXT PRIMARY KEY,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                file_id TEXT,
                ctime INTEGER NOT NULL DEFAULT 0,
                hash TEXT
            )";
        // NOTE: idx_state_fileid is created by EnsureStateColumns below, not here — old 3-column DBs must gain the column.

        private const string JobRunsSql = @"CREATE TABLE IF NOT EXISTS job_runs (
                name TEXT PRIMARY KEY,
                last_run TEXT NOT NULL
            )";

        // Deferred holds: one row per blocked batch plus one row per held path.
        private const string DeferredSql = @"CREATE TABLE IF NOT EXISTS batches (
                batch_id TEXT PRIMARY KEY,
                blocked_at INTEGER NOT NULL,
                last_warning_at INTEGER NOT NULL,
                source_root TEXT
            );
            CREATE TABLE IF NOT EXISTS pending (
                path_key TEXT PRIMARY KEY,
                batch_id TEXT NOT NULL REFERENCES batches(batch_id) ON DELETE CASCADE,
                path TEXT NOT NULL,
                claimed INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_pending_batch ON pending(batch_id);
            CREATE INDEX IF NOT EXISTS idx_pending_unclaimed ON pending(batch_id) WHERE claimed = 0";

        // Corpus chunk index: blob digest keys, WITHOUT ROWID, mark column for the GC sweep.
        private const string CorpusSql = @"CREATE TABLE IF NOT EXISTS chunks (
                digest BLOB PRIMARY KEY,
                size_bytes INTEGER NOT NULL,
                stored_bytes INTEGER NOT NULL,
                pack TEXT NOT NULL,
                pack_offset INTEGER NOT NULL,
                mark INTEGER NOT NULL DEFAULT 0
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_chunks_pack ON chunks(pack)";

        // Startup recovery (crash-killed WAL, AV/Defender holding the -wal) can fail transiently with SQLITE_IOERR.
        public static SqliteConnection Open(string dbPath, SqliteSchema schema, int? cacheKb = null)
        {
            const int maxAttempts = 5;
            for (var attempt = 1; ; attempt++)
            {
                SqliteConnection? conn = null;
                try
                {
                    var dir = Path.GetDirectoryName(dbPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    conn = new SqliteConnection(ConnectionString(dbPath, schema));
                    conn.Open();
                    Configure(conn, schema, cacheKb);
                    if (IsCorrupt(conn))
                    {
                        conn.Dispose();
                        conn = null;
                        throw Quarantined(dbPath);
                    }
                    return conn;
                }
                catch (SqliteException ex) when (IsCorruption(ex))
                {
                    conn?.Dispose();
                    throw Quarantined(dbPath);
                }
                catch (SqliteException) when (attempt < maxAttempts)
                {
                    conn?.Dispose();
                    Thread.Sleep(100 * attempt);
                }
            }
        }

        public static async Task<SqliteConnection> OpenAsync(string dbPath, SqliteSchema schema, int? cacheKb = null)
        {
            const int maxAttempts = 5;
            for (var attempt = 1; ; attempt++)
            {
                SqliteConnection? conn = null;
                try
                {
                    var dir = Path.GetDirectoryName(dbPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    conn = new SqliteConnection(ConnectionString(dbPath, schema));
                    try
                    {
                        await conn.OpenAsync().ConfigureAwait(false);
                        await ConfigureAsync(conn, schema, cacheKb).ConfigureAwait(false);
                        if (await IsCorruptAsync(conn).ConfigureAwait(false))
                        {
                            conn.Dispose();
                            conn = null;
                            throw Quarantined(dbPath);
                        }
                        return conn;
                    }
                    catch (SqliteException ex) when (IsCorruption(ex))
                    {
                        conn?.Dispose();
                        throw Quarantined(dbPath);
                    }
                    catch (SqliteException) when (attempt < maxAttempts)
                    {
                        conn?.Dispose();
                        await Task.Delay(100 * attempt).ConfigureAwait(false);
                    }
                }
                catch (SqliteException) when (attempt < maxAttempts)
                {
                    conn?.Dispose();
                    await Task.Delay(100 * attempt).ConfigureAwait(false);
                }
            }
        }

        private static void Configure(SqliteConnection conn, SqliteSchema schema, int? cacheKb)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA cache_size = -" + ResolveCacheKb(schema, cacheKb);
                cmd.ExecuteNonQuery();
            }
            // WAL's default sync level is NORMAL (ack before bytes reach stable storage): a power loss can roll back a state.
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA synchronous = FULL";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout = 5000";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_size_limit = 4194304";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = SchemaSql(schema);
                cmd.ExecuteNonQuery();
            }
            if (schema == SqliteSchema.State)
                EnsureStateColumns(conn);
            if (schema == SqliteSchema.Deferred)
                EnsureDeferredColumns(conn);
        }

        // Filesystem-bug screen (file-consistency: the FS can corrupt a db that SQLite then happily answers queries from).
        private static bool IsCorrupt(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            cmd.CommandTimeout = 120;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!"ok".Equals(reader.GetString(0), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static async Task<bool> IsCorruptAsync(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            cmd.CommandTimeout = 120;
            using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                if (!"ok".Equals(reader.GetString(0), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // SQLITE_CORRUPT (11) and SQLITE_NOTADB (26): the file is bad, not the moment.
        private static bool IsCorruption(SqliteException ex) =>
            ex.SqliteErrorCode is 11 or 26;

        private static CorruptDatabaseException Quarantined(string dbPath)
        {
            // Pooled state/job handles would survive and keep pointing at the unlinked inode; clear them before the moves.
            try { SqliteConnection.ClearAllPools(); } catch { }
            var stamp = string.Concat(
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture),
                "-",
                Guid.NewGuid().ToString("N").AsSpan(0, 8));
            var quarantine = dbPath + ".corrupt-" + stamp;
            try
            {
                if (File.Exists(dbPath)) File.Move(dbPath, quarantine);
                foreach (var ext in new[] { "-wal", "-shm", "-journal" })
                {
                    var side = dbPath + ext;
                    if (File.Exists(side)) File.Move(side, quarantine + ext);
                }
            }
            catch { }
            return new CorruptDatabaseException(dbPath, quarantine);
        }

        // Old state DBs have the 3-column table (path/size/mtime).
        private static void EnsureStateColumns(SqliteConnection conn)
        {
            var cols = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(state)";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) cols.Add(reader.GetString(1));
            }
            if (!cols.Contains("file_id"))
                Exec(conn, "ALTER TABLE state ADD COLUMN file_id TEXT");
            if (!cols.Contains("ctime"))
                Exec(conn, "ALTER TABLE state ADD COLUMN ctime INTEGER NOT NULL DEFAULT 0");
            if (!cols.Contains("hash"))
                Exec(conn, "ALTER TABLE state ADD COLUMN hash TEXT");
            Exec(conn, "CREATE INDEX IF NOT EXISTS idx_state_fileid ON state(file_id)");
        }

        private static void Exec(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        // Old hold stores predate the claimed column (two-phase drain).
        private static void EnsureDeferredColumns(SqliteConnection conn)
        {
            var cols = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(pending)";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) cols.Add(reader.GetString(1));
            }
            if (!cols.Contains("claimed"))
                Exec(conn, "ALTER TABLE pending ADD COLUMN claimed INTEGER NOT NULL DEFAULT 0");
            Exec(conn, "CREATE INDEX IF NOT EXISTS idx_pending_unclaimed ON pending(batch_id) WHERE claimed = 0");
        }

        private static async Task ConfigureAsync(SqliteConnection conn, SqliteSchema schema, int? cacheKb)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA cache_size = -" + ResolveCacheKb(schema, cacheKb);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            // Same durability contract as the sync path above: FULL sync + 5s busy wait, re-applied per connection on every open.
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA synchronous = FULL";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout = 5000";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_size_limit = 4194304";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = SchemaSql(schema);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            if (schema == SqliteSchema.State)
                await EnsureStateColumnsAsync(conn).ConfigureAwait(false);
            if (schema == SqliteSchema.Deferred)
                await EnsureDeferredColumnsAsync(conn).ConfigureAwait(false);
        }

        private static async Task EnsureStateColumnsAsync(SqliteConnection conn)
        {
            var cols = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(state)";
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false)) cols.Add(reader.GetString(1));
            }
            if (!cols.Contains("file_id"))
                await ExecAsync(conn, "ALTER TABLE state ADD COLUMN file_id TEXT").ConfigureAwait(false);
            if (!cols.Contains("ctime"))
                await ExecAsync(conn, "ALTER TABLE state ADD COLUMN ctime INTEGER NOT NULL DEFAULT 0").ConfigureAwait(false);
            if (!cols.Contains("hash"))
                await ExecAsync(conn, "ALTER TABLE state ADD COLUMN hash TEXT").ConfigureAwait(false);
            await ExecAsync(conn, "CREATE INDEX IF NOT EXISTS idx_state_fileid ON state(file_id)").ConfigureAwait(false);
        }

        private static async Task EnsureDeferredColumnsAsync(SqliteConnection conn)
        {
            var cols = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(pending)";
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false)) cols.Add(reader.GetString(1));
            }
            if (!cols.Contains("claimed"))
                await ExecAsync(conn, "ALTER TABLE pending ADD COLUMN claimed INTEGER NOT NULL DEFAULT 0").ConfigureAwait(false);
            await ExecAsync(conn, "CREATE INDEX IF NOT EXISTS idx_pending_unclaimed ON pending(batch_id) WHERE claimed = 0").ConfigureAwait(false);
        }

        private static async Task ExecAsync(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        private static string SchemaSql(SqliteSchema schema) => schema switch
        {
            SqliteSchema.State => StateSql,
            SqliteSchema.JobRuns => JobRunsSql,
            SqliteSchema.Deferred => DeferredSql,
            SqliteSchema.Corpus => CorpusSql,
            _ => throw new ArgumentOutOfRangeException(nameof(schema), schema, null)
        };
    }
}
