using System;
using System.Diagnostics;
using System.IO;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Infrastructure.Logging;
using AgvInterface.Tests.Framework;

namespace AgvInterface.Tests.UnitTests
{
    public static class AsyncRollingFileEventLoggerTests
    {
        public static void Run()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AgvInterfaceTests_Log_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TestNonBlockingBurstAndTokenMasking(tempDir);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestNonBlockingBurstAndTokenMasking(string dir)
        {
            var fixedDay = new DateTime(2026, 11, 27, 15, 10, 0, 123);
            using (var logger = new AsyncRollingFileEventLogger(dir, "agv_test"))
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++)
                {
                    logger.Log(new LogEvent
                    {
                        TimestampLocal = fixedDay.AddMilliseconds(i),
                        Level = EventLogLevel.Info,
                        OperationMode = OperationMode.Simulation,
                        TriggerMode = TriggerMode.Auto,
                        EventType = "IO_CHANGED",
                        PlcId = "EF-G",
                        StationId = "E1",
                        SignalName = "PLC_MissionRequest",
                        Address = "D1500",
                        DataType = "INT",
                        OldValue = "0",
                        NewValue = "1",
                        TaskSessionId = "SESS_" + i,
                        TaskNo = "PICK_01",
                        RcsTaskId = "RCS_" + i,
                        Result = "OK",
                        Description = "{\"tokenCode\":\"SECRET_ABC_999\",\"idx\":" + i + "}"
                    });
                }
                sw.Stop();
                Assert.IsTrue(sw.ElapsedMilliseconds < 1000, "Enqueuing 1000 log events must be non-blocking.");
                logger.Flush();
            }

            string expectedFile = Path.Combine(dir, "agv_test_2026-11-27.jsonl");
            Assert.IsTrue(File.Exists(expectedFile), "Daily rolling log file must exist.");

            string[] lines = File.ReadAllLines(expectedFile);
            Assert.AreEqual(1000, lines.Length, "All 1000 events must be flushed cleanly.");
            Assert.IsFalse(lines[0].Contains("SECRET_ABC_999"), "tokenCode must be masked.");
            Assert.IsTrue(lines[0].Contains("\"tokenCode\":\\\"******\\\"") || lines[0].Contains("******"), "Masked placeholder must be present.");
        }
    }
}
