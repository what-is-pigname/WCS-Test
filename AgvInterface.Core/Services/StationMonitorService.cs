using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Services
{
    /// <summary>
    /// Independent dual-PLC 200ms polling monitor using block reads, change detection,
    /// startup/reconnect recovery flagging, and hardware write-protection enforcement.
    /// </summary>
    public class StationMonitorService : IDisposable
    {
        private sealed class ReadBlock
        {
            public string DeviceType { get; set; }
            public int StartAddress { get; set; }
            public ushort Count { get; set; }
            public List<IoSignalDefinition> Signals { get; set; } = new List<IoSignalDefinition>();
        }

        private sealed class PlcWorkerContext
        {
            public PlcConfig Config { get; set; }
            public IPlcClient Client { get; set; }
            public PlcRuntimeStatus Status { get; set; }
            public List<StationConfig> Stations { get; set; }
            public List<IoSignalDefinition> Signals { get; set; }
            public List<ReadBlock> MergedBlocks { get; set; }
            public List<ReadBlock> GranularBlocks { get; set; }
            public bool UseGranularBlocks { get; set; }
            public bool ExpectFirstPollAfterConnect { get; set; } = true;
            public CancellationTokenSource LoopCts { get; set; }
            public Task LoopTask { get; set; }
        }

        private readonly PlcIoConfiguration _ioConfig;
        private readonly IEventLogger _logger;
        private readonly OperationMode _operationMode;
        private readonly Func<bool> _allowRealWrite;
        private readonly Dictionary<string, PlcWorkerContext> _plcWorkers = new Dictionary<string, PlcWorkerContext>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, StationIoSnapshot> _stationSnapshots = new ConcurrentDictionary<string, StationIoSnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IoPointLiveValue> _ioLiveValues = new ConcurrentDictionary<string, IoPointLiveValue>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _valueMeaningMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _stateSync = new object();
        private bool _disposed;

        public event Action<IoChangeEvent> IoValueChanged;
        public event Action<PlcRuntimeStatus> PlcStatusUpdated;
        public event Action<StationIoSnapshot> StationSnapshotUpdated;

        public OperationMode OperationMode => _operationMode;
        public bool IsWriteAllowed => _operationMode == OperationMode.Simulation || _allowRealWrite();

        public StationMonitorService(
            PlcIoConfiguration ioConfig,
            IDictionary<string, IPlcClient> plcClients,
            IEventLogger logger,
            OperationMode operationMode,
            bool allowRealWrite = false)
            : this(ioConfig, plcClients, logger, operationMode, () => allowRealWrite)
        {
        }

        public StationMonitorService(
            PlcIoConfiguration ioConfig,
            IDictionary<string, IPlcClient> plcClients,
            IEventLogger logger,
            OperationMode operationMode,
            Func<bool> allowRealWriteProvider)
        {
            _ioConfig = ioConfig ?? throw new ArgumentNullException(nameof(ioConfig));
            if (plcClients == null) throw new ArgumentNullException(nameof(plcClients));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _operationMode = operationMode;
            _allowRealWrite = allowRealWriteProvider ?? (() => false);

            foreach (var vd in _ioConfig.ValueDefinitions)
            {
                string key = vd.SignalName + "::" + vd.Value;
                if (!_valueMeaningMap.ContainsKey(key))
                    _valueMeaningMap[key] = vd.Description;
            }

            foreach (var plc in _ioConfig.Plcs.Where(p => p.Enable))
            {
                IPlcClient client;
                if (!plcClients.TryGetValue(plc.PlcId, out client) || client == null)
                    throw new ArgumentException("Missing IPlcClient for enabled PLC '" + plc.PlcId + "'.");

                var stations = _ioConfig.Stations
                    .Where(s => s.Enable && string.Equals(s.PlcId, plc.PlcId, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.SortOrder)
                    .ToList();

                var signals = _ioConfig.IoMappings
                    .Where(m => m.Enable && string.Equals(m.PlcId, plc.PlcId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var runtimeStatus = new PlcRuntimeStatus
                {
                    PlcId = plc.PlcId,
                    PlcName = plc.PlcName,
                    IpAddress = plc.IpAddress,
                    Port = plc.Port,
                    IsPortUnverified = operationMode == OperationMode.Real,
                    ConnectionState = client.ConnectionState,
                    OperationMode = operationMode,
                    IsWriteLocked = !IsWriteAllowed
                };

                var ctx = new PlcWorkerContext
                {
                    Config = plc,
                    Client = client,
                    Status = runtimeStatus,
                    Stations = stations,
                    Signals = signals,
                    MergedBlocks = BuildBlocks(signals, maxGapWords: 64),
                    GranularBlocks = BuildBlocks(signals, maxGapWords: 0)
                };

                client.ConnectionStateChanged += (id, state, msg) => OnClientConnectionStateChanged(ctx, state, msg);
                _plcWorkers[plc.PlcId] = ctx;

                foreach (var st in stations)
                {
                    string stKey = StationKey(plc.PlcId, st.StationId);
                    _stationSnapshots[stKey] = new StationIoSnapshot
                    {
                        PlcId = plc.PlcId,
                        StationId = st.StationId,
                        StationName = st.StationName
                    };
                }

                foreach (var sig in signals)
                {
                    string ioKey = IoKey(sig.PlcId, sig.StationId, sig.SignalName);
                    _ioLiveValues[ioKey] = new IoPointLiveValue
                    {
                        PlcId = sig.PlcId,
                        StationId = sig.StationId,
                        SignalName = sig.SignalName,
                        Address = sig.Address,
                        DataType = sig.DataType,
                        Direction = sig.Direction,
                        ValueContext = sig.ValueContext
                    };
                }
            }
        }

        public IReadOnlyList<PlcRuntimeStatus> GetPlcStatuses()
        {
            lock (_stateSync)
            {
                return _plcWorkers.Values.Select(w => CloneStatus(w.Status)).ToList().AsReadOnly();
            }
        }

        public IReadOnlyList<StationIoSnapshot> GetStationSnapshots()
        {
            return _stationSnapshots.Values
                .OrderBy(s => s.PlcId)
                .ThenBy(s => s.StationId)
                .Select(CloneStation)
                .ToList()
                .AsReadOnly();
        }

        public IReadOnlyList<IoPointLiveValue> GetIoLiveValues()
        {
            return _ioLiveValues.Values
                .OrderBy(v => v.PlcId)
                .ThenBy(v => v.Address)
                .Select(CloneIo)
                .ToList()
                .AsReadOnly();
        }

        public async Task ConnectPlcAsync(string plcId, CancellationToken ct = default(CancellationToken))
        {
            var ctx = GetWorker(plcId);
            ctx.ExpectFirstPollAfterConnect = true;
            await ctx.Client.ConnectAsync(ct).ConfigureAwait(false);
            LogLifecycle(EventLogLevel.Info, "PLC_CONNECTED", plcId, null, "OK",
                "Connected to PLC " + plcId + " (" + ctx.Config.IpAddress + ":" + ctx.Config.Port + ").");
        }

        public async Task DisconnectPlcAsync(string plcId)
        {
            var ctx = GetWorker(plcId);
            await StopPollingPlcAsync(plcId).ConfigureAwait(false);
            await ctx.Client.DisconnectAsync().ConfigureAwait(false);
            LogLifecycle(EventLogLevel.Info, "PLC_DISCONNECTED", plcId, null, "OK",
                "Disconnected PLC " + plcId + ".");
        }

        public void StartPollingAll(bool autoConnect)
        {
            foreach (var plcId in _plcWorkers.Keys.ToList())
            {
                StartPollingPlc(plcId, autoConnect);
            }
        }

        public void StartPollingPlc(string plcId, bool autoConnect)
        {
            var ctx = GetWorker(plcId);
            lock (_stateSync)
            {
                if (ctx.LoopTask != null && !ctx.LoopTask.IsCompleted)
                    return;

                ctx.LoopCts = new CancellationTokenSource();
                ctx.Status.IsPolling = true;
                var token = ctx.LoopCts.Token;
                ctx.LoopTask = Task.Run(() => PollPlcLoopAsync(ctx, autoConnect, token));
            }
            RaisePlcStatus(ctx.Status);
        }

        public async Task StopPollingAllAsync()
        {
            var tasks = _plcWorkers.Keys.Select(StopPollingPlcAsync).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public async Task StopPollingPlcAsync(string plcId)
        {
            var ctx = GetWorker(plcId);
            CancellationTokenSource cts;
            Task task;
            lock (_stateSync)
            {
                cts = ctx.LoopCts;
                task = ctx.LoopTask;
                ctx.LoopCts = null;
                ctx.LoopTask = null;
                ctx.Status.IsPolling = false;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (task != null)
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
            cts?.Dispose();
            RaisePlcStatus(ctx.Status);
        }

        public async Task<PlcWordReadResult> ManualReadWordsAsync(string plcId, string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
        {
            var ctx = GetWorker(plcId);
            var res = await ctx.Client.ReadWordsAsync(deviceType, startAddress, count, ct).ConfigureAwait(false);
            LogLifecycle(
                res.Success ? EventLogLevel.Info : EventLogLevel.Error,
                "MANUAL_READ",
                plcId,
                null,
                res.Success ? "OK" : "FAIL",
                "Manual Read " + deviceType + startAddress + " (Count=" + count + "): " +
                (res.Success ? string.Join(", ", res.Values) : res.ErrorMessage));
            return res;
        }

        public async Task<PlcWriteResult> ManualWriteWordAsync(string plcId, int address, int value, CancellationToken ct = default(CancellationToken))
        {
            if (_operationMode == OperationMode.Real && !_allowRealWrite())
            {
                string blockedMsg = "Real PLC write is locked (safety protection).";
                LogLifecycle(EventLogLevel.Warning, "MANUAL_WRITE_BLOCKED", plcId, null, "BLOCKED",
                    blockedMsg + " Target: D" + address + "=" + value);
                return new PlcWriteResult { Success = false, ErrorMessage = blockedMsg };
            }

            var ctx = GetWorker(plcId);
            var res = await ctx.Client.WriteWordAsync("D", address, value, ct).ConfigureAwait(false);
            LogLifecycle(
                res.Success ? EventLogLevel.Info : EventLogLevel.Error,
                "MANUAL_WRITE",
                plcId,
                null,
                res.Success ? "OK" : (res.IsAmbiguous ? "AMBIGUOUS" : "FAIL"),
                "Manual Write D" + address + "=" + value + ": " + (res.Success ? "Success" : res.ErrorMessage));
            return res;
        }

        public async Task<PlcWriteResult> WriteHandshakeWordAsync(
            string plcId,
            string stationId,
            string signalName,
            int address,
            int value,
            CancellationToken ct = default(CancellationToken))
        {
            if (_operationMode == OperationMode.Real && !_allowRealWrite())
            {
                string blockedMsg = "Real PLC handshake write is locked (Stage 4 Hardware Safety).";
                LogLifecycle(EventLogLevel.Warning, "HANDSHAKE_WRITE_BLOCKED", plcId, stationId, "BLOCKED",
                    blockedMsg + " Target: " + signalName + " (D" + address + ")=" + value);
                return new PlcWriteResult { Success = false, ErrorMessage = blockedMsg };
            }

            var ctx = GetWorker(plcId);
            var res = await ctx.Client.WriteWordAsync("D", address, value, ct).ConfigureAwait(false);
            LogLifecycle(
                res.Success ? EventLogLevel.Info : EventLogLevel.Error,
                "HANDSHAKE_PLC_WRITE",
                plcId,
                stationId,
                res.Success ? "OK" : (res.IsAmbiguous ? "AMBIGUOUS" : "FAIL"),
                string.Format("{0} (D{1}) = {2}: {3}", signalName, address, value, res.Success ? "OK" : res.ErrorMessage));
            return res;
        }

        /// <summary>
        /// Executes one single polling cycle for the specified PLC (also callable deterministically in tests).
        /// </summary>
        public async Task PollPlcOnceAsync(string plcId, bool autoReconnect, CancellationToken ct = default(CancellationToken))
        {
            var ctx = GetWorker(plcId);
            if (!ctx.Client.IsTcpConnected)
            {
                if (!autoReconnect)
                    return;

                ctx.ExpectFirstPollAfterConnect = true;
                try
                {
                    await ctx.Client.ConnectAsync(ct).ConfigureAwait(false);
                    LogLifecycle(EventLogLevel.Info, "PLC_RECONNECTED", plcId, null, "OK",
                        "Reconnected to PLC " + plcId + ".");
                }
                catch (Exception ex)
                {
                    lock (_stateSync)
                    {
                        ctx.Status.ConsecutiveErrors++;
                        ctx.Status.LastErrorMessage = ex.Message;
                        ctx.Status.ConnectionState = PlcConnectionState.Disconnected;
                    }
                    RaisePlcStatus(ctx.Status);
                    LogLifecycle(EventLogLevel.Error, "PLC_RECONNECT_FAILED", plcId, null, "FAIL", ex.Message);
                    return;
                }
            }

            var sw = Stopwatch.StartNew();
            var blocks = ctx.UseGranularBlocks ? ctx.GranularBlocks : ctx.MergedBlocks;
            var readValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var blk in blocks)
            {
                var res = await ctx.Client.ReadWordsAsync(blk.DeviceType, blk.StartAddress, blk.Count, ct).ConfigureAwait(false);
                if (!res.Success)
                {
                    if (!ctx.UseGranularBlocks && res.EndCode == 0xC05B)
                    {
                        ctx.UseGranularBlocks = true;
                        LogLifecycle(EventLogLevel.Warning, "PLC_BLOCK_FALLBACK", plcId, null, "FALLBACK",
                            "PLC returned 0xC05B on merged block read; switching to per-station small block reads.");
                        await PollPlcOnceAsync(plcId, autoReconnect: false, ct: ct).ConfigureAwait(false);
                        return;
                    }

                    sw.Stop();
                    lock (_stateSync)
                    {
                        ctx.Status.ConsecutiveErrors++;
                        ctx.Status.LastPollDurationMs = sw.ElapsedMilliseconds;
                        ctx.Status.LastErrorMessage = res.ErrorMessage;
                        ctx.Status.ConnectionState = ctx.Client.ConnectionState;
                    }
                    ctx.ExpectFirstPollAfterConnect = true;
                    RaisePlcStatus(ctx.Status);
                    LogLifecycle(EventLogLevel.Error, "PLC_READ_ERROR", plcId, null, "FAIL", res.ErrorMessage);
                    return;
                }

                for (int i = 0; i < blk.Signals.Count; i++)
                {
                    var sig = blk.Signals[i];
                    int offset = sig.NumericAddress - blk.StartAddress;
                    if (offset >= 0 && offset < res.Values.Length)
                    {
                        readValues[IoKey(sig.PlcId, sig.StationId, sig.SignalName)] = res.Values[offset];
                    }
                }
            }

            sw.Stop();
            lock (_stateSync)
            {
                ctx.Status.ConsecutiveErrors = 0;
                ctx.Status.LastPollDurationMs = sw.ElapsedMilliseconds;
                ctx.Status.LastSuccessfulIoUtc = DateTime.UtcNow;
                ctx.Status.LastErrorMessage = null;
                ctx.Status.ConnectionState = PlcConnectionState.Connected;
            }
            RaisePlcStatus(ctx.Status);

            ApplySnapshotsAndDetectChanges(ctx, readValues);
            await BlinkOnlineBitIfDueAsync(ctx, ct).ConfigureAwait(false);
        }

        private readonly ConcurrentDictionary<string, DateTime> _lastHeartbeatUtc =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _heartbeatState =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private async Task BlinkOnlineBitIfDueAsync(PlcWorkerContext ctx, CancellationToken ct)
        {
            if (_operationMode == OperationMode.Real && (_allowRealWrite == null || !_allowRealWrite())) return;
            if (ctx == null || ctx.Client == null || ctx.Client.ConnectionState != PlcConnectionState.Connected) return;

            DateTime now = DateTime.UtcNow;
            DateTime last;
            _lastHeartbeatUtc.TryGetValue(ctx.Config.PlcId, out last);
            if ((now - last).TotalMilliseconds < 1000) return;

            bool prev;
            _heartbeatState.TryGetValue(ctx.Config.PlcId, out prev);
            bool next = !prev;
            _heartbeatState[ctx.Config.PlcId] = next;
            _lastHeartbeatUtc[ctx.Config.PlcId] = now;
            await ctx.Client.WriteWordAsync("M", 9200, next ? 1 : 0, ct).ConfigureAwait(false);
        }

        private async Task PollPlcLoopAsync(PlcWorkerContext ctx, bool autoConnect, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                bool wasConnected = ctx.Client.IsTcpConnected;
                await PollPlcOnceAsync(ctx.Config.PlcId, autoConnect, ct).ConfigureAwait(false);

                int delayMs = !wasConnected && !ctx.Client.IsTcpConnected
                    ? Math.Max(500, ctx.Config.ReconnectDelayMs)
                    : Math.Max(50, ctx.Config.PollingIntervalMs);

                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void ApplySnapshotsAndDetectChanges(PlcWorkerContext ctx, Dictionary<string, int> readValues)
        {
            DateTime nowLocal = DateTime.Now;
            bool isFirstPoll = ctx.ExpectFirstPollAfterConnect;
            ctx.ExpectFirstPollAfterConnect = false;

            foreach (var sig in ctx.Signals)
            {
                string ioKey = IoKey(sig.PlcId, sig.StationId, sig.SignalName);
                int newIntVal;
                if (!readValues.TryGetValue(ioKey, out newIntVal)) continue;

                string newStr = newIntVal.ToString(CultureInfo.InvariantCulture);
                var live = _ioLiveValues[ioKey];
                string oldStr = live.CurrentValue;

                if (!string.Equals(oldStr, newStr, StringComparison.Ordinal))
                {
                    live.CurrentValue = newStr;
                    live.DecodedMeaning = DecodeMeaning(sig.SignalName, newStr);
                    live.LastChangedLocal = nowLocal;

                    if (oldStr != "-" || newIntVal != 0)
                    {
                        var change = new IoChangeEvent
                        {
                            TimestampLocal = nowLocal,
                            PlcId = sig.PlcId,
                            StationId = sig.StationId,
                            SignalName = sig.SignalName,
                            Address = sig.Address,
                            DataType = sig.DataType,
                            OldValue = oldStr,
                            NewValue = newStr,
                            Description = live.DecodedMeaning
                        };
                        IoValueChanged?.Invoke(change);

                        _logger.Log(new LogEvent
                        {
                            TimestampLocal = nowLocal,
                            Level = EventLogLevel.Info,
                            OperationMode = _operationMode,
                            EventType = "IO_VALUE_CHANGED",
                            PlcId = sig.PlcId,
                            StationId = sig.StationId,
                            SignalName = sig.SignalName,
                            Address = sig.Address,
                            DataType = "INT",
                            OldValue = oldStr,
                            NewValue = newStr,
                            Result = "CHANGED",
                            Description = live.DecodedMeaning
                        });
                    }
                }
            }

            foreach (var st in ctx.Stations)
            {
                string stKey = StationKey(ctx.Config.PlcId, st.StationId);
                var snap = _stationSnapshots[stKey];

                int newReq = GetReadInt(readValues, ctx.Config.PlcId, st.StationId, "PLC_MissionRequest");
                int newReady = GetReadInt(readValues, ctx.Config.PlcId, st.StationId, "PLC_ReadyTransfer");
                int newDone = GetReadInt(readValues, ctx.Config.PlcId, st.StationId, "PLC_MissionCompleted");
                int newAgv = GetReadInt(readValues, ctx.Config.PlcId, st.StationId, "AGV_Transfer");
                int newFb = GetReadInt(readValues, ctx.Config.PlcId, st.StationId, "Mission_Feedback");

                bool dataChanged =
                    isFirstPoll ||
                    snap.MissionRequest != newReq ||
                    snap.ReadyTransfer != newReady ||
                    snap.MissionCompleted != newDone ||
                    snap.AgvTransfer != newAgv ||
                    snap.MissionFeedback != newFb;
                bool dueHeartbeatTick = !snap.LastUpdatedLocal.HasValue || (nowLocal - snap.LastUpdatedLocal.Value).TotalMilliseconds >= 1000;

                snap.MissionRequest = newReq;
                snap.ReadyTransfer = newReady;
                snap.MissionCompleted = newDone;
                snap.AgvTransfer = newAgv;
                snap.MissionFeedback = newFb;

                if (isFirstPoll && (snap.MissionRequest != 0 || snap.AgvTransfer != 0 || snap.MissionFeedback != 0))
                {
                    snap.RequiresRecovery = true;
                    snap.HandshakeState = HandshakeState.RecoveryRequired;
                    LogLifecycle(
                        EventLogLevel.Warning,
                        "RECOVERY_REQUIRED_DETECTED",
                        ctx.Config.PlcId,
                        st.StationId,
                        "RECOVERY_REQUIRED",
                        "Non-zero PLC registers detected on startup/reconnect: Req=" + snap.MissionRequest +
                        ", Ready=" + snap.ReadyTransfer + ", Done=" + snap.MissionCompleted +
                        ", AgvTransfer=" + snap.AgvTransfer + ", Feedback=" + snap.MissionFeedback + ".");
                }

                if (dataChanged || dueHeartbeatTick)
                {
                    snap.LastUpdatedLocal = nowLocal;
                    StationSnapshotUpdated?.Invoke(CloneStation(snap));
                }
            }
        }

        public void ClearStationRecoveryFlag(string plcId, string stationId)
        {
            StationIoSnapshot snap;
            if (_stationSnapshots.TryGetValue(StationKey(plcId, stationId), out snap))
            {
                snap.RequiresRecovery = false;
                snap.HandshakeState = HandshakeState.Idle;
                StationSnapshotUpdated?.Invoke(CloneStation(snap));
            }
        }

        public void UpdateStationHandshakeMetadata(
            string plcId,
            string stationId,
            HandshakeState state,
            string taskSessionId,
            string taskNo,
            string rcsTaskId)
        {
            StationIoSnapshot snap;
            if (_stationSnapshots.TryGetValue(StationKey(plcId, stationId), out snap))
            {
                snap.HandshakeState = state;
                snap.ActiveTaskSessionId = taskSessionId;
                snap.ActiveTaskNo = taskNo;
                snap.ActiveRcsTaskId = rcsTaskId;
                StationSnapshotUpdated?.Invoke(CloneStation(snap));
            }
        }

        private string DecodeMeaning(string signalName, string value)
        {
            string desc;
            return _valueMeaningMap.TryGetValue(signalName + "::" + value, out desc)
                ? desc
                : "Value=" + value;
        }

        private void OnClientConnectionStateChanged(PlcWorkerContext ctx, PlcConnectionState state, string msg)
        {
            lock (_stateSync)
            {
                ctx.Status.ConnectionState = state;
                if (!string.IsNullOrEmpty(msg))
                    ctx.Status.LastErrorMessage = msg;
            }
            RaisePlcStatus(ctx.Status);
        }

        private void RaisePlcStatus(PlcRuntimeStatus status)
        {
            PlcStatusUpdated?.Invoke(CloneStatus(status));
        }

        private void LogLifecycle(EventLogLevel level, string eventType, string plcId, string stationId, string result, string desc)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                OperationMode = _operationMode,
                EventType = eventType,
                PlcId = plcId,
                StationId = stationId,
                Result = result,
                Description = desc
            });
        }

        private PlcWorkerContext GetWorker(string plcId)
        {
            PlcWorkerContext ctx;
            if (string.IsNullOrWhiteSpace(plcId) || !_plcWorkers.TryGetValue(plcId.Trim(), out ctx))
                throw new ArgumentException("Unknown or disabled PLC_ID: " + plcId);
            return ctx;
        }

        private static int GetReadInt(Dictionary<string, int> values, string plcId, string stationId, string signal)
        {
            int v;
            return values.TryGetValue(IoKey(plcId, stationId, signal), out v) ? v : 0;
        }

        private static List<ReadBlock> BuildBlocks(List<IoSignalDefinition> signals, int maxGapWords)
        {
            var blocks = new List<ReadBlock>();
            var wordGroups = signals
                .Where(s => s.DataType == IoDataType.Int16 && (s.DeviceType == "D" || s.DeviceType == "W"))
                .GroupBy(s => s.DeviceType, StringComparer.OrdinalIgnoreCase);

            foreach (var g in wordGroups)
            {
                var ordered = g.OrderBy(s => s.NumericAddress).ToList();
                ReadBlock current = null;
                int lastAddr = -1;

                foreach (var sig in ordered)
                {
                    if (current == null ||
                        (sig.NumericAddress - lastAddr - 1) > maxGapWords ||
                        (sig.NumericAddress - current.StartAddress + 1) > 960)
                    {
                        current = new ReadBlock
                        {
                            DeviceType = g.Key,
                            StartAddress = sig.NumericAddress,
                            Count = 1
                        };
                        current.Signals.Add(sig);
                        blocks.Add(current);
                    }
                    else
                    {
                        current.Count = (ushort)(sig.NumericAddress - current.StartAddress + 1);
                        current.Signals.Add(sig);
                    }
                    lastAddr = sig.NumericAddress;
                }
            }

            return blocks;
        }

        private static string StationKey(string plcId, string stationId) => plcId + "::" + stationId;
        private static string IoKey(string plcId, string stationId, string signalName) => plcId + "::" + stationId + "::" + signalName;

        private static PlcRuntimeStatus CloneStatus(PlcRuntimeStatus s)
        {
            return new PlcRuntimeStatus
            {
                PlcId = s.PlcId,
                PlcName = s.PlcName,
                IpAddress = s.IpAddress,
                Port = s.Port,
                IsPortUnverified = s.IsPortUnverified,
                ConnectionState = s.ConnectionState,
                IsPolling = s.IsPolling,
                LastSuccessfulIoUtc = s.LastSuccessfulIoUtc,
                LastErrorMessage = s.LastErrorMessage,
                LastPollDurationMs = s.LastPollDurationMs,
                ConsecutiveErrors = s.ConsecutiveErrors,
                OperationMode = s.OperationMode,
                IsWriteLocked = s.IsWriteLocked
            };
        }

        private static StationIoSnapshot CloneStation(StationIoSnapshot s)
        {
            return new StationIoSnapshot
            {
                PlcId = s.PlcId,
                StationId = s.StationId,
                StationName = s.StationName,
                MissionRequest = s.MissionRequest,
                ReadyTransfer = s.ReadyTransfer,
                MissionCompleted = s.MissionCompleted,
                AgvTransfer = s.AgvTransfer,
                MissionFeedback = s.MissionFeedback,
                HandshakeState = s.HandshakeState,
                RequiresRecovery = s.RequiresRecovery,
                LastUpdatedLocal = s.LastUpdatedLocal,
                ActiveTaskSessionId = s.ActiveTaskSessionId,
                ActiveTaskNo = s.ActiveTaskNo,
                ActiveRcsTaskId = s.ActiveRcsTaskId
            };
        }

        private static IoPointLiveValue CloneIo(IoPointLiveValue v)
        {
            return new IoPointLiveValue
            {
                PlcId = v.PlcId,
                StationId = v.StationId,
                SignalName = v.SignalName,
                Address = v.Address,
                DataType = v.DataType,
                Direction = v.Direction,
                CurrentValue = v.CurrentValue,
                DecodedMeaning = v.DecodedMeaning,
                ValueContext = v.ValueContext,
                LastChangedLocal = v.LastChangedLocal
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                StopPollingAllAsync().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
    }
}
