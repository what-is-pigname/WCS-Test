using System;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Infrastructure;
using AgvInterface.Tests.Framework;

namespace AgvInterface.Tests.UnitTests
{
    public static class FoundationTests
    {
        public static void Run()
        {
            TestLinkedModulesWithoutModifyingDemos();
            TestTaskSessionDefaults();
            TestStateEnumsCompleteness();
            TestStationRunPointSeparation();
        }

        private static void TestLinkedModulesWithoutModifyingDemos()
        {
            string info = InfrastructureAssemblyInfo.VerifyLinkedModules();
            Assert.IsTrue(info.Contains("MitsubishiMc.Client.McClient"), "MitsubishiMc.Client must be linked.");
            Assert.IsTrue(info.Contains("Rcs2000.Client.Rcs2000Client"), "Rcs2000.Client must be linked.");
        }

        private static void TestTaskSessionDefaults()
        {
            var session = new TaskSession
            {
                TaskSessionId = Guid.NewGuid().ToString("N"),
                TaskNo = "COMMON_TASK_01",
                PlcId = "EF-G",
                StationId = "E1",
                OperationType = TransferOperationType.Pick,
                RunPoint = "PT_E1_PICK"
            };

            Assert.AreEqual(CreateTaskStatus.CreateTaskPending, session.CreateTaskStatus);
            Assert.AreEqual(TriggerStatus.NotTriggered, session.TriggerStatus);
            Assert.AreEqual(HandshakeState.TaskCreating, session.HandshakeState);
            Assert.IsFalse(session.IsClosed);
        }

        private static void TestStateEnumsCompleteness()
        {
            Assert.IsTrue(Enum.IsDefined(typeof(HandshakeState), HandshakeState.RecoveryRequired));
            Assert.IsTrue(Enum.IsDefined(typeof(CreateTaskStatus), CreateTaskStatus.CreateTaskOutcomeUnknown));
            Assert.IsTrue(Enum.IsDefined(typeof(TriggerStatus), TriggerStatus.TriggerOutcomeUnknown));
            Assert.IsTrue(Enum.IsDefined(typeof(PlcConnectionState), PlcConnectionState.CommunicationError));
        }

        private static void TestStationRunPointSeparation()
        {
            var cfg = new RcsTaskConfig();
            cfg.StationRunPoints.Add(new StationRunPointConfig
            {
                PlcId = "EF-G",
                StationId = "E1",
                PickRunPoint = "P_E1",
                DropRunPoint = "D_E1"
            });
            cfg.StationRunPoints.Add(new StationRunPointConfig
            {
                PlcId = "A2",
                StationId = "X1",
                PickRunPoint = "P_A21",
                DropRunPoint = "D_A21"
            });

            Assert.AreEqual(2, cfg.StationRunPoints.Count);
            Assert.AreEqual("Q1PICKcopy", cfg.SharedTaskTemplate);
        }
    }
}
