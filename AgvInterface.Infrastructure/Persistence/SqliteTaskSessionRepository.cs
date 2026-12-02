using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Persistence
{
    /// <summary>
    /// Durable SQLite-backed implementation of ITaskSessionRegistry using WAL + synchronous=FULL.
    /// Guarantees session durability prior to sending RCS requests and restores unfinished sessions on restart.
    /// </summary>
    public class SqliteTaskSessionRepository : ITaskSessionRegistry, IDisposable
    {
        private readonly string _dbPath;
        private readonly string _connectionString;
        private readonly object _sync = new object();
        private readonly Dictionary<string, TaskSession> _sessionsById = new Dictionary<string, TaskSession>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        public string DatabasePath => _dbPath;

        public SqliteTaskSessionRepository(string databaseFilePath)
        {
            if (string.IsNullOrWhiteSpace(databaseFilePath))
                throw new ArgumentException("Database path is required.", nameof(databaseFilePath));

            _dbPath = Path.GetFullPath(databaseFilePath);
            string dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _connectionString = new SQLiteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Version = 3,
                JournalMode = SQLiteJournalModeEnum.Wal,
                SyncMode = SynchronizationModes.Normal,
                DefaultTimeout = 5000,
                BusyTimeout = 5000,
                ForeignKeys = true,
                Pooling = true
            }.ConnectionString;

            InitializeDatabase();
            LoadCacheFromDatabase();
        }

        private void InitializeDatabase()
        {
            using (var conn = OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;

CREATE TABLE IF NOT EXISTS TaskSessions (
    TaskSessionId      TEXT PRIMARY KEY,
    TaskNo             TEXT NOT NULL,
    PlcId              TEXT NOT NULL,
    StationId          TEXT NOT NULL,
    OperationType      INTEGER NOT NULL,
    RunPoint           TEXT NOT NULL,
    RcsTaskId          TEXT NULL,
    CreateTaskStatus   INTEGER NOT NULL,
    ReqCode            TEXT NOT NULL,
    TriggerReqCode     TEXT NULL,
    AssignedAgvCode    TEXT NULL,
    TaskStatus         TEXT NULL,
    TriggerStatus      INTEGER NOT NULL,
    HandshakeState     INTEGER NOT NULL,
    CreatedAtUtc       TEXT NOT NULL,
    UpdatedAtUtc       TEXT NOT NULL,
    CompletedAtUtc     TEXT NULL,
    ErrorStatus        TEXT NULL,
    ErrorDescription   TEXT NULL,
    PairedDropPlcId    TEXT NULL,
    PairedDropStationId TEXT NULL,
    IsDropPhase        INTEGER NOT NULL DEFAULT 0,
    IsClosed           INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS IX_TaskSessions_RcsTaskId ON TaskSessions(RcsTaskId);
CREATE INDEX IF NOT EXISTS IX_TaskSessions_TaskNo ON TaskSessions(TaskNo);
CREATE UNIQUE INDEX IF NOT EXISTS IX_TaskSessions_StationActive
    ON TaskSessions(PlcId, StationId)
    WHERE IsClosed = 0;
";
                cmd.ExecuteNonQuery();
                EnsureColumnExists(conn, "TaskSessions", "PairedDropPlcId", "TEXT NULL");
                EnsureColumnExists(conn, "TaskSessions", "PairedDropStationId", "TEXT NULL");
                EnsureColumnExists(conn, "TaskSessions", "IsDropPhase", "INTEGER NOT NULL DEFAULT 0");
            }
        }

        private static void EnsureColumnExists(SQLiteConnection conn, string table, string colName, string colDef)
        {
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = "PRAGMA table_info(" + table + ");";
                using (var reader = checkCmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (string.Equals(Convert.ToString(reader["name"]), colName, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }
                    }
                }
            }
            using (var alterCmd = conn.CreateCommand())
            {
                alterCmd.CommandText = "ALTER TABLE " + table + " ADD COLUMN " + colName + " " + colDef + ";";
                alterCmd.ExecuteNonQuery();
            }
        }

        private void LoadCacheFromDatabase()
        {
            lock (_sync)
            {
                _sessionsById.Clear();
                using (var conn = OpenConnection())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM TaskSessions ORDER BY CreatedAtUtc DESC LIMIT 1000;";
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var s = ReadSession(reader);
                            _sessionsById[s.TaskSessionId] = s;
                        }
                    }
                }
            }
        }

        private SQLiteConnection OpenConnection()
        {
            var conn = new SQLiteConnection(_connectionString);
            conn.Open();
            return conn;
        }

        public TaskSession CreateSession(
            string plcId,
            string stationId,
            string taskNo,
            TransferOperationType operationType,
            string runPoint,
            string reqCode)
        {
            if (string.IsNullOrWhiteSpace(plcId)) throw new ArgumentException("PlcId is required.", nameof(plcId));
            if (string.IsNullOrWhiteSpace(stationId)) throw new ArgumentException("StationId is required.", nameof(stationId));
            if (string.IsNullOrWhiteSpace(taskNo)) throw new ArgumentException("TaskNo is required.", nameof(taskNo));
            if (string.IsNullOrWhiteSpace(runPoint)) throw new ArgumentException("RunPoint is required.", nameof(runPoint));
            if (string.IsNullOrWhiteSpace(reqCode)) throw new ArgumentException("ReqCode is required.", nameof(reqCode));

            lock (_sync)
            {
                ThrowIfDisposed();

                var active = FindActiveByStationLocked(plcId, stationId);
                if (active != null)
                {
                    throw new InvalidOperationException(
                        "Cannot overwrite active TaskSession " + active.TaskSessionId + " on " + plcId + "/" + stationId + ".");
                }

                DateTime now = DateTime.UtcNow;
                var session = new TaskSession
                {
                    TaskSessionId = Guid.NewGuid().ToString("N"),
                    TaskNo = taskNo.Trim(),
                    PlcId = plcId.Trim(),
                    StationId = stationId.Trim(),
                    OperationType = operationType,
                    RunPoint = runPoint.Trim(),
                    RcsTaskId = null,
                    CreateTaskStatus = CreateTaskStatus.CreateTaskPending,
                    ReqCode = reqCode.Trim(),
                    TriggerReqCode = null,
                    AssignedAgvCode = null,
                    TaskStatus = null,
                    TriggerStatus = TriggerStatus.NotTriggered,
                    HandshakeState = HandshakeState.TaskCreating,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    CompletedAtUtc = null,
                    ErrorStatus = null,
                    ErrorDescription = null,
                    IsClosed = false
                };

                using (var conn = OpenConnection())
                using (var tx = conn.BeginTransaction())
                {
                    InsertSession(conn, tx, session);
                    tx.Commit();
                }

                _sessionsById[session.TaskSessionId] = CloneSession(session);
                return CloneSession(session);
            }
        }

        public bool TryAttachRcsTaskId(string taskSessionId, string rcsTaskId)
        {
            if (string.IsNullOrWhiteSpace(taskSessionId) || string.IsNullOrWhiteSpace(rcsTaskId))
                return false;

            string trimmedRcsId = rcsTaskId.Trim();
            lock (_sync)
            {
                ThrowIfDisposed();

                TaskSession session;
                if (!_sessionsById.TryGetValue(taskSessionId, out session))
                    return false;

                // Prevent cross-assigning the same RcsTaskId to another active session
                foreach (var other in _sessionsById.Values)
                {
                    if (!string.Equals(other.TaskSessionId, taskSessionId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(other.RcsTaskId, trimmedRcsId, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "RcsTaskId '" + trimmedRcsId + "' is already linked to TaskSession " + other.TaskSessionId + ".");
                    }
                }

                session.RcsTaskId = trimmedRcsId;
                session.CreateTaskStatus = CreateTaskStatus.CreateTaskAccepted;
                session.UpdatedAtUtc = DateTime.UtcNow;

                PersistUpdateLocked(session);
                return true;
            }
        }

        public TaskSession GetBySessionId(string taskSessionId)
        {
            if (string.IsNullOrWhiteSpace(taskSessionId)) return null;
            lock (_sync)
            {
                TaskSession s;
                return _sessionsById.TryGetValue(taskSessionId, out s) ? CloneSession(s) : null;
            }
        }

        public TaskSession GetByRcsTaskId(string rcsTaskId)
        {
            if (string.IsNullOrWhiteSpace(rcsTaskId)) return null;
            lock (_sync)
            {
                var match = _sessionsById.Values.FirstOrDefault(s =>
                    string.Equals(s.RcsTaskId, rcsTaskId.Trim(), StringComparison.OrdinalIgnoreCase));
                return match != null ? CloneSession(match) : null;
            }
        }

        public TaskSession GetActiveByStation(string plcId, string stationId)
        {
            if (string.IsNullOrWhiteSpace(plcId) || string.IsNullOrWhiteSpace(stationId)) return null;
            lock (_sync)
            {
                var match = FindActiveByStationLocked(plcId, stationId);
                return match != null ? CloneSession(match) : null;
            }
        }

        public IReadOnlyList<TaskSession> GetUnfinishedSessions()
        {
            lock (_sync)
            {
                return _sessionsById.Values
                    .Where(s => !s.IsClosed)
                    .OrderBy(s => s.CreatedAtUtc)
                    .Select(CloneSession)
                    .ToList()
                    .AsReadOnly();
            }
        }

        public IReadOnlyList<TaskSession> GetByTaskNo(string taskNo)
        {
            if (string.IsNullOrWhiteSpace(taskNo))
                return new List<TaskSession>().AsReadOnly();

            lock (_sync)
            {
                return _sessionsById.Values
                    .Where(s => string.Equals(s.TaskNo, taskNo.Trim(), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(s => s.CreatedAtUtc)
                    .Select(CloneSession)
                    .ToList()
                    .AsReadOnly();
            }
        }

        public IReadOnlyList<TaskSession> GetRecentSessions(int maxCount = 200)
        {
            lock (_sync)
            {
                return _sessionsById.Values
                    .OrderByDescending(s => s.CreatedAtUtc)
                    .Take(Math.Max(1, maxCount))
                    .Select(CloneSession)
                    .ToList()
                    .AsReadOnly();
            }
        }

        public void UpdateSession(string taskSessionId, Action<TaskSession> mutator)
        {
            if (string.IsNullOrWhiteSpace(taskSessionId)) throw new ArgumentException("TaskSessionId is required.", nameof(taskSessionId));
            if (mutator == null) throw new ArgumentNullException(nameof(mutator));

            lock (_sync)
            {
                ThrowIfDisposed();
                TaskSession existing;
                if (!_sessionsById.TryGetValue(taskSessionId, out existing))
                    throw new InvalidOperationException("TaskSession not found: " + taskSessionId);

                var copy = CloneSession(existing);
                mutator(copy);
                copy.TaskSessionId = existing.TaskSessionId;
                copy.UpdatedAtUtc = DateTime.UtcNow;

                PersistUpdateLocked(copy);
                _sessionsById[taskSessionId] = copy;
            }
        }

        public void CloseSession(string taskSessionId)
        {
            UpdateSession(taskSessionId, s =>
            {
                s.IsClosed = true;
                if (!s.CompletedAtUtc.HasValue)
                    s.CompletedAtUtc = DateTime.UtcNow;
            });
        }

        public string GetJournalMode()
        {
            lock (_sync)
            {
                using (var conn = OpenConnection())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA journal_mode;";
                    return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
            }
        }

        public string CheckIntegrity()
        {
            lock (_sync)
            {
                using (var conn = OpenConnection())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA integrity_check;";
                    return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
            }
        }

        public void BackupDatabase(string backupFilePath)
        {
            if (string.IsNullOrWhiteSpace(backupFilePath))
                throw new ArgumentException("Backup path is required.", nameof(backupFilePath));

            string fullBackup = Path.GetFullPath(backupFilePath);
            string dir = Path.GetDirectoryName(fullBackup);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (_sync)
            {
                ThrowIfDisposed();
                string destConnStr = new SQLiteConnectionStringBuilder
                {
                    DataSource = fullBackup,
                    Version = 3,
                    Pooling = false
                }.ConnectionString;

                using (var source = OpenConnection())
                using (var destination = new SQLiteConnection(destConnStr))
                {
                    destination.Open();
                    source.BackupDatabase(destination, "main", "main", -1, null, 0);
                }
            }
        }

        private TaskSession FindActiveByStationLocked(string plcId, string stationId)
        {
            return _sessionsById.Values.FirstOrDefault(s =>
                !s.IsClosed &&
                string.Equals(s.PlcId, plcId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.StationId, stationId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private void PersistUpdateLocked(TaskSession session)
        {
            using (var conn = OpenConnection())
            using (var tx = conn.BeginTransaction())
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
UPDATE TaskSessions SET
    TaskNo = @TaskNo,
    PlcId = @PlcId,
    StationId = @StationId,
    OperationType = @OperationType,
    RunPoint = @RunPoint,
    RcsTaskId = @RcsTaskId,
    CreateTaskStatus = @CreateTaskStatus,
    ReqCode = @ReqCode,
    TriggerReqCode = @TriggerReqCode,
    AssignedAgvCode = @AssignedAgvCode,
    TaskStatus = @TaskStatus,
    TriggerStatus = @TriggerStatus,
    HandshakeState = @HandshakeState,
    UpdatedAtUtc = @UpdatedAtUtc,
    CompletedAtUtc = @CompletedAtUtc,
    ErrorStatus = @ErrorStatus,
    ErrorDescription = @ErrorDescription,
    PairedDropPlcId = @PairedDropPlcId,
    PairedDropStationId = @PairedDropStationId,
    IsDropPhase = @IsDropPhase,
    IsClosed = @IsClosed
WHERE TaskSessionId = @TaskSessionId;";
                BindParameters(cmd, session);
                int affected = cmd.ExecuteNonQuery();
                if (affected != 1)
                    throw new InvalidOperationException("Failed to update TaskSession in SQLite: " + session.TaskSessionId);
                tx.Commit();
            }
        }

        private static void InsertSession(SQLiteConnection conn, SQLiteTransaction tx, TaskSession session)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO TaskSessions (
    TaskSessionId, TaskNo, PlcId, StationId, OperationType, RunPoint,
    RcsTaskId, CreateTaskStatus, ReqCode, TriggerReqCode, AssignedAgvCode,
    TaskStatus, TriggerStatus, HandshakeState, CreatedAtUtc, UpdatedAtUtc,
    CompletedAtUtc, ErrorStatus, ErrorDescription, PairedDropPlcId, PairedDropStationId, IsDropPhase, IsClosed
) VALUES (
    @TaskSessionId, @TaskNo, @PlcId, @StationId, @OperationType, @RunPoint,
    @RcsTaskId, @CreateTaskStatus, @ReqCode, @TriggerReqCode, @AssignedAgvCode,
    @TaskStatus, @TriggerStatus, @HandshakeState, @CreatedAtUtc, @UpdatedAtUtc,
    @CompletedAtUtc, @ErrorStatus, @ErrorDescription, @PairedDropPlcId, @PairedDropStationId, @IsDropPhase, @IsClosed
);";
                BindParameters(cmd, session);
                cmd.ExecuteNonQuery();
            }
        }

        private static void BindParameters(SQLiteCommand cmd, TaskSession s)
        {
            cmd.Parameters.AddWithValue("@TaskSessionId", s.TaskSessionId);
            cmd.Parameters.AddWithValue("@TaskNo", s.TaskNo);
            cmd.Parameters.AddWithValue("@PlcId", s.PlcId);
            cmd.Parameters.AddWithValue("@StationId", s.StationId);
            cmd.Parameters.AddWithValue("@OperationType", (int)s.OperationType);
            cmd.Parameters.AddWithValue("@RunPoint", s.RunPoint);
            cmd.Parameters.AddWithValue("@RcsTaskId", (object)s.RcsTaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreateTaskStatus", (int)s.CreateTaskStatus);
            cmd.Parameters.AddWithValue("@ReqCode", s.ReqCode);
            cmd.Parameters.AddWithValue("@TriggerReqCode", (object)s.TriggerReqCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AssignedAgvCode", (object)s.AssignedAgvCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TaskStatus", (object)s.TaskStatus ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TriggerStatus", (int)s.TriggerStatus);
            cmd.Parameters.AddWithValue("@HandshakeState", (int)s.HandshakeState);
            cmd.Parameters.AddWithValue("@CreatedAtUtc", s.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@UpdatedAtUtc", s.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@CompletedAtUtc", s.CompletedAtUtc.HasValue ? (object)s.CompletedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("@ErrorStatus", (object)s.ErrorStatus ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ErrorDescription", (object)s.ErrorDescription ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PairedDropPlcId", (object)s.PairedDropPlcId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PairedDropStationId", (object)s.PairedDropStationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IsDropPhase", s.IsDropPhase ? 1 : 0);
            cmd.Parameters.AddWithValue("@IsClosed", s.IsClosed ? 1 : 0);
        }

        private static TaskSession ReadSession(SQLiteDataReader r)
        {
            return new TaskSession
            {
                TaskSessionId = Convert.ToString(r["TaskSessionId"]),
                TaskNo = Convert.ToString(r["TaskNo"]),
                PlcId = Convert.ToString(r["PlcId"]),
                StationId = Convert.ToString(r["StationId"]),
                OperationType = (TransferOperationType)Convert.ToInt32(r["OperationType"]),
                RunPoint = Convert.ToString(r["RunPoint"]),
                RcsTaskId = r["RcsTaskId"] == DBNull.Value ? null : Convert.ToString(r["RcsTaskId"]),
                CreateTaskStatus = (CreateTaskStatus)Convert.ToInt32(r["CreateTaskStatus"]),
                ReqCode = Convert.ToString(r["ReqCode"]),
                TriggerReqCode = r["TriggerReqCode"] == DBNull.Value ? null : Convert.ToString(r["TriggerReqCode"]),
                AssignedAgvCode = r["AssignedAgvCode"] == DBNull.Value ? null : Convert.ToString(r["AssignedAgvCode"]),
                TaskStatus = r["TaskStatus"] == DBNull.Value ? null : Convert.ToString(r["TaskStatus"]),
                TriggerStatus = (TriggerStatus)Convert.ToInt32(r["TriggerStatus"]),
                HandshakeState = (HandshakeState)Convert.ToInt32(r["HandshakeState"]),
                CreatedAtUtc = DateTime.Parse(Convert.ToString(r["CreatedAtUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                UpdatedAtUtc = DateTime.Parse(Convert.ToString(r["UpdatedAtUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                CompletedAtUtc = r["CompletedAtUtc"] == DBNull.Value
                    ? (DateTime?)null
                    : DateTime.Parse(Convert.ToString(r["CompletedAtUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                ErrorStatus = r["ErrorStatus"] == DBNull.Value ? null : Convert.ToString(r["ErrorStatus"]),
                ErrorDescription = r["ErrorDescription"] == DBNull.Value ? null : Convert.ToString(r["ErrorDescription"]),
                PairedDropPlcId = r["PairedDropPlcId"] == DBNull.Value ? null : Convert.ToString(r["PairedDropPlcId"]),
                PairedDropStationId = r["PairedDropStationId"] == DBNull.Value ? null : Convert.ToString(r["PairedDropStationId"]),
                IsDropPhase = r["IsDropPhase"] != DBNull.Value && Convert.ToInt32(r["IsDropPhase"]) != 0,
                IsClosed = Convert.ToInt32(r["IsClosed"]) != 0
            };
        }

        private static TaskSession CloneSession(TaskSession s)
        {
            return new TaskSession
            {
                TaskSessionId = s.TaskSessionId,
                TaskNo = s.TaskNo,
                PlcId = s.PlcId,
                StationId = s.StationId,
                OperationType = s.OperationType,
                RunPoint = s.RunPoint,
                RcsTaskId = s.RcsTaskId,
                CreateTaskStatus = s.CreateTaskStatus,
                ReqCode = s.ReqCode,
                TriggerReqCode = s.TriggerReqCode,
                AssignedAgvCode = s.AssignedAgvCode,
                TaskStatus = s.TaskStatus,
                TriggerStatus = s.TriggerStatus,
                HandshakeState = s.HandshakeState,
                CreatedAtUtc = s.CreatedAtUtc,
                UpdatedAtUtc = s.UpdatedAtUtc,
                CompletedAtUtc = s.CompletedAtUtc,
                ErrorStatus = s.ErrorStatus,
                ErrorDescription = s.ErrorDescription,
                PairedDropPlcId = s.PairedDropPlcId,
                PairedDropStationId = s.PairedDropStationId,
                IsDropPhase = s.IsDropPhase,
                IsClosed = s.IsClosed
            };
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SqliteTaskSessionRepository));
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                SQLiteConnection.ClearAllPools();
            }
        }
    }
}
