using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;
using AgvInterface.Core.Services;
using AgvInterface.Infrastructure.Callbacks;
using AgvInterface.Infrastructure.Configuration;
using AgvInterface.Infrastructure.Logging;
using AgvInterface.Infrastructure.Persistence;
using AgvInterface.Infrastructure.Simulation;

namespace AgvInterface.Tests.IntegrationTests
{
    /// <summary>
    /// End-to-end Stage 4 simulation integration tests covering:
    /// Pick/Drop full lifecycle, Auto & Manual Trigger, dual PLCs & all 8 stations,
    /// shared TaskNo, CreateTaskOutcomeUnknown, TriggerOutcomeUnknown, Callback duplicate/out-of-order/unmatched,
    /// PLC & RCS comm failure, restart & SQLite recovery, Type A (0/0) vs Type B (0/10 latch + Operator Reset),
    /// and strict AGV station-exit evidence enforcement vs TaskStatus=9 alone.
    /// </summary>
    internal static class FullSimulationIntegrationTests
    {
        public static void Run()
        {
            RunAsync().GetAwaiter().GetResult();
        }

        private static async Task RunAsync()
        {
            await TestPickAndDropEndToEndWithExitEvidenceGuardAsync();
            await TestManualTriggerAndAllEightStationsSharedTaskNoAsync();
            await TestOutcomeUnknownAndCallbackSafetyAsync();
            await TestFaultClassificationRecoveryAndCommsFailureAsync();
            await TestProcessRestartSqliteRecoveryAsync();
            await TestDualPhasePickDropRealStyleCallbacksAsync();
            await TestAutoPairRulesFifoAndZeroResetGuardAsync();
            await TestSafetyTimeoutAndRejectedCreateRulesAsync();
            await TestSingleTaskPerAgvGuardAsync();
        }

        private static async Task TestPickAndDropEndToEndWithExitEvidenceGuardAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto))
            {
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync(); // Baseline zero poll after startup connect

                // ─── 1. End-to-End PICK on EF-G / E1 (Auto Trigger + Exit Evidence Gate) ───
                rig.SimEfg.SetSimulatedWord(1500, 1); // E1 PLC_MissionRequest = 1 (Pick)
                await rig.PollAndStepAsync();

                var e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.WaitingAgvAssignment, "E1 must reach WaitingAgvAssignment.");
                Assert(!string.IsNullOrWhiteSpace(e1.ActiveRcsTaskId), "Expected RcsTaskId created.");
                string pickTaskId = e1.ActiveRcsTaskId;

                // Simulate AGV Assigned + Arrived + Move/WaitTrigger Callbacks
                rig.SimRcs.SimulateAgvAssigned(pickTaskId, "22444");
                await rig.PollAndStepAsync();
                Assert(rig.SimEfg.GetSimulatedWord(1601) == 1, "Expected Mission_Feedback(D1601)=1 for AGV 22444.");

                rig.SimRcs.SimulateAgvArrived(pickTaskId);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.WaitingPlcReady, "E1 must reach WaitingPlcReady.");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 1, "Expected AGV_Transfer(D1600)=1 (Request Pick).");

                // PLC sets ReadyTransfer=1 -> Auto Trigger fires ContinueTaskAsync
                rig.SimEfg.SetSimulatedWord(1501, 1);
                await rig.PollAndStepAsync();
                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.Transferring, "Expected Transferring after Auto Trigger.");
                Assert(e1.TriggerStatus == TriggerStatus.TriggerSent, "Expected TriggerSent.");

                // CRITICAL GATE CHECK: Simulate TaskStatus=9 + "release" callback WITHOUT station exit evidence!
                rig.SimRcs.SimulatePerformingTransfer(pickTaskId, TransferOperationType.Pick);
                rig.SimRcs.SimulateTaskCompleted(pickTaskId, includeExitEvidence: false);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.Transferring,
                    "MUST NOT leave Transferring on taskStatus=9 + release alone without verified station-exit evidence!");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 1,
                    "MUST NOT write AGV_Transfer=3 before AGV exits station zone!");

                // Now provide verified physical station exit signal via IAgvExitEvidenceProvider
                rig.SimRcs.SimulateAgvLeavesStation(pickTaskId);
                await rig.PollAndStepAsync();
                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.WaitingPlcCompleted, "Expected WaitingPlcCompleted after exit evidence.");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 3, "Expected AGV_Transfer(D1600)=3 (Pick Completed).");

                // PLC confirms PLC_MissionCompleted=2 -> Software clears 0/0, waits D1500=0 before next cycle
                rig.SimEfg.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();
                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.Idle && e1.AwaitMissionRequestZero,
                    "Expected Idle + AwaitMissionRequestZero=true while D1500 still equals 1.");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 0 && rig.SimEfg.GetSimulatedWord(1601) == 0,
                    "Expected 0/0 cleared on completion.");
                Assert(rig.SessionRepo.GetUnfinishedSessions().Count == 0, "Expected Pick session closed cleanly in SQLite.");

                // Polling again while D1500=1 MUST NOT start duplicate task
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("EF-G", "E1").HandshakeState == HandshakeState.Idle,
                    "AwaitMissionRequestZero must block re-triggering on held D1500=1.");

                // Clear E1 PLC to 0 -> AwaitMissionRequestZero clears -> trigger DROP cycle (D1500=2)
                rig.SimEfg.SetSimulatedWord(1500, 0);
                rig.SimEfg.SetSimulatedWord(1501, 0);
                rig.SimEfg.SetSimulatedWord(1502, 0);
                await rig.PollAndStepAsync();
                Assert(!rig.Coordinator.GetStatus("EF-G", "E1").AwaitMissionRequestZero, "AwaitMissionRequestZero must clear on D1500=0.");

                // ─── 2. End-to-End DROP on A2 / X1 ───
                rig.SimA2.SetSimulatedWord(1500, 2); // X1 Drop request
                await rig.PollAndStepAsync();
                var a2_1 = rig.Coordinator.GetStatus("A2", "X1");
                string dropTaskId = a2_1.ActiveRcsTaskId;
                Assert(!string.IsNullOrWhiteSpace(dropTaskId), "Expected Drop RcsTaskId on X1.");

                rig.SimRcs.SimulateAgvAssigned(dropTaskId, "22445");
                rig.SimRcs.SimulateAgvArrived(dropTaskId);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                Assert(rig.SimA2.GetSimulatedWord(1600) == 4 && rig.SimA2.GetSimulatedWord(1601) == 2,
                    "Expected X1 AGV_Transfer=4 (Drop) and Mission_Feedback=2 (AGV 22445).");

                rig.SimA2.SetSimulatedWord(1501, 2); // Ready for Drop
                await rig.PollAndStepAsync();
                rig.SimRcs.SimulatePerformingTransfer(dropTaskId, TransferOperationType.Drop);
                rig.SimRcs.SimulateAgvLeavesStation(dropTaskId, alsoCompleteTask: true);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                Assert(rig.SimA2.GetSimulatedWord(1600) == 6, "Expected AGV_Transfer=6 (Drop Completed).");
                rig.SimA2.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X1").HandshakeState == HandshakeState.Idle, "X1 Drop returned to Idle.");
                Assert(rig.SimA2.GetSimulatedWord(1600) == 0 && rig.SimA2.GetSimulatedWord(1601) == 0, "A2-1 cleared 0/0.");
            }
        }

        private static async Task TestManualTriggerAndAllEightStationsSharedTaskNoAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Manual))
            {
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync(); // Baseline zero poll after startup connect

                // Configure ALL 8 stations to use the EXACT SAME Pick TaskNo (testing no cross-station blocking!)
                rig.RcsConfig.Pick.TaskNo = "SHARED_TASK_NO_01";

                // 1. In Manual Mode, setting PLC D1500=1 does NOT auto-create RCS task
                rig.SimEfg.SetSimulatedWord(1500, 1);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("EF-G", "E1").HandshakeState == HandshakeState.Idle,
                    "Manual mode must NOT auto-dispatch task when D1500=1.");

                // 2. Manual Start across all 8 stations on both PLCs simultaneously with shared TaskNo
                var allStations = rig.IoConfig.Stations.OrderBy(s => s.SortOrder).ToList();
                Assert(allStations.Count == 8, "Expected 8 stations across 2 PLCs.");

                foreach (var st in allStations)
                {
                    bool started = await rig.Coordinator.ManualStartOperationAsync(st.PlcId, st.StationId, TransferOperationType.Pick);
                    Assert(started, "Failed manual start on " + st.PlcId + "/" + st.StationId);
                }

                var sessions = rig.SessionRepo.GetUnfinishedSessions();
                Assert(sessions.Count == 8, "Expected 8 simultaneous active SQLite sessions.");
                Assert(sessions.Select(s => s.RcsTaskId).Distinct().Count() == 8, "All 8 stations must receive distinct RcsTaskIds.");
                Assert(sessions.All(s => s.TaskNo == "SHARED_TASK_NO_01"), "All 8 stations share identical TaskNo.");

                // Progress all 8 through Arrival -> PLC Ready
                var baseReqAddrs = new[] { 1500, 1510, 1520, 1530 };
                foreach (var s in sessions)
                {
                    rig.SimRcs.SimulateAgvAssigned(s.RcsTaskId, "22444");
                    rig.SimRcs.SimulateAgvArrived(s.RcsTaskId);
                }
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                for (int i = 0; i < 4; i++)
                {
                    rig.SimEfg.SetSimulatedWord(baseReqAddrs[i] + 1, 1);
                    rig.SimA2.SetSimulatedWord(baseReqAddrs[i] + 1, 1);
                }
                await rig.PollAndStepAsync();

                // Verify Manual Mode waits at WaitingPlcReady without auto-triggering
                Assert(allStations.All(st => rig.Coordinator.GetStatus(st.PlcId, st.StationId).HandshakeState == HandshakeState.WaitingPlcReady),
                    "Manual mode must wait at WaitingPlcReady until Operator triggers.");

                // Operator manually triggers all 8 stations independently
                foreach (var st in allStations)
                {
                    var trig = await rig.Coordinator.ManualTriggerStationAsync(st.PlcId, st.StationId);
                    Assert(trig.IsTriggered, "Manual trigger failed on " + st.StationId + ": " + trig.Message);
                }

                // Complete all 8
                foreach (var s in sessions)
                {
                    rig.SimRcs.SimulateAgvLeavesStation(s.RcsTaskId, alsoCompleteTask: true);
                }
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                for (int i = 0; i < 4; i++)
                {
                    rig.SimEfg.SetSimulatedWord(baseReqAddrs[i] + 2, 2);
                    rig.SimA2.SetSimulatedWord(baseReqAddrs[i] + 2, 2);
                }
                await rig.PollAndStepAsync();

                Assert(allStations.All(st => rig.Coordinator.GetStatus(st.PlcId, st.StationId).HandshakeState == HandshakeState.Idle),
                    "All 8 stations must return to Idle cleanly.");
                Assert(rig.SessionRepo.GetUnfinishedSessions().Count == 0, "All 8 sessions must close in SQLite.");
            }
        }

        private static async Task TestOutcomeUnknownAndCallbackSafetyAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto))
            {
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync(); // Baseline zero poll after startup connect

                // ─── 1. CreateTaskOutcomeUnknown (timeout -> no retry, keep SQLite session) ───
                rig.SimRcs.SimulateCreateTaskTimeout = true;
                rig.SimRcs.GhostAcceptCreateOnTimeout = true;
                rig.SimEfg.SetSimulatedWord(1500, 1); // E1
                await rig.PollAndStepAsync();

                var e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.RecoveryRequired &&
                       e1.CreateTaskStatus == CreateTaskStatus.CreateTaskOutcomeUnknown,
                    "Expected CreateTaskOutcomeUnknown -> RecoveryRequired.");
                var stuckSession = rig.SessionRepo.GetActiveByStation("EF-G", "E1");
                Assert(stuckSession != null && !stuckSession.IsClosed && stuckSession.CreateTaskStatus == CreateTaskStatus.CreateTaskOutcomeUnknown,
                    "SQLite session MUST remain open with CreateTaskOutcomeUnknown.");

                // Clear timeout Fault on E1 via Operator Reset
                rig.SimRcs.SimulateCreateTaskTimeout = false;
                rig.SimEfg.SetSimulatedWord(1500, 0);
                await rig.PollAndStepAsync();
                Assert(await rig.Coordinator.OperatorResetStationAsync("EF-G", "E1"), "Expected OperatorReset clears CreateTaskOutcomeUnknown.");

                // ─── 2. TriggerOutcomeUnknown + Query + Transfer Callback Reconciliation ───
                rig.SimEfg.SetSimulatedWord(1510, 1); // E2 Pick
                await rig.PollAndStepAsync();
                var e2 = rig.Coordinator.GetStatus("EF-G", "E2");
                string e2TaskId = e2.ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(e2TaskId, "22444");
                rig.SimRcs.SimulateAgvArrived(e2TaskId);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                rig.SimRcs.SimulateContinueTaskTimeout = true;
                rig.SimRcs.GhostAcceptContinueOnTimeout = true;
                rig.SimEfg.SetSimulatedWord(1511, 1); // Ready
                await rig.PollAndStepAsync();

                e2 = rig.Coordinator.GetStatus("EF-G", "E2");
                Assert(e2.TriggerStatus == TriggerStatus.TriggerOutcomeUnknown &&
                       e2.HandshakeState == HandshakeState.RecoveryRequired,
                    "Expected TriggerOutcomeUnknown without auto-retry.");

                // Callback Duplicate, OutOfOrder, Unmatched before reconciliation
                rig.SimRcs.EmitCustomCallback(null, "Move", "POS_NONE", "UNK_NO_TASK");
                rig.SimRcs.EmitCustomCallback("NON_EXISTENT_RCS_999", "Move", "POS_NONE", "UNK_TASK");
                rig.SimRcs.EmitCustomCallback(e2TaskId, "Move", "RP_E2", "DUP_REQ_1");
                rig.SimRcs.EmitCustomCallback(e2TaskId, "Move", "RP_E2", "DUP_REQ_1");
                await rig.WaitCallbackQueueAsync();

                Assert(rig.Logs.Any(l => l.EventType == "CALLBACK_UNMATCHED"), "Expected CALLBACK_UNMATCHED log.");
                Assert(rig.Logs.Any(l => l.EventType == "CALLBACK_DUPLICATE_IGNORED"), "Expected CALLBACK_DUPLICATE_IGNORED log.");

                // Reconcile TriggerOutcomeUnknown via transfer callback ("tranfer")
                rig.SimRcs.SimulateContinueTaskTimeout = false;
                rig.SimRcs.SimulatePerformingTransfer(e2TaskId, TransferOperationType.Pick);
                await rig.WaitCallbackQueueAsync();
                e2 = rig.Coordinator.GetStatus("EF-G", "E2");
                Assert(e2.TriggerStatus == TriggerStatus.TriggerSent && e2.HandshakeState == HandshakeState.Transferring,
                    "Expected TriggerOutcomeUnknown reconciled by verified transfer callback.");

                // Out-of-order late "Move" AFTER Transferring must be ignored!
                rig.SimRcs.EmitCustomCallback(e2TaskId, "Move", "RP_E2", "LATE_MOVE_NEW_REQ");
                await rig.WaitCallbackQueueAsync();
                Assert(rig.Logs.Any(l => l.EventType == "CALLBACK_OUT_OF_ORDER_IGNORED"),
                    "Expected CALLBACK_OUT_OF_ORDER_IGNORED log.");
                Assert(rig.Coordinator.GetStatus("EF-G", "E2").HandshakeState == HandshakeState.Transferring,
                    "Late Move callback must NOT regress Transferring state.");
            }
        }

        private static async Task TestFaultClassificationRecoveryAndCommsFailureAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto))
            {
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync(); // Baseline zero poll after startup connect

                // ─── 1. Type A: PLC Evaluation Failed (D1502=1 -> writes 0/0, NEVER writes 10!) ───
                rig.SimEfg.SetSimulatedWord(1500, 1); // E1
                await rig.PollAndStepAsync();
                string taskA = rig.Coordinator.GetStatus("EF-G", "E1").ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(taskA, "22444");
                rig.SimRcs.SimulateAgvArrived(taskA);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                rig.SimEfg.SetSimulatedWord(1501, 1);
                await rig.PollAndStepAsync();
                rig.SimRcs.SimulateAgvLeavesStation(taskA, alsoCompleteTask: true);
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                rig.SimEfg.SetSimulatedWord(1502, 1); // PLC Evaluation Failed!
                await rig.PollAndStepAsync();

                var e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.HandshakeState == HandshakeState.Idle && !e1.FaultLatched, "Type A must clear to Idle (not FaultLatched).");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 0 && rig.SimEfg.GetSimulatedWord(1601) == 0,
                    "Type A MUST write D1600=0, D1601=0 (NEVER Mission_Feedback=10).");
                Assert(rig.Logs.Any(l => l.EventType == "PLC_EVALUATION_FAILED_TYPE_A"), "Expected Type A log.");

                // ─── 2. Type B: AGV/Software Fault Latch (0/10) + Operator Reset ───
                rig.SimA2.SetSimulatedWord(1510, 1); // X2 Pick
                await rig.PollAndStepAsync();
                string taskB = rig.Coordinator.GetStatus("A2", "X2").ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(taskB, "22444");
                await rig.PollAndStepAsync();

                // While Executing ("2"), Operator Reset must be rejected!
                bool resetWhileRunning = await rig.Coordinator.OperatorResetStationAsync("A2", "X2");
                Assert(!resetWhileRunning, "Operator Reset must reject while RCS Task is Executing.");

                // Task Failed -> Type B Fault Latched (0/10)
                rig.SimRcs.SimulateTaskFailed(taskB, "Bumper fault");
                await rig.PollAndStepAsync();

                var a2_2 = rig.Coordinator.GetStatus("A2", "X2");
                Assert(a2_2.HandshakeState == HandshakeState.ErrorFaulted && a2_2.FaultLatched, "Expected ErrorFaulted + FaultLatched.");
                Assert(rig.SimA2.GetSimulatedWord(1610) == 0 && rig.SimA2.GetSimulatedWord(1611) == 10,
                    "Type B MUST latch D1610=0, D1611=10.");

                // Even if PLC sets Completed=2 later, Fault Latched MUST persist until Operator Reset
                rig.SimA2.SetSimulatedWord(1512, 2);
                await rig.PollAndStepAsync();
                Assert(rig.SimA2.GetSimulatedWord(1611) == 10 && rig.Coordinator.GetStatus("A2", "X2").FaultLatched,
                    "PLC_MissionCompleted must NOT clear latched AGV/Software Fault.");

                // Valid Operator Reset clears 0/0 -> Idle
                rig.SimA2.SetSimulatedWord(1510, 0);
                rig.SimA2.SetSimulatedWord(1512, 0);
                await rig.PollAndStepAsync();
                Assert(await rig.Coordinator.OperatorResetStationAsync("A2", "X2"), "Valid Operator Reset must succeed.");
                Assert(rig.SimA2.GetSimulatedWord(1611) == 0 && rig.Coordinator.GetStatus("A2", "X2").HandshakeState == HandshakeState.Idle,
                    "Operator Reset must restore D1611=0 and Idle.");

                // ─── 3. PLC Communication Failure isolation + RCS Communication Failure ───
                rig.SimEfg.SimulateConnectionFailure = true;
                await rig.Monitor.DisconnectPlcAsync("EF-G");
                rig.SimRcs.SimulateApiDisconnected = true;

                rig.SimA2.SetSimulatedWord(1520, 1); // X3 tries Pick while RCS is disconnected -> RecoveryRequired (CreateTaskOutcomeUnknown)
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X3").HandshakeState == HandshakeState.RecoveryRequired,
                    "RCS disconnected during CreateTask must enter RecoveryRequired cleanly without crashing polling.");
            }
        }

        private static async Task TestProcessRestartSqliteRecoveryAsync()
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "AgvStage4_Restart_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sharedDir);

            try
            {
                string savedRcsTaskId;
                string savedSessionId;

                // Boot #1: Start Pick on E1 and leave it unfinished in WaitingPlcReady
                using (var rig1 = new SimulationRig(TriggerMode.Auto, sharedDir))
                {
                    await rig1.ConnectBothPlcsAsync();
                    await rig1.PollAndStepAsync(); // Baseline zero poll after initial connect
                    rig1.SimEfg.SetSimulatedWord(1500, 1);
                    await rig1.PollAndStepAsync();

                    var e1 = rig1.Coordinator.GetStatus("EF-G", "E1");
                    savedRcsTaskId = e1.ActiveRcsTaskId;
                    savedSessionId = e1.ActiveTaskSessionId;

                    rig1.SimRcs.SimulateAgvAssigned(savedRcsTaskId, "22444");
                    rig1.SimRcs.SimulateAgvArrived(savedRcsTaskId);
                    await rig1.WaitCallbackQueueAsync();
                    await rig1.PollAndStepAsync();

                    Assert(rig1.Coordinator.GetStatus("EF-G", "E1").HandshakeState == HandshakeState.WaitingPlcReady,
                        "Expected E1 in WaitingPlcReady before restart.");
                }

                // Boot #2: Fresh instances pointing to same SQLite DB -> MUST recover as RECOVERY_REQUIRED!
                using (var rig2 = new SimulationRig(TriggerMode.Auto, sharedDir))
                {
                    await rig2.ConnectBothPlcsAsync();
                    // Simulate PLC still retaining D1500=1 and D1600=1 across power restart
                    rig2.SimEfg.SetSimulatedWord(1500, 1);
                    rig2.SimEfg.SetSimulatedWord(1600, 1);
                    await rig2.PollAndStepAsync();

                    var restored = rig2.Coordinator.GetStatus("EF-G", "E1");
                    Assert(restored.HandshakeState == HandshakeState.RecoveryRequired,
                        "Expected E1 in RecoveryRequired after restart with unfinished SQLite session.");
                    Assert(restored.ActiveTaskSessionId == savedSessionId && restored.ActiveRcsTaskId == savedRcsTaskId,
                        "Expected TaskSessionId and RcsTaskId preserved across restart.");
                    Assert(rig2.SessionRepo.GetUnfinishedSessions().Count == 1,
                        "No duplicate session may be created during restart recovery.");
                }
            }
            finally
            {
                try { Directory.Delete(sharedDir, true); } catch { }
            }
        }

        private static async Task TestDualPhasePickDropRealStyleCallbacksAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync();

                // Pair E1 (Pick=1, D1500) + G1 (Drop=2, D1520) via Manual Dual-Phase
                rig.SimEfg.SetSimulatedWord(1500, 1);
                rig.SimEfg.SetSimulatedWord(1520, 2);
                await rig.PollAndStepAsync();
                bool started = await rig.Coordinator.ManualStartDualPhaseAsync(
                    "EF-G", "E1", TransferOperationType.Pick, "Q1PICKcopy", "SIM_RP_E1_PICK,SIM_RP_G1_DROP", "22444", "", "EF-G", "G1");
                Assert(started, "ManualStartDualPhaseAsync must start E1->G1.");

                var e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.IsDualPhase && !e1.IsDropPhase, "E1 must be DualPhase Phase 1.");
                Assert(e1.PairedDropPlcId == "EF-G" && e1.PairedDropStationId == "G1", "E1 must pair with G1.");
                string taskId = e1.ActiveRcsTaskId;
                string sessionId = e1.ActiveTaskSessionId;
                Assert(!string.IsNullOrWhiteSpace(taskId), "Dual-Phase taskId must be created.");

                // 1) AGV assigned & readytopick callback (seq 1)
                rig.SimRcs.SimulateAgvAssigned(taskId, "22444");
                await rig.PollAndStepAsync();
                rig.CallbackListener.EnqueueSimulatedHttpPost(
                    "{\"reqCode\":\"cb1\",\"taskCode\":\"" + taskId + "\",\"robotCode\":\"22444\",\"method\":\"readytopick\",\"taskStatus\":\"2\"}",
                    "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                Assert(rig.SimEfg.GetSimulatedWord(1600) == 1, "E1 AGV_Transfer must be 1 after readytopick.");

                // 2) PLC Ready on E1 (D1501=1) -> Trigger #1
                rig.SimEfg.SetSimulatedWord(1501, 1);
                await rig.PollAndStepAsync();
                e1 = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1.TriggerStatus == TriggerStatus.TriggerSent, "Trigger #1 must be sent on E1.");
                Assert(e1.HandshakeState == HandshakeState.Transferring, "E1 must enter Transferring after Trigger #1.");

                // 3) Step-2 'pickdone' (after Trigger #1, before 'readytodrop') -> E1 Pick Done (AGV_Transfer=3), G1 still Idle
                rig.CallbackListener.EnqueueSimulatedHttpPost(
                    "{\"reqCode\":\"cb2\",\"taskCode\":\"" + taskId + "\",\"robotCode\":\"22444\",\"method\":\"pickdone\",\"taskStatus\":\"2\"}",
                    "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                Assert(rig.SimEfg.GetSimulatedWord(1600) == 3, "E1 AGV_Transfer must be 3 after step-2 pickdone.");
                Assert(rig.SimEfg.GetSimulatedWord(1620) == 0, "G1 AGV_Transfer must still be 0 before readytodrop.");

                // 4) E1 PLC_MissionCompleted=2 (D1502=2) while AGV is en route -> clears E1 0/0, TaskSession stays OPEN
                rig.SimEfg.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 0 && rig.SimEfg.GetSimulatedWord(1601) == 0, "E1 must clear 0/0.");
                var activeSession = rig.SessionManager.GetBySessionId(sessionId);
                Assert(activeSession != null && !activeSession.IsClosed, "TaskSession MUST remain open after Phase 1 Pick completes.");

                // 5) Step-5 'readytodrop' callback -> AGV arrived at Drop -> G1 activates Phase 2 (AGV_Transfer=4)
                rig.CallbackListener.EnqueueSimulatedHttpPost(
                    "{\"reqCode\":\"cb3\",\"taskCode\":\"" + taskId + "\",\"robotCode\":\"22444\",\"method\":\"readytodrop\",\"taskStatus\":\"2\"}",
                    "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                Assert(rig.SimEfg.GetSimulatedWord(1620) == 4, "G1 AGV_Transfer must be 4 in Phase 2.");
                var g1 = rig.Coordinator.GetStatus("EF-G", "G1");
                Assert(g1.IsDualPhase && g1.IsDropPhase, "G1 must be active in Phase 2 Drop.");

                // 6) G1 PLC_ReadyTransfer=2 (D1521=2) -> Trigger #2
                rig.SimEfg.SetSimulatedWord(1521, 2);
                await rig.PollAndStepAsync();
                g1 = rig.Coordinator.GetStatus("EF-G", "G1");
                Assert(g1.TriggerStatus == TriggerStatus.TriggerSent, "Trigger #2 must be sent on G1.");
                Assert(g1.HandshakeState == HandshakeState.Transferring, "G1 must enter Transferring after Trigger #2.");

                // 7) Step-8 'free' (or 'release') callback -> G1 writes AGV_Transfer=6
                rig.CallbackListener.EnqueueSimulatedHttpPost(
                    "{\"reqCode\":\"cb4\",\"taskCode\":\"" + taskId + "\",\"robotCode\":\"22444\",\"method\":\"free\",\"taskStatus\":\"9\"}",
                    "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                Assert(rig.SimEfg.GetSimulatedWord(1620) == 6, "G1 AGV_Transfer must be 6 after step-8 release.");

                // 8) G1 PLC_MissionCompleted=2 (D1522=2) -> clears G1 0/0 and CLOSES TaskSession
                rig.SimEfg.SetSimulatedWord(1522, 2);
                await rig.PollAndStepAsync();
                Assert(rig.SimEfg.GetSimulatedWord(1620) == 0 && rig.SimEfg.GetSimulatedWord(1621) == 0, "G1 must clear 0/0.");
                var closedSession = rig.SessionManager.GetBySessionId(sessionId);
                Assert(closedSession != null && closedSession.IsClosed, "TaskSession MUST close after Phase 2 Drop completes.");
            }
        }

        private static async Task TestAutoPairRulesFifoAndZeroResetGuardAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                rig.RcsConfig.Pick.AgvCode = string.Empty; // Multi-AGV mode for parallel group test
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync();

                // 1) Cross-group mismatch AND same-zone (QC-to-QC) MUST NOT pair or create single-station task:
                // X1 (Group 1 Pick=1, A2 D1500) + G1 (Group 2 Drop=2, EF-G D1520) + E2 (Group 1 Drop=2, wait -> test E1+E2 first!)
                // First test: X1 (Group 1 Pick=1, A2 D1500) + G1 (Group 2 Drop=2, EF-G D1520) + G2 (Group 2 Pick=1, EF-G D1530)
                rig.SimA2.SetSimulatedWord(1500, 1);
                rig.SimEfg.SetSimulatedWord(1520, 2);
                rig.SimEfg.SetSimulatedWord(1530, 1);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X1").HandshakeState == HandshakeState.Idle,
                    "X1 (Group 1) MUST NOT pair with G1 (Group 2) and MUST NOT dispatch single-station task.");
                Assert(rig.Coordinator.GetStatus("EF-G", "G1").HandshakeState == HandshakeState.Idle &&
                       rig.Coordinator.GetStatus("EF-G", "G2").HandshakeState == HandshakeState.Idle,
                    "G1 (QC) and G2 (QC) MUST NOT pair with each other even though both are Group 2.");
                rig.SimEfg.SetSimulatedWord(1530, 0);
                await rig.PollAndStepAsync();

                // 2) Turn on E2 (Group 1 Drop=2, EF-G D1510) -> X1 (Group 1 Pick) pairs with E2 even though G1 was earlier!
                rig.SimEfg.SetSimulatedWord(1510, 2);
                await rig.PollAndStepAsync();
                var x1 = rig.Coordinator.GetStatus("A2", "X1");
                Assert(x1.IsDualPhase && x1.PairedDropPlcId == "EF-G" && x1.PairedDropStationId == "E2",
                    "X1 MUST pair with E2 (same Group 1) even though G1 turned on earlier.");

                // 3) Parallel Group 2 + Reverse direction Test:
                // X3 (Group 2 Pick=1, A2 D1520) turns on -> pairs immediately with waiting G1 (Group 2 Drop=2)
                rig.SimA2.SetSimulatedWord(1520, 1);
                await rig.PollAndStepAsync();
                var x3 = rig.Coordinator.GetStatus("A2", "X3");
                Assert(x3.IsDualPhase && x3.PairedDropPlcId == "EF-G" && x3.PairedDropStationId == "G1",
                    "Group 2 (X3 -> G1) MUST run in parallel with Group 1 (X1 -> E2).");

                // 4) Reverse direction in Group 1: E1 Pick=1 (EF-G D1500) + X2 Drop=2 (A2 D1510)
                rig.SimEfg.SetSimulatedWord(1500, 1);
                rig.SimA2.SetSimulatedWord(1510, 2);
                await rig.PollAndStepAsync();
                var e1Rev = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1Rev.IsDualPhase && e1Rev.PairedDropPlcId == "A2" && e1Rev.PairedDropStationId == "X2",
                    "Reverse Group 1 (E1 Pick -> X2 Drop) MUST auto-pair.");

                // 5) Verify Point Lock: turn on X4 Pick=1 (Group 2) + clear nothing on G1 -> G1 is already reserved by X3, must NOT double-pair!
                rig.SimA2.SetSimulatedWord(1530, 1);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X4").HandshakeState == HandshakeState.Idle,
                    "X4 must wait because G1 is already locked as Drop target of X3 and G2 is 0.");

                // 6) Verify Strict Zero Guard (MissionCompleted == 0 && MissionRequest == 0) on X1 after Pick exit:
                string task1 = x1.ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(task1, "22444");
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"az1\",\"taskCode\":\"" + task1 + "\",\"robotCode\":\"22444\",\"method\":\"readytopick\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                rig.SimA2.SetSimulatedWord(1501, 1); // Trigger #1
                await rig.PollAndStepAsync();
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"az2\",\"taskCode\":\"" + task1 + "\",\"robotCode\":\"22444\",\"method\":\"pickdone\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                Assert(rig.SimA2.GetSimulatedWord(1600) == 3, "X1 AGV_Transfer must be 3.");

                // X1 sets MissionRequest=0 FIRST, but leaves MissionCompleted=2 -> MUST stay AwaitMissionRequestZero!
                rig.SimA2.SetSimulatedWord(1500, 0);
                rig.SimA2.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X1").AwaitMissionRequestZero,
                    "AwaitMissionRequestZero MUST remain true while PLC_MissionCompleted is still 2.");

                // Even if PLC turns on MissionRequest=1 while MissionCompleted is still 2, MUST NOT accept!
                rig.SimA2.SetSimulatedWord(1500, 1);
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("A2", "X1").AwaitMissionRequestZero,
                    "MUST reject MissionRequest=1 while PLC_MissionCompleted is still non-zero.");

                // Now PLC drops BOTH MissionCompleted=0 and MissionRequest=0 -> AwaitMissionRequestZero clears!
                rig.SimA2.SetSimulatedWord(1500, 0);
                rig.SimA2.SetSimulatedWord(1502, 0);
                await rig.PollAndStepAsync();
                Assert(!rig.Coordinator.GetStatus("A2", "X1").AwaitMissionRequestZero,
                    "AwaitMissionRequestZero MUST clear once both MissionCompleted==0 and MissionRequest==0.");
            }

            // 7) ConfirmRecoverySafeAsync in Auto Mode: PLC already had Request=1/2 on startup -> RecoveryRequired -> Confirm -> Auto pairs without PLC reset!
            using (var rigRec = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                rigRec.SimEfg.SetSimulatedWord(1510, 1); // E2 Pick=1 already ON before connect (Group 1)
                rigRec.SimA2.SetSimulatedWord(1500, 2);  // X1 Drop=2 already ON before connect (Group 1)
                await rigRec.ConnectBothPlcsAsync();
                await rigRec.PollAndStepAsync();

                Assert(rigRec.Coordinator.GetStatus("EF-G", "E2").HandshakeState == HandshakeState.RecoveryRequired,
                    "E2 must enter RecoveryRequired when Request=1 is already ON at connect.");
                Assert(rigRec.Coordinator.GetStatus("A2", "X1").HandshakeState == HandshakeState.RecoveryRequired,
                    "X1 must enter RecoveryRequired when Request=2 is already ON at connect.");

                bool okE2 = await rigRec.Coordinator.ConfirmRecoverySafeAsync("EF-G", "E2");
                bool okX1 = await rigRec.Coordinator.ConfirmRecoverySafeAsync("A2", "X1");
                Assert(okE2 && okX1, "ConfirmRecoverySafeAsync must succeed for both stations.");

                await rigRec.PollAndStepAsync();
                var e2Rec = rigRec.Coordinator.GetStatus("EF-G", "E2");
                Assert(e2Rec.IsDualPhase && e2Rec.PairedDropStationId == "X1" && !string.IsNullOrWhiteSpace(e2Rec.ActiveRcsTaskId),
                    "Auto MUST immediately pair E2 -> X1 after ConfirmRecoverySafeAsync without resetting PLC Request.");
            }
        }

        private static async Task TestSafetyTimeoutAndRejectedCreateRulesAsync()
        {
            // 1) PLC_MissionCompleted=1 AFTER Trigger (Transferring) -> MUST block 0/10 + raise SafetyAlertRaised (NOT clear 0/0)!
            using (var rig = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                Assert(rig.IoConfig.AgvWaitTimeoutSec == 30 && rig.IoConfig.PlcWaitTimeoutSec == 10,
                    "Default Excel timeouts must be 30s (AGV) and 10s (PLC).");

                SafetyAlertEventArgs raisedSafety = null;
                rig.Coordinator.SafetyAlertRaised += ev => raisedSafety = ev;

                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync();

                rig.SimEfg.SetSimulatedWord(1500, 1); // E1 Pick (Group 1)
                rig.SimA2.SetSimulatedWord(1510, 2);  // X2 Drop (Group 1)
                await rig.PollAndStepAsync();

                string taskId = rig.Coordinator.GetStatus("EF-G", "E1").ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(taskId, "22444");
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"sf1\",\"taskCode\":\"" + taskId + "\",\"robotCode\":\"22444\",\"method\":\"readytopick\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();

                rig.SimEfg.SetSimulatedWord(1501, 1); // Trigger #1 -> Transferring
                await rig.PollAndStepAsync();
                Assert(rig.Coordinator.GetStatus("EF-G", "E1").HandshakeState == HandshakeState.Transferring,
                    "E1 must be Transferring after Trigger #1.");

                // Now PLC raises MissionCompleted=1 while AGV is inside station!
                rig.SimEfg.SetSimulatedWord(1502, 1);
                await rig.PollAndStepAsync();
                var e1Fault = rig.Coordinator.GetStatus("EF-G", "E1");
                Assert(e1Fault.HandshakeState == HandshakeState.ErrorFaulted && e1Fault.FaultLatched,
                    "PLC_MissionCompleted=1 after Trigger MUST FaultLatch (0/10) instead of canceling to 0/0.");
                Assert(rig.SimEfg.GetSimulatedWord(1600) == 0 && rig.SimEfg.GetSimulatedWord(1601) == 10,
                    "E1 must write 0/10 when PLC reports Fail after Trigger.");
                Assert(raisedSafety != null && raisedSafety.StationId == "E1",
                    "SafetyAlertRaised event must fire when PLC fails inside station.");

                // Force reset from Dashboard block -> must clear 0/0 and close session cleanly!
                bool resetOk = await rig.Coordinator.OperatorResetStationAsync("EF-G", "E1", forceCancelIfExecuting: true);
                Assert(resetOk, "Force OperatorResetStationAsync must succeed after safety confirmation.");
                Assert(rig.Coordinator.GetStatus("EF-G", "E1").HandshakeState == HandshakeState.Idle,
                    "E1 must return to Idle after force reset.");
            }

            // 2) CreateTask rejected -> closes SQLite session (no startup recovery phantom) + restores Drop + fires CreateTaskRejectedAlert
            using (var rigRej = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                CreateTaskRejectedAlertEventArgs rejectedAlert = null;
                rigRej.Coordinator.CreateTaskRejectedAlert += ev => rejectedAlert = ev;

                await rigRej.ConnectBothPlcsAsync();
                await rigRej.PollAndStepAsync();

                rigRej.SimRcs.RejectNextCreateTask = true;
                rigRej.SimRcs.RejectMessage = "X2_NOT_CONFIGURED";
                rigRej.SimEfg.SetSimulatedWord(1510, 1); // E2 Pick (Group 1)
                rigRej.SimA2.SetSimulatedWord(1510, 2);  // X2 Drop (Group 1)
                await rigRej.PollAndStepAsync();

                Assert(rejectedAlert != null && rejectedAlert.StationId == "E2" && rejectedAlert.PairedDropStationId == "X2",
                    "CreateTaskRejectedAlert must include both Pick and paired Drop info.");
                Assert(rigRej.SessionRepo.GetUnfinishedSessions().Count == 0,
                    "Rejected CreateTask MUST close TaskSession in SQLite to prevent phantom STARTUP_SQLITE_RECOVERY.");
                Assert(rigRej.SimEfg.GetSimulatedWord(1610) == 0 && rigRej.SimEfg.GetSimulatedWord(1611) == 10,
                    "Rejected CreateTask must latch 0/10 on E2.");
                Assert(rigRej.Coordinator.GetStatus("A2", "X2").LastDetail.Contains("Đang chờ"),
                    "Drop station X2 must be returned to Auto waiting queue when Pick CreateTask fails.");
            }
        }

        private static async Task TestSingleTaskPerAgvGuardAsync()
        {
            using (var rig = new SimulationRig(TriggerMode.Auto, null, OperationMode.Real, allowRealWrite: true, allowRealExitWrite: true))
            {
                rig.RcsConfig.Pick.AgvCode = "34296";
                await rig.ConnectBothPlcsAsync();
                await rig.PollAndStepAsync();

                // Turn on 2 valid pairs at once for the SAME AGV "34296": X1->E1 (Group 1) and X3->G1 (Group 2)
                rig.SimA2.SetSimulatedWord(1500, 1); // X1 Pick
                rig.SimEfg.SetSimulatedWord(1500, 2); // E1 Drop
                rig.SimA2.SetSimulatedWord(1520, 1); // X3 Pick
                rig.SimEfg.SetSimulatedWord(1520, 2); // G1 Drop
                await rig.PollAndStepAsync();

                Assert(rig.SessionRepo.GetUnfinishedSessions().Count == 1,
                    "MUST create only 1 active task at a time for AGV 34296.");
                Assert(!string.IsNullOrWhiteSpace(rig.Coordinator.GetStatus("A2", "X1").ActiveRcsTaskId),
                    "First pair X1->E1 must start.");
                Assert(rig.Coordinator.GetStatus("A2", "X3").HandshakeState == HandshakeState.Idle &&
                       rig.Coordinator.GetStatus("A2", "X3").LastDetail.Contains("34296"),
                    "Second pair X3->G1 must wait until AGV 34296 finishes its current task.");

                // Complete X1->E1 Dual-Phase completely
                string t1 = rig.Coordinator.GetStatus("A2", "X1").ActiveRcsTaskId;
                rig.SimRcs.SimulateAgvAssigned(t1, "34296");
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"sg1\",\"taskCode\":\"" + t1 + "\",\"robotCode\":\"34296\",\"method\":\"readytopick\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                rig.SimA2.SetSimulatedWord(1501, 1);
                await rig.PollAndStepAsync();
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"sg2\",\"taskCode\":\"" + t1 + "\",\"robotCode\":\"34296\",\"method\":\"pickdone\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                rig.SimA2.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();

                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"sg3\",\"taskCode\":\"" + t1 + "\",\"robotCode\":\"34296\",\"method\":\"readytodrop\",\"taskStatus\":\"2\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                rig.SimEfg.SetSimulatedWord(1501, 2);
                await rig.PollAndStepAsync();
                rig.CallbackListener.EnqueueSimulatedHttpPost("{\"reqCode\":\"sg4\",\"taskCode\":\"" + t1 + "\",\"robotCode\":\"34296\",\"method\":\"free\",\"taskStatus\":\"9\"}", "SIM_RCS", "/agvcallteam");
                await rig.WaitCallbackQueueAsync();
                await rig.PollAndStepAsync();
                rig.SimEfg.SetSimulatedWord(1502, 2);
                await rig.PollAndStepAsync();

                // Now X1->E1 closed -> AGV 34296 is free -> X3->G1 MUST start on next step!
                await rig.PollAndStepAsync();
                Assert(!string.IsNullOrWhiteSpace(rig.Coordinator.GetStatus("A2", "X3").ActiveRcsTaskId),
                    "Second pair X3->G1 MUST automatically start once AGV 34296 finishes first task.");
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("FullSimulationIntegrationTests failed: " + msg);
        }

        private sealed class SimulationRig : IDisposable
        {
            private readonly string _dir;
            private readonly bool _ownsDir;

            public PlcIoConfiguration IoConfig { get; private set; }
            public RcsTaskConfig RcsConfig { get; private set; }
            public AsyncRollingFileEventLogger Logger { get; private set; }
            public SqliteTaskSessionRepository SessionRepo { get; private set; }
            public SimulatedPlcClient SimEfg { get; private set; }
            public SimulatedPlcClient SimA2 { get; private set; }
            public StationMonitorService Monitor { get; private set; }
            public RcsLanCallbackListener CallbackListener { get; private set; }
            public SimulatedRcsClient SimRcs { get; private set; }
            public TaskSessionManager SessionManager { get; private set; }
            public TriggerManager TriggerManager { get; private set; }
            public HandshakeCoordinator Coordinator { get; private set; }
            public List<LogEvent> Logs { get; private set; } = new List<LogEvent>();

            public SimulationRig(
                TriggerMode triggerMode,
                string existingDir = null,
                OperationMode operationMode = OperationMode.Simulation,
                bool allowRealWrite = false,
                bool allowRealExitWrite = false)
            {
                _ownsDir = existingDir == null;
                _dir = existingDir ?? Path.Combine(Path.GetTempPath(), "AgvStage4_SimRig_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_dir);

                IoConfig = ExcelIoConfigProvider.CreateDefaultConfiguration();
                RcsConfig = JsonRcsTaskConfigProvider.CreateDefaultConfig();
                foreach (var rp in RcsConfig.StationRunPoints)
                {
                    rp.PickRunPoint = "SIM_RP_" + rp.StationId + "_PICK";
                    rp.DropRunPoint = "SIM_RP_" + rp.StationId + "_DROP";
                }
                RcsConfig.AgvIdMapping["22444"] = 1;
                RcsConfig.AgvIdMapping["22445"] = 2;
                RcsConfig.AgvIdMapping["34296"] = 3;

                Logger = new AsyncRollingFileEventLogger(Path.Combine(_dir, "Logs"), "sim_rig");
                Logger.EventLogged += ev => { lock (Logs) Logs.Add(ev); };

                SessionRepo = new SqliteTaskSessionRepository(Path.Combine(_dir, "agv_interface.db"));

                SimEfg = new SimulatedPlcClient("EF-G");
                SimA2 = new SimulatedPlcClient("A2");
                var plcClients = new Dictionary<string, IPlcClient>(StringComparer.OrdinalIgnoreCase)
                {
                    { "EF-G", SimEfg },
                    { "A2", SimA2 }
                };

                Monitor = new StationMonitorService(IoConfig, plcClients, Logger, operationMode, allowRealWrite: allowRealWrite);
                CallbackListener = new RcsLanCallbackListener(Logger);
                SimRcs = new SimulatedRcsClient(Logger, rawJson =>
                {
                    CallbackListener.EnqueueSimulatedHttpPost(rawJson, "SIM_RCS", "/agvcallteam");
                });
                SessionManager = new TaskSessionManager(SessionRepo, Logger, operationMode);
                TriggerManager = new TriggerManager(SessionManager, SimRcs, Logger, operationMode);
                Coordinator = new HandshakeCoordinator(
                    IoConfig, RcsConfig, Monitor, SessionManager, TriggerManager, SimRcs, SimRcs,
                    CallbackListener, Logger, operationMode, triggerMode, allowRealExitWrite: allowRealExitWrite);
            }

            public async Task ConnectBothPlcsAsync()
            {
                await Monitor.ConnectPlcAsync("EF-G");
                await Monitor.ConnectPlcAsync("A2");
            }

            public async Task PollAndStepAsync()
            {
                await Monitor.PollPlcOnceAsync("EF-G", autoReconnect: false);
                await Monitor.PollPlcOnceAsync("A2", autoReconnect: false);
                await Coordinator.StepAllStationsAsync();
                await Monitor.PollPlcOnceAsync("EF-G", autoReconnect: false);
                await Monitor.PollPlcOnceAsync("A2", autoReconnect: false);
            }

            public Task WaitCallbackQueueAsync()
            {
                return Task.Delay(30);
            }

            public void Dispose()
            {
                Coordinator.Dispose();
                SimRcs.Dispose();
                CallbackListener.Dispose();
                Monitor.Dispose();
                SimEfg.Dispose();
                SimA2.Dispose();
                SessionRepo.Dispose();
                Logger.Dispose();

                if (_ownsDir)
                {
                    try { Directory.Delete(_dir, true); } catch { }
                }
            }
        }
    }
}
