using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace TicTack
{
    // Thread-safe: every public member serializes through the gate, so
    // concurrent sources and parallel callers share one instance.
    public sealed class StateDb : IDisposable
    {
        private SqliteConnection _conn = null!;
        private readonly string _dbPath;
        private readonly ILogger? _log;
        private readonly int? _cacheKb;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly object _disposeLock = new object();
        private bool _disposed;

        // The separator is concatenated into a LIKE pattern whose ESCAPE
        // character is '\', so a backslash separator must itself be escaped.
        // Otherwise 'dir\%' means the literal '%' and no child row matches,
        // silently skipping the rename on Windows.
        private static readonly string SepLike =
            Path.DirectorySeparatorChar == '\\' ? "\\\\" : Path.DirectorySeparatorChar.ToString();

        public StateDb(string dbPath, ILogger? log = null, int? cacheKb = null)
        {
            _dbPath = dbPath;
            _log = log;
            _cacheKb = cacheKb;
            var dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            Reconnect();
        }

        void Reconnect()
        {
            if (_conn != null)
            {
                try { _conn.Close(); }
                catch (Exception ex) { _log?.Debug("StateDb close failed during reconnect: " + ex.Message); }
                _conn.Dispose();
            }
            try
            {
                _conn = SqliteBootstrap.Open(_dbPath, SqliteSchema.State, _cacheKb);
            }
            catch (CorruptDatabaseException ex)
            {
                // Bootstrap already moved the bad file aside; reopening
                // creates a fresh store. Skip-history is lost (one full
                // re-compare), data is not: nothing is ever deleted for this.
                _log?.Error("StateDb corrupt, quarantined (" + ex.QuarantinePath + "), rebuilding: " + _dbPath);
                _conn = SqliteBootstrap.Open(_dbPath, SqliteSchema.State, _cacheKb);
            }
        }

        void EnsureConnected()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT 1";
                    cmd.ExecuteScalar();
                }
            }
            catch (Exception ex)
            {
                var root = Path.GetPathRoot(_dbPath);
                if (!string.IsNullOrEmpty(root) && !DriveGuard.IsReady(root))
                {
                    _log?.Warn("StateDb drive not ready, reconnect skipped: " + _dbPath);
                    return;
                }

                Exception? last = ex;
                for (int i = 0; i < 5; i++)
                {
                    try { Reconnect(); return; }
                    catch (Exception retryEx)
                    {
                        last = retryEx;
                        if (i < 4)
                            Thread.Sleep((int)Math.Pow(2, i) * 1000);
                    }
                }
                _log?.Warn("StateDb reconnect failed after 5 attempts: " + _dbPath + " (" + last?.Message + ")");
            }
        }

        async Task EnsureConnectedAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT 1";
                    await cmd.ExecuteScalarAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                var root = Path.GetPathRoot(_dbPath);
                if (!string.IsNullOrEmpty(root) && !DriveGuard.IsReady(root))
                {
                    _log?.Warn("StateDb drive not ready, reconnect skipped: " + _dbPath);
                    return;
                }

                Exception? last = ex;
                for (int i = 0; i < 5; i++)
                {
                    try { await ReconnectAsync().ConfigureAwait(false); return; }
                    catch (Exception retryEx)
                    {
                        last = retryEx;
                        if (i < 4)
                            await Task.Delay((int)Math.Pow(2, i) * 1000).ConfigureAwait(false);
                    }
                }
                _log?.Warn("StateDb reconnect failed after 5 attempts: " + _dbPath + " (" + last?.Message + ")");
            }
        }

        void Enter()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _gate.Wait();
            if (_disposed)
            {
                _gate.Release();
                throw new ObjectDisposedException(nameof(StateDb));
            }
        }

        async Task EnterAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _gate.WaitAsync().ConfigureAwait(false);
            if (_disposed)
            {
                _gate.Release();
                throw new ObjectDisposedException(nameof(StateDb));
            }
        }

        async Task ReconnectAsync()
        {
            if (_conn != null)
            {
                try { _conn.Close(); }
                catch (Exception ex) { _log?.Debug("StateDb close failed during reconnect: " + ex.Message); }
                _conn.Dispose();
            }
            _conn = await SqliteBootstrap.OpenAsync(_dbPath, SqliteSchema.State, _cacheKb).ConfigureAwait(false);
        }

        // Identity/hashes are optional and sticky: a 3-arg upsert from an
        // old call site must never wipe a stored file_id/ctime/hash, so
        // unknown fields (null id/hash, 0 ctime) keep the existing values.
        // Only UpdateIdentityAsync/UpdateHashAsync overwrite unconditionally.
        private const string UpsertStateSql = @"INSERT INTO state (path, size, mtime, file_id, ctime, hash)
            VALUES (@p, @s, @m, @f, @c, @h)
            ON CONFLICT(path) DO UPDATE SET size = excluded.size, mtime = excluded.mtime,
            file_id = COALESCE(excluded.file_id, state.file_id),
            ctime = CASE WHEN excluded.ctime <> 0 THEN excluded.ctime ELSE state.ctime END,
            hash = COALESCE(excluded.hash, state.hash)";

        public async Task UpsertAsync(string path, long size, long mtime, string? fileId = null, long ctime = 0, string? hash = null)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = UpsertStateSql;
                    cmd.Parameters.AddWithValue("@p", path);
                    cmd.Parameters.AddWithValue("@s", size);
                    cmd.Parameters.AddWithValue("@m", mtime);
                    cmd.Parameters.AddWithValue("@f", (object?)fileId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@c", ctime);
                    cmd.Parameters.AddWithValue("@h", (object?)hash ?? DBNull.Value);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }

        // Unknown identity: seed callers that have no file_id/ctime/hash.
        public Task UpsertBatchAsync(IEnumerable<(string path, long size, long mtime)> entries, CancellationToken token = default) =>
            UpsertBatchAsync(entries.Select(e => (e.path, e.size, e.mtime, (string?)null, 0L, (string?)null)), token);

        public async Task UpsertBatchAsync(IEnumerable<(string path, long size, long mtime, string? fileId, long ctime, string? hash)> entries, CancellationToken token = default)
        {
            var sw = TicTackEventSource.Log.IsEnabled() ? System.Diagnostics.Stopwatch.StartNew() : null;
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var tx = _conn.BeginTransaction())
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = UpsertStateSql;
                    var path = cmd.Parameters.Add("@p", SqliteType.Text);
                    var size = cmd.Parameters.Add("@s", SqliteType.Integer);
                    var mtime = cmd.Parameters.Add("@m", SqliteType.Integer);
                    var fileId = cmd.Parameters.Add("@f", SqliteType.Text);
                    var ctime = cmd.Parameters.Add("@c", SqliteType.Integer);
                    var hash = cmd.Parameters.Add("@h", SqliteType.Text);
                    foreach (var entry in entries)
                    {
                        path.Value = entry.path;
                        size.Value = entry.size;
                        mtime.Value = entry.mtime;
                        fileId.Value = (object?)entry.fileId ?? DBNull.Value;
                        ctime.Value = entry.ctime;
                        hash.Value = (object?)entry.hash ?? DBNull.Value;
                        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                    tx.Commit();
                }
            }
            finally
            {
                _gate.Release();
                if (sw != null) TicTackEventSource.Log.StateDbBatchCompleted(sw.Elapsed.TotalMilliseconds);
            }
        }

        // Unconditional overwrites for the identity/scrub writers. The
        // sticky upsert above can only fill unknowns, never correct a
        // changed file_id or refresh a hash.
        public async Task UpdateIdentityAsync(string path, string fileId, long ctimeTicks)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE state SET file_id = @f, ctime = @c WHERE path = @p";
                    cmd.Parameters.AddWithValue("@f", fileId);
                    cmd.Parameters.AddWithValue("@c", ctimeTicks);
                    cmd.Parameters.AddWithValue("@p", path);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }

        public async Task UpdateHashAsync(string path, string hash)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE state SET hash = @h WHERE path = @p";
                    cmd.Parameters.AddWithValue("@h", hash);
                    cmd.Parameters.AddWithValue("@p", path);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }

        // Move pairing (#2): every state row ever stamped with this file ID.
        // Callers must confirm size+mtime and that the old source path is
        // gone — NTFS MFT indexes (and inode numbers) can be reused after
        // deletion, so an ID match alone never proves a rename.
        public async Task<IReadOnlyList<(string path, long size, long mtime)>> FindByFileIdAsync(string fileId)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                var result = new List<(string, long, long)>();
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT path, size, mtime FROM state WHERE file_id = @f";
                    cmd.Parameters.AddWithValue("@f", fileId);
                    using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false))
                        result.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
                }
                return result;
            }
            finally { _gate.Release(); }
        }

        // Deep verify (#6) and scrub (#1): the full row, nulls included.
        public async Task<(long size, long mtime, string? fileId, long ctime, string? hash)?> GetFullStateAsync(string path)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT size, mtime, file_id, ctime, hash FROM state WHERE path = @p";
                    cmd.Parameters.AddWithValue("@p", path);
                    using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (!await reader.ReadAsync().ConfigureAwait(false)) return null;
                    return (reader.GetInt64(0), reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4));
                }
            }
            finally { _gate.Release(); }
        }

        public async Task DeleteAsync(string path)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM state WHERE path = @p";
                    cmd.Parameters.AddWithValue("@p", path);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }

        public async Task UpdatePrefixAsync(string oldPrefix, string newPrefix)
        {
            if (string.IsNullOrEmpty(oldPrefix)) return;
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    // ESCAPE: a renamed folder like "My_Documents" must not let
                    // _ or % match unrelated rows.
                    // OR REPLACE: collisions replace, never abort with
                    // UNIQUE constraint (folder merge, rename back-and-forth).
                    cmd.CommandText = "UPDATE OR REPLACE state SET path = @new || SUBSTR(path, LENGTH(@old) + 1) WHERE path LIKE @oldLike || @sep || '%' ESCAPE '\\'";
                    cmd.Parameters.AddWithValue("@old", oldPrefix);
                    cmd.Parameters.AddWithValue("@oldLike", EscapeLike(oldPrefix));
                    cmd.Parameters.AddWithValue("@new", newPrefix);
                    cmd.Parameters.AddWithValue("@sep", SepLike);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }

        // USN journal checkpoint: (journal id, cursor) from the previous run,
        // so startup can replay the offline window. Single row (id = 1),
        // self-migrating like the job counters. The id rides as TEXT:
        // NTFS ids are 64-bit and SQLite integers are 63-bit.
        public void SetUsnCheckpoint(ulong journalId, long lastUsn)
        {
            Enter();
            try
            {
                EnsureConnected();
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE IF NOT EXISTS usn_checkpoint (id INTEGER PRIMARY KEY, journal_id TEXT NOT NULL, last_usn INTEGER NOT NULL)";
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR REPLACE INTO usn_checkpoint (id, journal_id, last_usn) VALUES (1, @j, @u)";
                    cmd.Parameters.AddWithValue("@j", journalId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("@u", lastUsn);
                    cmd.ExecuteNonQuery();
                }
            }
            finally { _gate.Release(); }
        }

        public (ulong journalId, long lastUsn)? GetUsnCheckpoint()
        {
            Enter();
            try
            {
                EnsureConnected();
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE IF NOT EXISTS usn_checkpoint (id INTEGER PRIMARY KEY, journal_id TEXT NOT NULL, last_usn INTEGER NOT NULL)";
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT journal_id, last_usn FROM usn_checkpoint WHERE id = 1";
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        if (!ulong.TryParse(reader.GetString(0), out var journalId)) return null;
                        return (journalId, reader.GetInt64(1));
                    }
                }
            }
            finally { _gate.Release(); }
        }

        public async Task<long?> GetSizeAsync(string path)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT size FROM state WHERE path = @p";
                    cmd.Parameters.AddWithValue("@p", path);
                    var r = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
                    return r == null || r is DBNull ? (long?)null : (long)r;
                }
            }
            finally { _gate.Release(); }
        }

        public async Task<IDictionary<string, (long size, long mtime)>> GetStatesAsync(IEnumerable<string> paths)
        {
            var result = new Dictionary<string, (long size, long mtime)>(StringComparer.OrdinalIgnoreCase);
            var batch = new List<string>(500);
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                foreach (var path in paths)
                {
                    batch.Add(path);
                    if (batch.Count < 500) continue;
                    await ReadStateBatchAsync(batch, result).ConfigureAwait(false);
                    batch.Clear();
                }
                if (batch.Count > 0) await ReadStateBatchAsync(batch, result).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
            return result;
        }

        private async Task ReadStateBatchAsync(List<string> batch, Dictionary<string, (long size, long mtime)> result)
        {
            using (var cmd = _conn.CreateCommand())
            {
                var names = new string[batch.Count];
                for (int i = 0; i < batch.Count; i++)
                {
                    names[i] = "@p" + i;
                    cmd.Parameters.AddWithValue(names[i], batch[i]);
                }
                // Only generated @pN placeholder names are concatenated; every value
                // is bound via AddWithValue above, so no user input reaches SQL.
                // nosemgrep: csharp-sqli
                cmd.CommandText = "SELECT path, size, mtime FROM state WHERE path IN (" + string.Join(",", names) + ")";
                using (var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    while (await reader.ReadAsync().ConfigureAwait(false))
                        result[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
                }
            }
        }

        public async Task<long> CountAsync()
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM state";
                    return (long)(await cmd.ExecuteScalarAsync().ConfigureAwait(false) ?? 0L);
                }
            }
            finally { _gate.Release(); }
        }

        // Bounded random sample for proof-by-restore: index-only scan,
        // result capped at count. Monthly cadence, never a hot path.
        public async Task<IReadOnlyList<string>> GetRandomPathsAsync(int count)
        {
            var paths = new List<string>();
            if (count <= 0) return paths;
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT path FROM state ORDER BY RANDOM() LIMIT @n";
                    cmd.Parameters.AddWithValue("@n", count);
                    using (var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                        while (await reader.ReadAsync().ConfigureAwait(false))
                            paths.Add(reader.GetString(0));
                }
            }
            finally { _gate.Release(); }
            return paths;
        }

        private static string EscapeLike(string value) =>
            value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        public async Task CheckpointTruncateAsync(CancellationToken token = default)
        {
            await EnterAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync().ConfigureAwait(false);
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        public void Clear()
        {
            Enter();
            try
            {
                EnsureConnected();
                using (var cmd = _conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM state";
                    cmd.ExecuteNonQuery();
                }
            }
            finally { _gate.Release(); }
        }

        public long GetWalSizeBytes()
        {
            try
            {
                var wal = _dbPath + "-wal";
                return File.Exists(wal) ? new FileInfo(wal).Length : 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return 0;
            }
        }

        internal int GetCacheSizePragma()
        {
            _gate.Wait();
            try
            {
                EnsureConnected();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "PRAGMA cache_size";
                return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }
            finally { _gate.Release(); }
        }

        public void Dispose()
        {
            lock (_disposeLock)
            {
                if (_disposed) return;
                _gate.Wait();
                try
                {
                    _disposed = true;
                    if (_conn != null)
                    {
                        try { _conn.Close(); }
                        catch (Exception ex) { _log?.Warn("StateDb close failed: " + ex.Message); }
                        _conn.Dispose();
                    }
                }
                finally { _gate.Release(); }
                _gate.Dispose();
            }
        }
    }
}
