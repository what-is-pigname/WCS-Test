using System;
using System.IO;
using AgvInterface.Core;
using AgvInterface.Infrastructure.Persistence;
using AgvInterface.Tests.Framework;

namespace AgvInterface.Tests.UnitTests
{
    public static class SqliteTaskSessionRepositoryTests
    {
        public static void Run()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AgvInterfaceTests_Sqlite_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TestWalAndCreateBeforeSendPersistence(tempDir);
                TestCrashRecoveryAndCreateTaskOutcomeUnknown(tempDir);
                TestSharedTaskNoAndActiveStationIsolation(tempDir);
                TestBackupAndIntegrity(tempDir);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestWalAndCreateBeforeSendPersistence(string dir)
        {
            string dbPath = Path.Combine(dir, "wal_test.db");
            using (var repo = new SqliteTaskSessionRepository(dbPath))
            {
                Assert.AreEqual("wal", repo.GetJournalMode().ToLowerInvariant(), "WAL mode must be enabled.");
                Assert.AreEqual("ok", repo.CheckIntegrity().ToLowerInvariant(), "DB integrity must be ok.");

                var s1 = repo.CreateSession("EF-G", "E1", "COMMON_01", TransferOperationType.Pick, "PT_E1_PICK", "REQ_001");
                Assert.AreEqual(CreateTaskStatus.CreateTaskPending, s1.CreateTaskStatus);
                Assert.AreEqual(TriggerStatus.NotTriggered, s1.TriggerStatus);

                Assert.IsTrue(repo.TryAttachRcsTaskId(s1.TaskSessionId, "RCS_UUID_100"));
                var fetched = repo.GetByRcsTaskId("RCS_UUID_100");
                Assert.IsNotNull(fetched);
                Assert.AreEqual(CreateTaskStatus.CreateTaskAccepted, fetched.CreateTaskStatus);
                Assert.AreEqual("E1", fetched.StationId);
            }
        }

        private static void TestCrashRecoveryAndCreateTaskOutcomeUnknown(string dir)
        {
            string dbPath = Path.Combine(dir, "crash_recovery.db");
            string s1Id;
            string s2Id;

            // Simulate running process before abrupt close/power loss
            using (var repo1 = new SqliteTaskSessionRepository(dbPath))
            {
                // Case 1: Timeout during genAgvSchedulingTask -> CreateTaskOutcomeUnknown without RcsTaskId
                var s1 = repo1.CreateSession("EF-G", "E1", "PICK_01", TransferOperationType.Pick, "PT_E1_PICK", "REQ_TIMEOUT_1");
                s1Id = s1.TaskSessionId;
                repo1.UpdateSession(s1Id, s =>
                {
                    s.CreateTaskStatus = CreateTaskStatus.CreateTaskOutcomeUnknown;
                    s.HandshakeState = HandshakeState.RecoveryRequired;
                    s.ErrorStatus = "RCS_API_TIMEOUT";
                    s.ErrorDescription = "Timeout waiting for genAgvSchedulingTask response";
                });

                // Case 2: Task running & Trigger waiting/unknown when app restarts
                var s2 = repo1.CreateSession("A2", "X2", "DROP_01", TransferOperationType.Drop, "PT_A22_DROP", "REQ_ACTIVE_2");
                s2Id = s2.TaskSessionId;
                repo1.TryAttachRcsTaskId(s2Id, "RCS_UUID_A22");
                repo1.UpdateSession(s2Id, s =>
                {
                    s.AssignedAgvCode = "22444";
                    s.TaskStatus = "2";
                    s.HandshakeState = HandshakeState.WaitingPlcReady;
                    s.TriggerStatus = TriggerStatus.TriggerOutcomeUnknown;
                    s.TriggerReqCode = "TRIG_REQ_99";
                });

                // Case 3: Closed session should NOT appear in GetUnfinishedSessions
                var s3 = repo1.CreateSession("EF-G", "G1", "PICK_01", TransferOperationType.Pick, "PT_G1_PICK", "REQ_DONE_3");
                repo1.TryAttachRcsTaskId(s3.TaskSessionId, "RCS_UUID_G1");
                repo1.UpdateSession(s3.TaskSessionId, s => s.HandshakeState = HandshakeState.Idle);
                repo1.CloseSession(s3.TaskSessionId);
            }

            // Re-open database in a fresh instance (simulating restart)
            using (var repo2 = new SqliteTaskSessionRepository(dbPath))
            {
                var unfinished = repo2.GetUnfinishedSessions();
                Assert.AreEqual(2, unfinished.Count, "Exactly 2 unfinished sessions must be recovered after restart.");

                var rec1 = repo2.GetBySessionId(s1Id);
                Assert.IsNotNull(rec1);
                Assert.AreEqual(CreateTaskStatus.CreateTaskOutcomeUnknown, rec1.CreateTaskStatus);
                Assert.AreEqual("REQ_TIMEOUT_1", rec1.ReqCode);
                Assert.AreEqual(HandshakeState.RecoveryRequired, rec1.HandshakeState);
                Assert.AreEqual(null, rec1.RcsTaskId);

                var rec2 = repo2.GetBySessionId(s2Id);
                Assert.IsNotNull(rec2);
                Assert.AreEqual("RCS_UUID_A22", rec2.RcsTaskId);
                Assert.AreEqual("22444", rec2.AssignedAgvCode);
                Assert.AreEqual(TriggerStatus.TriggerOutcomeUnknown, rec2.TriggerStatus);
                Assert.AreEqual("TRIG_REQ_99", rec2.TriggerReqCode);
                Assert.AreEqual(HandshakeState.WaitingPlcReady, rec2.HandshakeState);
            }
        }

        private static void TestSharedTaskNoAndActiveStationIsolation(string dir)
        {
            string dbPath = Path.Combine(dir, "shared_taskno.db");
            using (var repo = new SqliteTaskSessionRepository(dbPath))
            {
                var e1 = repo.CreateSession("EF-G", "E1", "SHARED_TASK_NO", TransferOperationType.Pick, "PT_E1", "REQ_E1");
                var a21 = repo.CreateSession("A2", "X1", "SHARED_TASK_NO", TransferOperationType.Pick, "PT_A21", "REQ_A21");
                repo.TryAttachRcsTaskId(e1.TaskSessionId, "RCS_E1");
                repo.TryAttachRcsTaskId(a21.TaskSessionId, "RCS_A21");

                var byTaskNo = repo.GetByTaskNo("SHARED_TASK_NO");
                Assert.AreEqual(2, byTaskNo.Count, "Multiple stations sharing TaskNo must be allowed.");

                // Prevent overwriting active session on same station
                bool threwDuplicateStation = false;
                try
                {
                    repo.CreateSession("EF-G", "E1", "OTHER_TASK", TransferOperationType.Drop, "PT_E1_D", "REQ_DUP");
                }
                catch (InvalidOperationException)
                {
                    threwDuplicateStation = true;
                }
                Assert.IsTrue(threwDuplicateStation, "Must block creating second active session on same station.");

                // Prevent cross-assigning same RcsTaskId to another session
                bool threwDuplicateRcsId = false;
                try
                {
                    repo.TryAttachRcsTaskId(a21.TaskSessionId, "RCS_E1");
                }
                catch (InvalidOperationException)
                {
                    threwDuplicateRcsId = true;
                }
                Assert.IsTrue(threwDuplicateRcsId, "Must block assigning same RcsTaskId to two sessions.");
            }
        }

        private static void TestBackupAndIntegrity(string dir)
        {
            string dbPath = Path.Combine(dir, "live.db");
            string backupPath = Path.Combine(dir, "backups", "live_backup.db");

            using (var repo = new SqliteTaskSessionRepository(dbPath))
            {
                var s = repo.CreateSession("EF-G", "G2", "TASK_G2", TransferOperationType.Drop, "PT_G2_DROP", "REQ_G2");
                repo.TryAttachRcsTaskId(s.TaskSessionId, "RCS_G2");
                repo.BackupDatabase(backupPath);
            }

            Assert.IsTrue(File.Exists(backupPath), "Backup file must exist.");
            using (var backupRepo = new SqliteTaskSessionRepository(backupPath))
            {
                Assert.AreEqual("ok", backupRepo.CheckIntegrity().ToLowerInvariant());
                var recovered = backupRepo.GetByRcsTaskId("RCS_G2");
                Assert.IsNotNull(recovered);
                Assert.AreEqual("G2", recovered.StationId);
            }
        }
    }
}
