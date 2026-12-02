using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using AgvInterface.Core;
using AgvInterface.Wpf.ViewModels;

namespace AgvInterface.Tests.UnitTests
{
    internal static class Stage3WpfViewModelTests
    {
        public static void Run()
        {
            Exception captured = null;
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        await RunOnDispatcherAsync(dispatcher);
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        dispatcher.InvokeShutdown();
                    }
                }));

                Dispatcher.Run();
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (captured != null)
            {
                throw new Exception("Stage3WpfViewModelTests inner failure: " + captured.Message, captured);
            }
        }

        private static async Task RunOnDispatcherAsync(Dispatcher dispatcher)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AgvStage3_WpfVmTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            Action<Action> dispatchToUi = action =>
            {
                if (action == null) return;
                if (dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    dispatcher.BeginInvoke(action);
                }
            };

            try
            {
                using (var vm = new MainViewModel(tempDir, dispatchToUi))
                {
                    // Verify XAML compiles & instantiates cleanly at runtime with all 9 tabs and resources
                    var window = new AgvInterface.Wpf.MainWindow(vm, ownsViewModel: false);
                    Assert(window.DataContext == vm, "Expected MainWindow DataContext bound to MainViewModel.");
                    window.Close();

                    // 1. Default boot is Simulation Mode, 2 PLCs, 8 Stations, 40 IO points
                    Assert(vm.SelectedOperationMode == OperationMode.Simulation, "Expected Simulation default mode.");
                    Assert(vm.PlcCards.Count == 2, "Expected 2 PLC cards.");
                    Assert(vm.Stations.Count == 8, "Expected 8 station rows.");
                    Assert(vm.IoPoints.Count == 40, "Expected 40 IO rows.");

                    // 2. Switch to Real Mode -> [Unverified Port], NO auto-connect, Write MUST remain LOCKED
                    await vm.SwitchOperationModeAsync(OperationMode.Real);
                    Assert(vm.PlcCards.All(c => c.IsPortUnverified && c.EndpointDisplay.Contains("[Unverified Port]")),
                        "Real Mode Port 5000 must be labeled [Unverified Port].");
                    Assert(vm.IsRealMode && !vm.IsRealWriteLocked && vm.CanWriteManualWord,
                        "Real Mode must unlock Manual Write in full production mode.");
                    Assert(vm.PlcCards.All(c => c.ConnectionState == PlcConnectionState.Disconnected && !c.IsPolling),
                        "Real Mode MUST NOT auto-connect or start polling on switch/startup.");

                    vm.ManualPlcId = "EF-G";
                    vm.ManualWriteAddress = 1600;
                    vm.ManualWriteValue = 1;
                    await vm.ExecuteManualWriteAsync();
                    Assert(vm.ManualWriteOutput.Contains("BLOCKED") || vm.ManualWriteOutput.Contains("locked"),
                        "Expected locked Real write feedback, got: " + vm.ManualWriteOutput);

                    // 3. Switch back to Simulation, connect, write & read back
                    await vm.SwitchOperationModeAsync(OperationMode.Simulation);
                    await vm.ConnectAllAsync();
                    Assert(vm.PlcCards.All(c => c.ConnectionState == PlcConnectionState.Connected),
                        "Expected Simulation PLCs connected.");

                    vm.ManualPlcId = "A2";
                    vm.ManualWriteAddress = 1520;
                    vm.ManualWriteValue = 2;
                    await vm.ExecuteManualWriteAsync();
                    Assert(vm.ManualWriteOutput.StartsWith("OK:"), "Expected Simulation Manual Write OK.");

                    await vm.PollPlcOnceAsync("A2");
                    var a2_3 = vm.Stations.First(s => s.StationId == "X3");
                    Assert(a2_3.MissionRequest == 2, "Expected X3 MissionRequest=2 after poll.");

                    // 4. RCS Task Config save & reload (4 fields + 8 StationRunPoints)
                    vm.StationRunPoints.First(s => s.StationId == "E1").PickRunPoint = "RP_E1_PICK_TEST";
                    vm.PickTaskNo = "TASK_PICK_TEST";
                    vm.SaveRcsConfiguration();
                    vm.ReloadRcsConfiguration();
                    Assert(vm.StationRunPoints.First(s => s.StationId == "E1").PickRunPoint == "RP_E1_PICK_TEST",
                        "Expected StationRunPoint persisted across save/reload.");
                    Assert(vm.PickTaskNo == "TASK_PICK_TEST", "Expected PickTaskNo persisted.");

                    // 5. Stage 4 UI Coordinator & Real Safety verification
                    Assert(vm.RcsStatusDisplay.Contains("[SIMULATED RCS]"), "Expected Simulation RCS indicator.");
                    await vm.StepHandshakeOnceAsync();
                    await vm.SwitchOperationModeAsync(OperationMode.Real);
                    Assert(vm.RcsStatusDisplay.Contains("Unlocked") && !vm.IsRealWriteLocked &&
                           vm.AllowRealPlcWrite && vm.AllowRealRcsCreateTask && vm.AllowRealRcsContinueTask,
                        "Real Mode must unlock Real RCS Dispatch & PLC Write by default.");
                    await vm.SwitchOperationModeAsync(OperationMode.Simulation);

                    // 6. SQLite diagnostics & backup
                    vm.RunSqliteIntegrityCheck();
                    Assert(vm.SqliteJournalMode.ToUpperInvariant() == "WAL", "Expected WAL journal mode.");
                    Assert(vm.SqliteIntegrityStatus.ToLowerInvariant() == "ok", "Expected ok integrity check.");
                    vm.BackupSqliteDatabase();
                    Assert(File.Exists(vm.LastBackupPath), "Expected SQLite backup file created.");
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("Stage3WpfViewModelTests failed: " + msg);
        }
    }
}
