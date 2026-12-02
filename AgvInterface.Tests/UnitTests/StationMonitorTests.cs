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
using AgvInterface.Infrastructure.Configuration;
using AgvInterface.Infrastructure.Logging;
using AgvInterface.Infrastructure.Simulation;

namespace AgvInterface.Tests.UnitTests
{
    internal static class StationMonitorTests
    {
        public static void Run()
        {
            RunAsync().GetAwaiter().GetResult();
        }

        private static async Task RunAsync()
        {
            string logDir = Path.Combine(Path.GetTempPath(), "AgvStage3_MonitorLogs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logDir);

            try
            {
                var ioConfig = ExcelIoConfigProvider.CreateDefaultConfiguration();
                var simEfg = new SimulatedPlcClient("EF-G");
                var simA2 = new SimulatedPlcClient("A2");
                var clients = new Dictionary<string, IPlcClient>(StringComparer.OrdinalIgnoreCase)
                {
                    { "EF-G", simEfg },
                    { "A2", simA2 }
                };

                var capturedLogs = new List<LogEvent>();
                using (var logger = new AsyncRollingFileEventLogger(logDir, "monitor_test"))
                {
                    logger.EventLogged += ev => { lock (capturedLogs) capturedLogs.Add(ev); };

                    // Test 1: Startup RECOVERY_REQUIRED when D1500 != 0 on E1 prior to connect
                    simEfg.SetSimulatedWord(1500, 1);
                    simA2.SetSimulatedWord(1610, 4); // X2 has non-zero AGV_Transfer on startup

                    using (var monitor = new StationMonitorService(ioConfig, clients, logger, OperationMode.Simulation, allowRealWrite: false))
                    {
                        await monitor.ConnectPlcAsync("EF-G");
                        await monitor.ConnectPlcAsync("A2");

                        await monitor.PollPlcOnceAsync("EF-G", autoReconnect: false);
                        await monitor.PollPlcOnceAsync("A2", autoReconnect: false);

                        var stations = monitor.GetStationSnapshots();
                        Assert(stations.Count == 8, "Expected 8 station snapshots.");
                        Assert(monitor.GetIoLiveValues().Count == 40, "Expected 40 live IO values.");

                        var e1 = stations.First(s => s.StationId == "E1");
                        var e2 = stations.First(s => s.StationId == "E2");
                        var a2_2 = stations.First(s => s.StationId == "X2");

                        Assert(e1.RequiresRecovery && e1.HandshakeState == HandshakeState.RecoveryRequired,
                            "Expected E1 RECOVERY_REQUIRED when D1500=1 on startup.");
                        Assert(!e2.RequiresRecovery && e2.HandshakeState == HandshakeState.Idle,
                            "Expected E2 Idle when all 0 on startup.");
                        Assert(a2_2.RequiresRecovery,
                            "Expected A2-2 RECOVERY_REQUIRED when D1610=4 on startup.");

                        // Test 2: Change-only IO logging (polling 4 more times unchanged must not emit extra IO_VALUE_CHANGED logs)
                        int ioChangeCountBefore = CountEvents(capturedLogs, "IO_VALUE_CHANGED");
                        for (int i = 0; i < 4; i++)
                        {
                            await monitor.PollPlcOnceAsync("EF-G", autoReconnect: false);
                        }
                        int ioChangeCountAfter = CountEvents(capturedLogs, "IO_VALUE_CHANGED");
                        Assert(ioChangeCountBefore == ioChangeCountAfter,
                            "Unchanged registers must NOT produce duplicate IO_VALUE_CHANGED logs.");

                        // Trigger actual change and confirm single IO_VALUE_CHANGED log
                        simEfg.SetSimulatedWord(1510, 2); // E2 MissionRequest = 2
                        await monitor.PollPlcOnceAsync("EF-G", autoReconnect: false);
                        int ioChangeAfterMutation = CountEvents(capturedLogs, "IO_VALUE_CHANGED");
                        Assert(ioChangeAfterMutation > ioChangeCountAfter, "Expected IO_VALUE_CHANGED event on value mutation.");

                        // Test 3: Independent PLC fault isolation (disconnect EF-G, keep A2 polling cleanly)
                        simEfg.SimulateConnectionFailure = true;
                        await monitor.DisconnectPlcAsync("EF-G");

                        monitor.StartPollingAll(autoConnect: true);
                        await Task.Delay(550);
                        await monitor.StopPollingAllAsync();

                        var statuses = monitor.GetPlcStatuses();
                        var efgStatus = statuses.First(p => p.PlcId == "EF-G");
                        var a2Status = statuses.First(p => p.PlcId == "A2");
                        Assert(efgStatus.ConnectionState != PlcConnectionState.Connected, "EF-G should fail to stay Connected.");
                        Assert(a2Status.ConnectionState == PlcConnectionState.Connected && a2Status.ConsecutiveErrors == 0,
                            "A2 must stay Connected and error-free when EF-G fails.");
                    }

                    // Test 4: 0xC05B merged-block fallback to per-station small blocks
                    var blockFallbackClient = new LargeBlockRejectingPlcClient("EF-G");
                    blockFallbackClient.SetWord(1500, 2);
                    blockFallbackClient.SetWord(1630, 3);
                    var fallbackClients = new Dictionary<string, IPlcClient>(StringComparer.OrdinalIgnoreCase)
                    {
                        { "EF-G", blockFallbackClient },
                        { "A2", simA2 }
                    };

                    using (var fallbackMonitor = new StationMonitorService(ioConfig, fallbackClients, logger, OperationMode.Simulation, allowRealWrite: false))
                    {
                        await fallbackMonitor.ConnectPlcAsync("EF-G");
                        await fallbackMonitor.PollPlcOnceAsync("EF-G", autoReconnect: false);

                        var e1 = fallbackMonitor.GetStationSnapshots().First(s => s.StationId == "E1");
                        var g2 = fallbackMonitor.GetStationSnapshots().First(s => s.StationId == "G2");
                        Assert(e1.MissionRequest == 2 && g2.AgvTransfer == 3,
                            "Expected 0xC05B fallback to read station blocks cleanly.");
                        Assert(CountEvents(capturedLogs, "PLC_BLOCK_FALLBACK") >= 1,
                            "Expected PLC_BLOCK_FALLBACK warning event.");
                    }

                    // Test 5: Real Mode write lock enforcement
                    var realGuardClients = new Dictionary<string, IPlcClient>(StringComparer.OrdinalIgnoreCase)
                    {
                        { "EF-G", new SimulatedPlcClient("EF-G") },
                        { "A2", new SimulatedPlcClient("A2") }
                    };

                    using (var realMonitor = new StationMonitorService(ioConfig, realGuardClients, logger, OperationMode.Real, allowRealWrite: false))
                    {
                        Assert(!realMonitor.IsWriteAllowed, "Real mode Stage 3 must report IsWriteAllowed=false.");
                        var writeRes = await realMonitor.ManualWriteWordAsync("EF-G", 1600, 1);
                        Assert(!writeRes.Success, "Real mode manual write must be blocked in Stage 3.");
                        Assert(((SimulatedPlcClient)realGuardClients["EF-G"]).GetSimulatedWord(1600) == 0,
                            "Underlying PLC register must NOT be modified when Real write is locked.");
                    }
                }
            }
            finally
            {
                try { Directory.Delete(logDir, true); } catch { }
            }
        }

        private static int CountEvents(List<LogEvent> logs, string eventType)
        {
            lock (logs)
            {
                return logs.Count(e => string.Equals(e.EventType, eventType, StringComparison.OrdinalIgnoreCase));
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("StationMonitorTests failed: " + msg);
        }

        private sealed class LargeBlockRejectingPlcClient : IPlcClient
        {
            private readonly int[] _d = new int[65536];
            public string PlcId { get; private set; }
            public PlcConnectionState ConnectionState { get; private set; } = PlcConnectionState.Disconnected;
            public bool IsTcpConnected { get { return ConnectionState == PlcConnectionState.Connected; } }
            public bool IsCommunicationHealthy { get { return IsTcpConnected; } }
            public DateTime? LastSuccessfulIoUtc { get; private set; }
            public string LastErrorMessage { get; private set; }
            public event Action<string, PlcConnectionState, string> ConnectionStateChanged;

            public LargeBlockRejectingPlcClient(string plcId) { PlcId = plcId; }
            public void SetWord(int addr, int val) { _d[addr] = val; }

            public Task ConnectAsync(CancellationToken ct = default(CancellationToken))
            {
                ConnectionState = PlcConnectionState.Connected;
                ConnectionStateChanged?.Invoke(PlcId, ConnectionState, null);
                return Task.CompletedTask;
            }

            public Task DisconnectAsync()
            {
                ConnectionState = PlcConnectionState.Disconnected;
                ConnectionStateChanged?.Invoke(PlcId, ConnectionState, null);
                return Task.CompletedTask;
            }

            public Task<PlcWordReadResult> ReadWordsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
            {
                if (count > 10)
                {
                    return Task.FromResult(new PlcWordReadResult
                    {
                        Success = false,
                        EndCode = 0xC05B,
                        ErrorMessage = "Simulated gap rejection 0xC05B"
                    });
                }

                int[] vals = new int[count];
                for (int i = 0; i < count; i++) vals[i] = _d[startAddress + i];
                LastSuccessfulIoUtc = DateTime.UtcNow;
                return Task.FromResult(new PlcWordReadResult { Success = true, Values = vals });
            }

            public Task<PlcBitReadResult> ReadBitsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(new PlcBitReadResult { Success = true, Values = new bool[count] });
            }

            public Task<PlcWriteResult> WriteWordAsync(string deviceType, int address, int value, CancellationToken ct = default(CancellationToken))
            {
                _d[address] = value;
                return Task.FromResult(new PlcWriteResult { Success = true });
            }

            public Task<PlcWriteResult> WriteWordsAsync(string deviceType, int startAddress, int[] values, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(new PlcWriteResult { Success = true });
            }

            public void Dispose() { }
        }
    }
}
