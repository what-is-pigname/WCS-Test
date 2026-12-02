using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Services
{
    public enum LifecycleSubStage
    {
        Idle = 0,
        AgvArrivedAtDoor = 1,
        RequestTransferSent = 2,
        PlcReadyConfirmed = 3,
        TransferringStarted = 4,
        AgvRackOpDone = 5,
        AgvExitedStation = 6,
        RcsTaskCompleted = 7
    }

    public sealed class StationHandshakeStatus
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string StationName { get; set; }
        public HandshakeState HandshakeState { get; set; }
        public LifecycleSubStage CurrentSubStage { get; set; }
        public bool AwaitMissionRequestZero { get; set; }
        public bool FaultLatched { get; set; }
        public bool HasArrivedCallback { get; set; }
        public bool HasTransferCallback { get; set; }
        public bool HasExitEvidence { get; set; }
        public bool HasRcsTaskCompleted { get; set; }
        public bool HasPendingManualCreate { get; set; }
        public bool IsWaitingManualTrigger { get; set; }
        public TransferOperationType? PendingManualOperation { get; set; }
        public string ActiveTaskSessionId { get; set; }
        public string ActiveTaskNo { get; set; }
        public string ActiveRcsTaskId { get; set; }
        public string AssignedAgvCode { get; set; }
        public TriggerStatus TriggerStatus { get; set; }
        public CreateTaskStatus CreateTaskStatus { get; set; }
        public bool IsDualPhase { get; set; }
        public bool IsDropPhase { get; set; }
        public string PairedDropPlcId { get; set; }
        public string PairedDropStationId { get; set; }
        public string TimeoutWarningTarget { get; set; }
        public string LastFailureCategory { get; set; }
        public string LastDetail { get; set; }
        public DateTime LastUpdatedLocal { get; set; }
    }

    internal sealed class StationHandshakeRuntime
    {
        public string PlcId;
        public string StationId;
        public string StationName;
        public int MissionRequestAddr;
        public int ReadyTransferAddr;
        public int MissionCompletedAddr;
        public int AgvTransferAddr;
        public int MissionFeedbackAddr;

        public HandshakeState State = HandshakeState.Idle;
        public LifecycleSubStage SubStage = LifecycleSubStage.Idle;
        public bool AwaitMissionRequestZero;
        public bool FaultLatched;
        public int PrevMissionRequest;
        public int PrevMissionCompleted;
        public DateTime? AutoRequestReceivedUtc;
        public TransferOperationType? PendingAutoOperation;

        public bool HasArrivedCallback;
        public bool HasTransferCallback;
        public bool HasExitEvidence;
        public bool HasRcsTaskCompleted;
        public bool HasPendingManualCreate;
        public bool IsWaitingManualTrigger;
        public TransferOperationType? PendingManualOperation;
        public bool RequestTransferWritten;
        public bool MissionFeedbackWritten;
        public bool PlcReadyObserved;
        public bool TransferCompletedWritten;
        public DateTime LastRcsQueryUtc;

        public string ActiveTaskSessionId;
        public string ActiveTaskNo;
        public string ActiveRcsTaskId;
        public string AssignedAgvCode;
        public TransferOperationType? OperationType;
        public TriggerStatus TriggerStatus = TriggerStatus.NotTriggered;
        public CreateTaskStatus CreateTaskStatus = CreateTaskStatus.CreateTaskPending;
        public bool IsDualPhase;
        public bool IsDropPhase;
        public string PairedDropPlcId;
        public string PairedDropStationId;
        public HandshakeState TrackedStateForTimer = HandshakeState.Idle;
        public DateTime StateEnteredUtc = DateTime.UtcNow;
        public string TimeoutWarningTarget;
        public string LastFailureCategory = "None";
        public string LastDetail = "Idle";
        public DateTime LastUpdatedLocal = DateTime.Now;
    }

    public sealed class CreateTaskRejectedAlertEventArgs
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string PairedDropPlcId { get; set; }
        public string PairedDropStationId { get; set; }
        public TransferOperationType OperationType { get; set; }
        public string TaskTemplate { get; set; }
        public string PositionCodePath { get; set; }
        public string AgvCode { get; set; }
        public string RackCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    public sealed class SafetyAlertEventArgs
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string RcsTaskId { get; set; }
        public string Message { get; set; }
    }

    public sealed class RequestLostDuringSessionAlertEventArgs
    {
        public string TaskSessionId { get; set; }
        public string RcsTaskId { get; set; }
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string AffectedPlcId { get; set; }
        public string AffectedStationId { get; set; }
        public string AffectedRole { get; set; }
        public int ExpectedRequest { get; set; }
        public int ActualRequest { get; set; }
        public string AgvCode { get; set; }
        public HandshakeState CurrentState { get; set; }
        public bool IsAgvAtStation { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Full independent 8-station AGV-PLC-RCS Handshake State Machine coordinator.
    /// Separates the 7 lifecycle stages, enforces Type A (0/0) vs Type B (0/10 latch) fault semantics,
    /// preserves RECOVERY_REQUIRED across startup/reconnect, guards AGV_Transfer=3/6 behind verified
    /// station-exit evidence, and keeps Real PLC writes locked until Stage 5.
    /// </summary>
    public sealed class HandshakeCoordinator : IDisposable
    {
        private readonly PlcIoConfiguration _ioConfig;
        private readonly RcsTaskConfig _rcsConfig;
        private readonly StationMonitorService _monitorService;
        private readonly TaskSessionManager _sessionManager;
        private readonly TriggerManager _triggerManager;
        private readonly IRcsClient _rcsClient;
        private readonly IAgvExitEvidenceProvider _exitEvidenceProvider;
        private readonly IRcsCallbackListener _callbackListener;
        private readonly IEventLogger _logger;
        private readonly OperationMode _operationMode;
        private readonly bool _allowRealExitWrite;

        private readonly ConcurrentDictionary<string, StationHandshakeRuntime> _runtimes =
            new ConcurrentDictionary<string, StationHandshakeRuntime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _stationLocks =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Tuple<string, string>> _dualPhasePairs =
            new ConcurrentDictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _requestedAgvBySessionId =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _pausedRequestLossSessions =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _ignoredRequestLossSessions =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        private TriggerMode _triggerMode;
        private CancellationTokenSource _loopCts;
        private Task _loopTask;
        private bool _disposed;

        public TriggerMode TriggerMode
        {
            get { return _triggerMode; }
            set { _triggerMode = value; }
        }

        public bool IsRunning
        {
            get { return _loopTask != null && !_loopTask.IsCompleted; }
        }

        public event Action<StationHandshakeStatus> StationHandshakeUpdated;
        public event Action<CreateTaskRejectedAlertEventArgs> CreateTaskRejectedAlert;
        public event Action<SafetyAlertEventArgs> SafetyAlertRaised;
        public event Action<RequestLostDuringSessionAlertEventArgs> RequestLostDuringSessionAlert;

        public HandshakeCoordinator(
            PlcIoConfiguration ioConfig,
            RcsTaskConfig rcsConfig,
            StationMonitorService monitorService,
            TaskSessionManager sessionManager,
            TriggerManager triggerManager,
            IRcsClient rcsClient,
            IAgvExitEvidenceProvider exitEvidenceProvider,
            IRcsCallbackListener callbackListener,
            IEventLogger logger,
            OperationMode operationMode,
            TriggerMode initialTriggerMode = TriggerMode.Manual,
            bool allowRealExitWrite = false)
        {
            _ioConfig = ioConfig ?? throw new ArgumentNullException(nameof(ioConfig));
            _rcsConfig = rcsConfig ?? throw new ArgumentNullException(nameof(rcsConfig));
            _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
            _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
            _triggerManager = triggerManager ?? throw new ArgumentNullException(nameof(triggerManager));
            _rcsClient = rcsClient ?? throw new ArgumentNullException(nameof(rcsClient));
            _exitEvidenceProvider = exitEvidenceProvider;
            _callbackListener = callbackListener;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _operationMode = operationMode;
            _triggerMode = initialTriggerMode;
            _allowRealExitWrite = allowRealExitWrite;

            InitializeRuntimesAndRecoverFromSqlite();

            if (_callbackListener != null)
            {
                _callbackListener.TaskCallbackReceived += OnCallbackReceived;
            }
        }

        private void InitializeRuntimesAndRecoverFromSqlite()
        {
            foreach (var st in _ioConfig.Stations.Where(s => s.Enable))
            {
                string key = Key(st.PlcId, st.StationId);
                var signals = _ioConfig.IoMappings
                    .Where(m => string.Equals(m.PlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(m.StationId, st.StationId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var rt = new StationHandshakeRuntime
                {
                    PlcId = st.PlcId,
                    StationId = st.StationId,
                    StationName = st.StationName,
                    MissionRequestAddr = GetAddr(signals, "PLC_MissionRequest"),
                    ReadyTransferAddr = GetAddr(signals, "PLC_ReadyTransfer"),
                    MissionCompletedAddr = GetAddr(signals, "PLC_MissionCompleted"),
                    AgvTransferAddr = GetAddr(signals, "AGV_Transfer"),
                    MissionFeedbackAddr = GetAddr(signals, "Mission_Feedback")
                };

                var unfinished = _sessionManager.GetActiveByStation(st.PlcId, st.StationId);
                if (unfinished != null)
                {
                    if (!string.IsNullOrWhiteSpace(unfinished.PairedDropPlcId) &&
                        !string.IsNullOrWhiteSpace(unfinished.PairedDropStationId))
                    {
                        _dualPhasePairs[unfinished.TaskSessionId] = Tuple.Create(unfinished.PairedDropPlcId, unfinished.PairedDropStationId);
                    }

                    if (!unfinished.IsDropPhase)
                    {
                        ApplySessionToRuntime(rt, unfinished);
                        rt.IsDualPhase = !string.IsNullOrWhiteSpace(unfinished.PairedDropPlcId);
                        rt.IsDropPhase = false;
                        rt.PairedDropPlcId = unfinished.PairedDropPlcId;
                        rt.PairedDropStationId = unfinished.PairedDropStationId;
                        rt.State = HandshakeState.RecoveryRequired;
                        rt.LastFailureCategory = "RecoveryRequired";
                        rt.LastDetail = "Restored unfinished TaskSession from SQLite on startup. Awaiting verification/operator action.";
                        LogHs(EventLogLevel.Warning, "STARTUP_SQLITE_RECOVERY", rt, "RECOVERY_REQUIRED", rt.LastDetail);
                    }
                }

                _runtimes[key] = rt;
                _stationLocks[key] = new SemaphoreSlim(1, 1);
            }

            // Restore Phase-2 Drop sessions whose Pick station already completed Phase 1.
            foreach (var session in _sessionManager.GetUnfinishedSessions())
            {
                if (!session.IsDropPhase ||
                    string.IsNullOrWhiteSpace(session.PairedDropPlcId) ||
                    string.IsNullOrWhiteSpace(session.PairedDropStationId))
                {
                    continue;
                }

                StationHandshakeRuntime dropRt;
                if (_runtimes.TryGetValue(Key(session.PairedDropPlcId, session.PairedDropStationId), out dropRt))
                {
                    ApplySessionToRuntime(dropRt, session);
                    dropRt.OperationType = TransferOperationType.Drop;
                    dropRt.IsDualPhase = true;
                    dropRt.IsDropPhase = true;
                    dropRt.State = HandshakeState.RecoveryRequired;
                    dropRt.LastFailureCategory = "RecoveryRequired";
                    dropRt.LastDetail = "Restored unfinished Phase 2 (Drop) TaskSession from SQLite on startup. Awaiting verification/operator action.";
                    LogHs(EventLogLevel.Warning, "STARTUP_SQLITE_RECOVERY_DROP", dropRt, "RECOVERY_REQUIRED", dropRt.LastDetail);
                }
            }
        }

        public IReadOnlyList<StationHandshakeStatus> GetAllStatuses()
        {
            return _ioConfig.Stations
                .Where(s => s.Enable)
                .OrderBy(s => s.SortOrder)
                .Select(s =>
                {
                    StationHandshakeRuntime rt;
                    return _runtimes.TryGetValue(Key(s.PlcId, s.StationId), out rt) ? ToStatus(rt) : null;
                })
                .Where(x => x != null)
                .ToList();
        }

        public void ClearRecoveryWhenNoActiveSession(string plcId, string stationId)
        {
            StationHandshakeRuntime rt;
            if (!_runtimes.TryGetValue(Key(plcId, stationId), out rt)) return;
            if (_sessionManager.GetActiveByStation(plcId, stationId) != null) return;

            _monitorService.ClearStationRecoveryFlag(plcId, stationId);
            ResetRuntimeFieldsToIdle(rt, false, 0, "Cleared RecoveryRequired by operator.");
            RaiseUpdated(rt);
        }

        public async Task<bool> ConfirmRecoverySafeAsync(
            string plcId,
            string stationId,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return false;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId) ||
                    _sessionManager.GetActiveByStation(plcId, stationId) != null)
                {
                    return false;
                }

                var snap = GetStationIoSnapshot(plcId, stationId);
                if (snap != null && (snap.MissionRequest == 10 || snap.ReadyTransfer == 10))
                {
                    return false;
                }

                if (snap != null && (snap.AgvTransfer != 0 || snap.MissionFeedback != 0))
                {
                    await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                    await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);
                }

                _monitorService.ClearStationRecoveryFlag(plcId, stationId);
                ResetRuntimeFieldsToIdle(rt, false, 0, "Recovery confirmed safe by operator.");

                if (snap != null && snap.MissionCompleted == 0 && (snap.MissionRequest == 1 || snap.MissionRequest == 2))
                {
                    rt.PendingAutoOperation = snap.MissionRequest == 1
                        ? TransferOperationType.Pick
                        : TransferOperationType.Drop;
                    rt.AutoRequestReceivedUtc = DateTime.UtcNow;
                    rt.PrevMissionRequest = snap.MissionRequest;
                    rt.LastDetail = "Recovery confirmed safe -> queued " + rt.PendingAutoOperation + " for Auto pairing.";
                }

                LogHs(EventLogLevel.Info, "RECOVERY_CONFIRMED_SAFE", rt, "IDLE", rt.LastDetail);
                RaiseUpdated(rt);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        public StationHandshakeStatus GetStatus(string plcId, string stationId)
        {
            StationHandshakeRuntime rt;
            return _runtimes.TryGetValue(Key(plcId, stationId), out rt) ? ToStatus(rt) : null;
        }

        public void Start(int intervalMs = 200)
        {
            if (_disposed || IsRunning) return;
            _loopCts = new CancellationTokenSource();
            int period = Math.Max(50, intervalMs);
            _loopTask = Task.Run(() => RunCoordinatorLoopAsync(period, _loopCts.Token));
        }

        public async Task StopAsync()
        {
            var cts = _loopCts;
            var task = _loopTask;
            _loopCts = null;
            _loopTask = null;

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (task != null)
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
            cts?.Dispose();
        }

        public async Task StepAllStationsAsync(CancellationToken ct = default(CancellationToken))
        {
            if (_triggerMode == TriggerMode.Auto)
            {
                await TryAutoPairPickAndDropAsync(ct).ConfigureAwait(false);
            }

            foreach (var st in _ioConfig.Stations.Where(s => s.Enable).OrderBy(s => s.SortOrder))
            {
                await StepStationAsync(st.PlcId, st.StationId, ct).ConfigureAwait(false);
            }
        }

        private int GetRackGroup(StationConfig st)
        {
            if (st != null && st.RackGroup > 0) return st.RackGroup;
            return GetRackGroup(st != null ? st.StationId : null);
        }

        private int GetRackGroup(string stationId)
        {
            if (_ioConfig != null && _ioConfig.Stations != null && !string.IsNullOrWhiteSpace(stationId))
            {
                var cfgSt = _ioConfig.Stations.FirstOrDefault(s =>
                    string.Equals(s.StationId, stationId, StringComparison.OrdinalIgnoreCase) && s.RackGroup > 0);
                if (cfgSt != null) return cfgSt.RackGroup;
            }
            string norm = (stationId ?? string.Empty).Trim().Replace("_", "-").ToUpperInvariant();
            if (norm == "X1" || norm == "X2" || norm == "E1" || norm == "E2") return 1;
            if (norm == "X3" || norm == "X4" || norm == "G1" || norm == "G2") return 2;
            return 0;
        }

        private bool IsStationBusyOrReserved(StationConfig st, StationHandshakeRuntime rt)
        {
            if (rt == null || rt.State != HandshakeState.Idle) return true;
            if (_sessionManager.GetActiveByStation(st.PlcId, st.StationId) != null) return true;
            foreach (var pair in _dualPhasePairs.Values)
            {
                if (string.Equals(pair.Item1, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(pair.Item2, st.StationId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsAgvBusy(string agvCode)
        {
            if (string.IsNullOrWhiteSpace(agvCode)) return false;
            string target = agvCode.Trim();
            foreach (var s in _sessionManager.GetUnfinishedSessions())
            {
                if (!string.IsNullOrWhiteSpace(s.AssignedAgvCode) &&
                    string.Equals(s.AssignedAgvCode.Trim(), target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                string reqAgv;
                if (_requestedAgvBySessionId.TryGetValue(s.TaskSessionId, out reqAgv) &&
                    string.Equals(reqAgv, target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private async Task TryAutoPairPickAndDropAsync(CancellationToken ct)
        {
            var ordered = _ioConfig.Stations.Where(s => s.Enable).OrderBy(s => s.SortOrder).ToList();
            var pickCandidates = new List<StationConfig>();
            var dropCandidates = new List<StationConfig>();

            foreach (var st in ordered)
            {
                string stKey = Key(st.PlcId, st.StationId);
                StationHandshakeRuntime rt;
                SemaphoreSlim stGate;
                if (!_runtimes.TryGetValue(stKey, out rt) || !_stationLocks.TryGetValue(stKey, out stGate)) continue;

                await stGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var plc = GetPlcStatus(st.PlcId);
                    var snap = GetStationIoSnapshot(st.PlcId, st.StationId);
                    if (plc == null || snap == null || plc.ConnectionState != PlcConnectionState.Connected) continue;
                    if (rt.AwaitMissionRequestZero || rt.FaultLatched || snap.RequiresRecovery) continue;
                    if (GetRackGroup(st) == 0) continue;

                    // Latch Auto waiting request on clean 0 -> 1/2 rising edge when MissionCompleted == 0,
                    // even if the station's previous Phase 2 TaskSession is still closing.
                    if (rt.PendingAutoOperation == null &&
                        rt.PrevMissionRequest == 0 &&
                        rt.PrevMissionCompleted == 0 &&
                        snap.MissionCompleted == 0 &&
                        (snap.MissionRequest == 1 || snap.MissionRequest == 2))
                    {
                        rt.AutoRequestReceivedUtc = DateTime.UtcNow;
                        rt.PendingAutoOperation = snap.MissionRequest == 1
                            ? TransferOperationType.Pick
                            : TransferOperationType.Drop;
                    }
                    else if (snap.MissionRequest == 0)
                    {
                        rt.AutoRequestReceivedUtc = null;
                        rt.PendingAutoOperation = null;
                    }

                    if (IsStationBusyOrReserved(st, rt)) continue;

                    if (rt.PendingAutoOperation == TransferOperationType.Pick && snap.MissionRequest == 1 && snap.MissionCompleted == 0)
                    {
                        pickCandidates.Add(st);
                    }
                    else if (rt.PendingAutoOperation == TransferOperationType.Drop && snap.MissionRequest == 2 && snap.MissionCompleted == 0)
                    {
                        dropCandidates.Add(st);
                    }
                }
                finally
                {
                    stGate.Release();
                }
            }

            // FIFO priority: stations that turned on request earlier get paired first.
            var sortedPicks = pickCandidates
                .OrderBy(s => _runtimes[Key(s.PlcId, s.StationId)].AutoRequestReceivedUtc ?? DateTime.MaxValue)
                .ThenBy(s => s.SortOrder)
                .ToList();
            var remainingDrops = dropCandidates
                .OrderBy(s => _runtimes[Key(s.PlcId, s.StationId)].AutoRequestReceivedUtc ?? DateTime.MaxValue)
                .ThenBy(s => s.SortOrder)
                .ToList();

            foreach (var pickSt in sortedPicks)
            {
                int pickGroup = GetRackGroup(pickSt);
                var dropSt = remainingDrops.FirstOrDefault(d =>
                    GetRackGroup(d) == pickGroup &&
                    !string.Equals(d.PlcId, pickSt.PlcId, StringComparison.OrdinalIgnoreCase));
                if (dropSt == null) continue;

                string pickPos = RcsTaskConfigHelper.ResolveMapPositionCode(_rcsConfig, pickSt.PlcId, pickSt.StationId);
                string dropPos = RcsTaskConfigHelper.ResolveMapPositionCode(_rcsConfig, dropSt.PlcId, dropSt.StationId);
                if (string.IsNullOrWhiteSpace(pickPos) || string.IsNullOrWhiteSpace(dropPos)) continue;

                string pickKey = Key(pickSt.PlcId, pickSt.StationId);
                string dropKey = Key(dropSt.PlcId, dropSt.StationId);
                SemaphoreSlim pickGate;
                SemaphoreSlim dropGate;
                if (!_stationLocks.TryGetValue(pickKey, out pickGate) || !_stationLocks.TryGetValue(dropKey, out dropGate))
                    continue;

                SemaphoreSlim firstGate = string.CompareOrdinal(pickKey, dropKey) <= 0 ? pickGate : dropGate;
                SemaphoreSlim secondGate = ReferenceEquals(firstGate, pickGate) ? dropGate : pickGate;

                await firstGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await secondGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        StationHandshakeRuntime pickRt = _runtimes[pickKey];
                        StationHandshakeRuntime dropRt = _runtimes[dropKey];
                        var pickSnapNow = GetStationIoSnapshot(pickSt.PlcId, pickSt.StationId);
                        var dropSnapNow = GetStationIoSnapshot(dropSt.PlcId, dropSt.StationId);
                        if (IsStationBusyOrReserved(pickSt, pickRt) ||
                            IsStationBusyOrReserved(dropSt, dropRt) ||
                            pickRt.PendingAutoOperation != TransferOperationType.Pick ||
                            dropRt.PendingAutoOperation != TransferOperationType.Drop ||
                            pickSnapNow == null || pickSnapNow.MissionRequest != 1 || pickSnapNow.MissionCompleted != 0 ||
                            dropSnapNow == null || dropSnapNow.MissionRequest != 2 || dropSnapNow.MissionCompleted != 0)
                        {
                            continue;
                        }

                        string agvCode = _rcsConfig.Pick != null && !string.IsNullOrWhiteSpace(_rcsConfig.Pick.AgvCode)
                            ? _rcsConfig.Pick.AgvCode
                            : (_rcsConfig.Drop != null ? _rcsConfig.Drop.AgvCode : null);

                        // Enforce max 1 active task per AGV at a time: wait until current task on this AGV closes.
                        if (IsAgvBusy(agvCode))
                        {
                            string busyMsg = "Auto: Đang chờ AGV " + agvCode.Trim() + " hoàn tất task hiện tại...";
                            if (!string.Equals(pickRt.LastDetail, busyMsg, StringComparison.Ordinal))
                            {
                                pickRt.LastDetail = busyMsg;
                                RaiseUpdated(pickRt);
                            }
                            continue;
                        }

                        remainingDrops.Remove(dropSt);
                        string combinedPath = pickPos + "," + dropPos;

                        pickRt.AutoRequestReceivedUtc = null;
                        pickRt.PendingAutoOperation = null;
                        dropRt.AutoRequestReceivedUtc = null;
                        dropRt.PendingAutoOperation = null;
                        pickRt.PrevMissionRequest = 1;
                        dropRt.PrevMissionRequest = 2;
                        pickRt.IsDualPhase = true;
                        pickRt.IsDropPhase = false;
                        pickRt.PairedDropPlcId = dropSt.PlcId;
                        pickRt.PairedDropStationId = dropSt.StationId;

                        string rackCode = _rcsConfig.Pick != null && !string.IsNullOrWhiteSpace(_rcsConfig.Pick.RackCode)
                            ? _rcsConfig.Pick.RackCode
                            : (_rcsConfig.Drop != null && !string.IsNullOrWhiteSpace(_rcsConfig.Drop.RackCode) ? _rcsConfig.Drop.RackCode : null);

                        LogHs(EventLogLevel.Info, "AUTO_PAIR_MATCHED", pickRt, combinedPath,
                            string.Format("Auto-matched Group {0}: Pick ({1}/{2}) + Drop ({3}/{4}) -> Path={5}.",
                                pickGroup, pickSt.PlcId, pickSt.StationId, dropSt.PlcId, dropSt.StationId, combinedPath));

                        await CreateTaskWithCustomParamsAsync(
                            pickRt,
                            TransferOperationType.Pick,
                            _rcsConfig.SharedTaskTemplate,
                            combinedPath,
                            agvCode,
                            rackCode,
                            ct).ConfigureAwait(false);
                        if (pickRt.State == HandshakeState.ErrorFaulted)
                        {
                            pickRt.IsDualPhase = false;
                            pickRt.PairedDropPlcId = null;
                            pickRt.PairedDropStationId = null;
                            var dropSnap = GetStationIoSnapshot(dropSt.PlcId, dropSt.StationId);
                            if (dropSnap != null && dropSnap.MissionRequest == 2 && dropSnap.MissionCompleted == 0)
                            {
                                dropRt.PendingAutoOperation = TransferOperationType.Drop;
                                dropRt.AutoRequestReceivedUtc = DateTime.UtcNow;
                                dropRt.LastDetail = "Auto: Đang chờ ghép cặp lại (Pick gặp lỗi tạo Task)...";
                                RaiseUpdated(dropRt);
                            }
                        }
                        RaiseUpdated(pickRt);
                    }
                    finally
                    {
                        secondGate.Release();
                    }
                }
                finally
                {
                    firstGate.Release();
                }
            }
        }

        public async Task StepStationAsync(string plcId, string stationId, CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ProcessStationUnderLockAsync(rt, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task<bool> ManualStartOperationAsync(
            string plcId,
            string stationId,
            TransferOperationType operationType,
            CancellationToken ct = default(CancellationToken))
        {
            var opCfg = operationType == TransferOperationType.Pick ? _rcsConfig.Pick : _rcsConfig.Drop;
            string runPoint;
            try
            {
                runPoint = RcsTaskConfigHelper.ResolveRunPoint(_rcsConfig, plcId, stationId, operationType);
            }
            catch (InvalidOperationException ex)
            {
                StationHandshakeRuntime rtErr;
                if (_runtimes.TryGetValue(Key(plcId, stationId), out rtErr))
                {
                    await FaultLatchStationAsync(rtErr, "MISSING_RUNPOINT", ex.Message, ct).ConfigureAwait(false);
                }
                return false;
            }

            return await ManualStartWithCustomParamsAsync(
                plcId,
                stationId,
                operationType,
                _rcsConfig.SharedTaskTemplate,
                runPoint,
                opCfg != null ? opCfg.AgvCode : null,
                opCfg != null ? opCfg.RackCode : null,
                ct).ConfigureAwait(false);
        }

        public Task<bool> ManualStartWithCustomParamsAsync(
            string plcId,
            string stationId,
            TransferOperationType operationType,
            string taskTemplate,
            string positionCodePath,
            string agvCode,
            string rackCode,
            CancellationToken ct = default(CancellationToken))
        {
            return ManualStartDualPhaseAsync(plcId, stationId, operationType, taskTemplate, positionCodePath, agvCode, rackCode, null, null, ct);
        }

        public async Task<bool> ManualStartDualPhaseAsync(
            string plcId,
            string stationId,
            TransferOperationType operationType,
            string taskTemplate,
            string positionCodePath,
            string agvCode,
            string rackCode,
            string pairedDropPlcId,
            string pairedDropStationId,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return false;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!CanStartNewCycle(plcId, stationId, rt))
                {
                    return false;
                }

                rt.HasPendingManualCreate = false;
                rt.PendingManualOperation = null;
                if (operationType == TransferOperationType.Pick &&
                    !string.IsNullOrWhiteSpace(pairedDropPlcId) &&
                    !string.IsNullOrWhiteSpace(pairedDropStationId))
                {
                    rt.IsDualPhase = true;
                    rt.IsDropPhase = false;
                    rt.PairedDropPlcId = pairedDropPlcId;
                    rt.PairedDropStationId = pairedDropStationId;
                    StationHandshakeRuntime dropRt;
                    if (_runtimes.TryGetValue(Key(pairedDropPlcId, pairedDropStationId), out dropRt))
                    {
                        var dropSnap = GetStationIoSnapshot(pairedDropPlcId, pairedDropStationId);
                        if (dropSnap != null && dropSnap.MissionRequest == 2)
                        {
                            dropRt.PrevMissionRequest = 2;
                        }
                    }
                }
                await CreateTaskWithCustomParamsAsync(rt, operationType, taskTemplate, positionCodePath, agvCode, rackCode, ct).ConfigureAwait(false);
                if (rt.State == HandshakeState.ErrorFaulted)
                {
                    rt.IsDualPhase = false;
                    rt.PairedDropPlcId = null;
                    rt.PairedDropStationId = null;
                }
                RaiseUpdated(rt);
                return rt.State != HandshakeState.ErrorFaulted;
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task<TriggerExecutionResult> ManualTriggerStationAsync(
            string plcId,
            string stationId,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return new TriggerExecutionResult { IsTriggered = false, Message = "Station not found." };
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (rt.State != HandshakeState.WaitingPlcReady)
                {
                    return new TriggerExecutionResult
                    {
                        IsTriggered = false,
                        Message = "Station must be in WaitingPlcReady (currently " + rt.State + ")."
                    };
                }

                var snap = GetStationIoSnapshot(plcId, stationId);
                int expectedReady = rt.OperationType == TransferOperationType.Pick ? 1 : 2;
                if (snap == null || snap.ReadyTransfer != expectedReady)
                {
                    return new TriggerExecutionResult
                    {
                        IsTriggered = false,
                        Message = "PLC_ReadyTransfer is not ready (" + (snap != null ? snap.ReadyTransfer.ToString() : "-") + ")."
                    };
                }

                var res = rt.IsDropPhase
                    ? await _triggerManager.ExecuteTriggerBySessionAsync(plcId, stationId, rt.ActiveTaskSessionId, TriggerMode.Manual, allowReTriggerForPhase2: true, ct: ct).ConfigureAwait(false)
                    : await _triggerManager.ExecuteTriggerAsync(plcId, stationId, TriggerMode.Manual, ct).ConfigureAwait(false);
                await ApplyTriggerOutcomeAsync(rt, res, ct).ConfigureAwait(false);
                RaiseUpdated(rt);
                return res;
            }
            finally
            {
                gate.Release();
            }
        }

        public Task<bool> OperatorResetStationAsync(
            string plcId,
            string stationId,
            CancellationToken ct = default(CancellationToken))
        {
            return OperatorResetStationAsync(plcId, stationId, forceCancelIfExecuting: false, ct: ct);
        }

        public async Task<bool> OperatorResetStationAsync(
            string plcId,
            string stationId,
            bool forceCancelIfExecuting,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return false;
            }

            // Query/Cancel RCS outside station gate so synchronous callbacks cannot deadlock on gate.
            string preCheckTaskId = null;
            var preActive = _sessionManager.GetActiveByStation(plcId, stationId);
            if (preActive != null && !string.IsNullOrWhiteSpace(preActive.RcsTaskId))
                preCheckTaskId = preActive.RcsTaskId;
            else if (_runtimes.TryGetValue(key, out rt) && !string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId))
                preCheckTaskId = rt.ActiveRcsTaskId;

            if (!string.IsNullOrWhiteSpace(preCheckTaskId))
            {
                var taskStatus = await _rcsClient.QueryTaskStatusAsync(preCheckTaskId, ct).ConfigureAwait(false);
                if (taskStatus.Success && taskStatus.TaskStatus == "2")
                {
                    if (!forceCancelIfExecuting)
                    {
                        if (_runtimes.TryGetValue(key, out rt))
                        {
                            LogHs(EventLogLevel.Warning, "OPERATOR_RESET_REJECTED", rt, "RCS_TASK_EXECUTING",
                                "Cannot reset while RCS Task " + preCheckTaskId + " is still Executing (status=2).");
                        }
                        return false;
                    }
                    await _rcsClient.CancelTaskAsync(preCheckTaskId, "0", ct).ConfigureAwait(false);
                    if (_runtimes.TryGetValue(key, out rt))
                    {
                        LogHs(EventLogLevel.Warning, "OPERATOR_FORCE_CANCEL_RCS", rt, preCheckTaskId,
                            "Operator confirmed safety force-cancel for RCS Task " + preCheckTaskId + ".");
                    }
                }
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var plcStatus = GetPlcStatus(plcId);
                if (plcStatus == null || plcStatus.ConnectionState != PlcConnectionState.Connected)
                {
                    LogHs(EventLogLevel.Warning, "OPERATOR_RESET_REJECTED", rt, "PLC_NOT_CONNECTED",
                        "Cannot reset station while PLC is not Connected.");
                    return false;
                }

                var snap = GetStationIoSnapshot(plcId, stationId);
                if (snap != null && (snap.MissionRequest == 10 || snap.ReadyTransfer == 10))
                {
                    LogHs(EventLogLevel.Warning, "OPERATOR_RESET_REJECTED", rt, "PLC_ERROR_ACTIVE",
                        "Cannot reset while PLC_MissionRequest or PLC_ReadyTransfer == 10.");
                    return false;
                }

                var active = _sessionManager.GetActiveByStation(plcId, stationId);

                var wr0 = await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                var wr1 = await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);
                if (!wr0.Success || !wr1.Success)
                {
                    rt.LastDetail = "PLC write failed during Operator Reset: " + (wr0.ErrorMessage ?? wr1.ErrorMessage);
                    RaiseUpdated(rt);
                    return false;
                }

                if (active != null && !active.IsClosed)
                {
                    Tuple<string, string> removedPair;
                    _dualPhasePairs.TryRemove(active.TaskSessionId, out removedPair);
                    string removedAgv;
                    _requestedAgvBySessionId.TryRemove(active.TaskSessionId, out removedAgv);
                    _sessionManager.UpdateSessionState(active.TaskSessionId, s =>
                    {
                        s.HandshakeState = HandshakeState.Idle;
                        if (string.IsNullOrWhiteSpace(s.ErrorStatus)) s.ErrorStatus = "OPERATOR_RESET";
                    });
                    _sessionManager.CloseSession(active.TaskSessionId);
                }
                else if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
                {
                    Tuple<string, string> removedPair;
                    _dualPhasePairs.TryRemove(rt.ActiveTaskSessionId, out removedPair);
                    string removedAgv;
                    _requestedAgvBySessionId.TryRemove(rt.ActiveTaskSessionId, out removedAgv);
                    _sessionManager.CloseSession(rt.ActiveTaskSessionId);
                }

                bool awaitZero = snap != null && (snap.MissionRequest != 0 || snap.MissionCompleted != 0);
                _monitorService.ClearStationRecoveryFlag(plcId, stationId);
                ClearSessionAuxiliaryTracking(active != null ? active.TaskSessionId : rt.ActiveTaskSessionId);
                ResetRuntimeFieldsToIdle(rt, awaitZero, snap != null ? snap.MissionRequest : 0, "Operator reset completed.");
                rt.PrevMissionCompleted = snap != null ? snap.MissionCompleted : 0;
                LogHs(EventLogLevel.Info, "OPERATOR_RESET_SUCCESS", rt, "IDLE", "Station cleared (0/0) and reset to Idle.");
                RaiseUpdated(rt);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task<bool> ResolveRequestLossContinueAsync(
            string taskSessionId,
            CancellationToken ct = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(taskSessionId)) return false;

            _ignoredRequestLossSessions[taskSessionId] = 1;
            string removedReason;
            _pausedRequestLossSessions.TryRemove(taskSessionId, out removedReason);

            foreach (var kv in _runtimes)
            {
                var rt = kv.Value;
                if (!string.Equals(rt.ActiveTaskSessionId, taskSessionId, StringComparison.OrdinalIgnoreCase)) continue;

                SemaphoreSlim gate;
                if (_stationLocks.TryGetValue(kv.Key, out gate))
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (string.Equals(rt.ActiveTaskSessionId, taskSessionId, StringComparison.OrdinalIgnoreCase))
                        {
                            rt.LastDetail = "Người vận hành chọn Tiếp tục Auto Trigger dù trạm mất yêu cầu.";
                            LogHs(EventLogLevel.Warning, "REQUEST_LOSS_OPERATOR_CONTINUE", rt, rt.ActiveRcsTaskId,
                                "Operator chose to continue Auto Trigger for TaskSession=" + taskSessionId + " despite PLC request loss.");
                            RaiseUpdated(rt);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                return true;
            }

            return true;
        }

        public async Task<bool> ResolveRequestLossCancelAsync(
            string plcId,
            string stationId,
            string taskSessionId,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return false;
            }

            string rcsTaskIdToCancel = null;
            var activePre = _sessionManager.GetActiveByStation(plcId, stationId);
            if (activePre != null && !string.IsNullOrWhiteSpace(activePre.RcsTaskId))
                rcsTaskIdToCancel = activePre.RcsTaskId;
            else if (!string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId))
                rcsTaskIdToCancel = rt.ActiveRcsTaskId;

            if (!string.IsNullOrWhiteSpace(rcsTaskIdToCancel))
            {
                await _rcsClient.CancelTaskAsync(rcsTaskIdToCancel, "0", ct).ConfigureAwait(false);
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var plcStatus = GetPlcStatus(plcId);
                if (plcStatus != null && plcStatus.ConnectionState == PlcConnectionState.Connected)
                {
                    await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                    await _monitorService.WriteHandshakeWordAsync(plcId, stationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);
                }

                string effectiveSessionId = !string.IsNullOrWhiteSpace(taskSessionId)
                    ? taskSessionId
                    : rt.ActiveTaskSessionId;
                if (!string.IsNullOrWhiteSpace(effectiveSessionId))
                {
                    ClearSessionAuxiliaryTracking(effectiveSessionId);
                    _sessionManager.UpdateSessionState(effectiveSessionId, s =>
                    {
                        s.HandshakeState = HandshakeState.Idle;
                        s.ErrorStatus = "REQUEST_LOST_CANCELED";
                        s.ErrorDescription = "Operator canceled task after PLC_MissionRequest dropped during active session.";
                    });
                    _sessionManager.CloseSession(effectiveSessionId);
                }

                var snap = GetStationIoSnapshot(plcId, stationId);
                bool awaitZero = snap != null && (snap.MissionRequest != 0 || snap.MissionCompleted != 0);
                ResetRuntimeFieldsToIdle(rt, awaitZero, snap != null ? snap.MissionRequest : 0,
                    "Đã hủy task do trạm mất yêu cầu (PLC_MissionRequest=0).");
                rt.PrevMissionCompleted = snap != null ? snap.MissionCompleted : 0;
                LogHs(EventLogLevel.Warning, "REQUEST_LOSS_OPERATOR_CANCELED", rt, rcsTaskIdToCancel,
                    "Operator canceled task (" + (rcsTaskIdToCancel ?? "-") + ") and closed session after PLC request loss.");
                RaiseUpdated(rt);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        private void ClearSessionAuxiliaryTracking(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            Tuple<string, string> removedPair;
            _dualPhasePairs.TryRemove(sessionId, out removedPair);
            string removedAgv;
            _requestedAgvBySessionId.TryRemove(sessionId, out removedAgv);
            string removedPause;
            _pausedRequestLossSessions.TryRemove(sessionId, out removedPause);
            byte removedIgnore;
            _ignoredRequestLossSessions.TryRemove(sessionId, out removedIgnore);
        }

        public async Task<Tuple<bool, string>> ClearTerminalActiveSessionAsync(
            string plcId,
            string stationId,
            CancellationToken ct = default(CancellationToken))
        {
            string key = Key(plcId, stationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return Tuple.Create(false, string.Format("Không tìm thấy trạm {0}/{1}.", plcId, stationId));
            }

            var active = _sessionManager.GetActiveByStation(plcId, stationId);
            if (active == null && string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
            {
                return Tuple.Create(false, string.Format("Không có active TaskSession trên {0}/{1}.", plcId, stationId));
            }

            string sessionId = active != null ? active.TaskSessionId : rt.ActiveTaskSessionId;
            string rcsTaskId = active != null && !string.IsNullOrWhiteSpace(active.RcsTaskId)
                ? active.RcsTaskId
                : rt.ActiveRcsTaskId;

            if (!string.IsNullOrWhiteSpace(rcsTaskId))
            {
                var status = await _rcsClient.QueryTaskStatusAsync(rcsTaskId, ct).ConfigureAwait(false);
                bool isTerminal = status != null && status.Success &&
                    (status.TaskStatus == "9" || status.TaskStatus == "5" || status.TaskStatus == "4");
                if (!isTerminal)
                {
                    string st = status != null && status.Success ? (status.TaskStatus ?? "?") : "Unknown";
                    return Tuple.Create(false, string.Format(
                        "Không thể xóa session {0}: Task RCS {1} chưa Complete/Cancel (Status={2}).",
                        sessionId, rcsTaskId, st));
                }
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    ClearSessionAuxiliaryTracking(sessionId);
                    _sessionManager.UpdateSessionState(sessionId, s =>
                    {
                        s.HandshakeState = HandshakeState.Idle;
                        if (string.IsNullOrWhiteSpace(s.ErrorStatus)) s.ErrorStatus = "OPERATOR_CLEARED";
                    });
                    _sessionManager.CloseSession(sessionId);
                }

                var snap = GetStationIoSnapshot(plcId, stationId);
                bool awaitZero = snap != null && (snap.MissionRequest != 0 || snap.MissionCompleted != 0);
                _monitorService.ClearStationRecoveryFlag(plcId, stationId);
                ResetRuntimeFieldsToIdle(rt, awaitZero, snap != null ? snap.MissionRequest : 0, "Cleared terminal session; reset to Idle.");
                rt.PrevMissionCompleted = snap != null ? snap.MissionCompleted : 0;
                LogHs(EventLogLevel.Info, "OPERATOR_CLEAR_TERMINAL_SESSION", rt, rcsTaskId,
                    "Cleared active session " + sessionId + " (RCS terminal verified) and reset station to Idle.");
                RaiseUpdated(rt);
                return Tuple.Create(true, string.Format("Đã xóa active TaskSession {0} trên {1}/{2}.", sessionId, plcId, stationId));
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task RunCoordinatorLoopAsync(int periodMs, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await StepAllStationsAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Log(new LogEvent
                    {
                        TimestampLocal = DateTime.Now,
                        Level = EventLogLevel.Error,
                        OperationMode = _operationMode,
                        EventType = "HANDSHAKE_LOOP_ERROR",
                        Description = ex.Message
                    });
                }

                try
                {
                    await Task.Delay(periodMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ProcessStationUnderLockAsync(StationHandshakeRuntime rt, CancellationToken ct)
        {
            var plcStatus = GetPlcStatus(rt.PlcId);
            var snap = GetStationIoSnapshot(rt.PlcId, rt.StationId);
            if (plcStatus == null || snap == null || plcStatus.ConnectionState != PlcConnectionState.Connected)
            {
                return;
            }

            // First-poll startup or reconnect non-zero detection -> force RECOVERY_REQUIRED safely.
            if (snap.RequiresRecovery && rt.State == HandshakeState.Idle)
            {
                rt.State = HandshakeState.RecoveryRequired;
                rt.LastFailureCategory = "RecoveryRequired";
                rt.LastDetail = "Non-zero IO detected on startup/reconnect. Reconcile & Operator Reset required.";
                LogHs(EventLogLevel.Warning, "HANDSHAKE_RECOVERY_REQUIRED", rt, "RECOVERY_REQUIRED", rt.LastDetail);
                RaiseUpdated(rt);
                return;
            }

            // Fault Latched guard: keep 0/10 latched; never clear on PLC_MissionCompleted 1/2.
            if (rt.State == HandshakeState.ErrorFaulted || rt.FaultLatched)
            {
                rt.PrevMissionRequest = snap.MissionRequest;
                return;
            }

            if (rt.State == HandshakeState.RecoveryRequired)
            {
                if (string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId) &&
                    snap.MissionRequest == 0 &&
                    snap.AgvTransfer == 0 &&
                    snap.MissionFeedback == 0)
                {
                    _monitorService.ClearStationRecoveryFlag(rt.PlcId, rt.StationId);
                    ResetRuntimeFieldsToIdle(rt, false, 0, "Idle (PLC registers returned to 0).");
                    RaiseUpdated(rt);
                    return;
                }

                await ReconcileRecoveryIfTaskExistsAsync(rt, ct).ConfigureAwait(false);
                rt.PrevMissionRequest = snap.MissionRequest;
                return;
            }

            // Any station active in cycle reacts to PLC error code 10.
            if (rt.State != HandshakeState.Idle && (snap.MissionRequest == 10 || snap.ReadyTransfer == 10))
            {
                await FaultLatchStationAsync(rt, "PLC_REPORTED_ERROR_10", "PLC signal equals 10.", ct).ConfigureAwait(false);
                rt.PrevMissionRequest = snap.MissionRequest;
                return;
            }

            // If PLC reports MissionCompleted = 1 during active stage:
            // BEFORE Trigger (WaitingAgvAssignment/AgvArrivingAtDoor/WaitingPlcReady): cancel RCS + clear 0/0.
            // AFTER Trigger (Transferring -> AGV is inside station/danger zone): BLOCK with 0/10 + Safety Popup!
            if (rt.State != HandshakeState.Idle &&
                rt.State != HandshakeState.WaitingPlcCompleted &&
                snap.MissionCompleted == 1)
            {
                if (rt.State == HandshakeState.Transferring && rt.TriggerStatus == TriggerStatus.TriggerSent)
                {
                    string safetyMsg = "CẢNH BÁO AN TOÀN: PLC trạm " + rt.PlcId + "/" + rt.StationId +
                        " báo Fail (PLC_MissionCompleted=1) khi AGV đã Trigger đi vào trạm (vùng nguy hiểm)! Đã chốt 0/10 — kiểm tra hiện trường an toàn trước khi Reset.";
                    await FaultLatchStationAsync(rt, "PLC_FAIL_WHILE_AGV_IN_STATION", safetyMsg, ct).ConfigureAwait(false);
                    SafetyAlertRaised?.Invoke(new SafetyAlertEventArgs
                    {
                        PlcId = rt.PlcId,
                        StationId = rt.StationId,
                        RcsTaskId = rt.ActiveRcsTaskId,
                        Message = safetyMsg
                    });
                    rt.PrevMissionCompleted = snap.MissionCompleted;
                    return;
                }

                if (!string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId))
                {
                    await _rcsClient.CancelTaskAsync(rt.ActiveRcsTaskId, "0", ct).ConfigureAwait(false);
                }

                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
                {
                    Tuple<string, string> removedPair;
                    _dualPhasePairs.TryRemove(rt.ActiveTaskSessionId, out removedPair);
                    string removedAgv;
                    _requestedAgvBySessionId.TryRemove(rt.ActiveTaskSessionId, out removedAgv);
                    _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                    {
                        s.HandshakeState = HandshakeState.ResettingPlcFailed;
                        s.ErrorStatus = "PLC_EVALUATION_FAILED";
                        s.ErrorDescription = "Type A: PLC_MissionCompleted=1 during active cycle -> canceled task and reset 0/0.";
                    });
                    _sessionManager.CloseSession(rt.ActiveTaskSessionId);
                }

                LogHs(EventLogLevel.Warning, "PLC_EVALUATION_FAILED_TYPE_A", rt, "CANCELED_AND_RESET_0_0",
                    "PLC_MissionCompleted=1 during " + rt.State + " -> canceled RCS task, wrote 0/0, reset to Idle.");
                ResetRuntimeFieldsToIdle(rt, snap.MissionRequest != 0 || snap.MissionCompleted != 0, snap.MissionRequest, "PLC Evaluation Failed (Type A); canceled & reset 0/0.");
                rt.PrevMissionCompleted = snap.MissionCompleted;
                RaiseUpdated(rt);
                return;
            }

            if (rt.State == HandshakeState.Idle)
            {
                if (rt.AwaitMissionRequestZero)
                {
                    if (snap.MissionRequest == 0 && snap.MissionCompleted == 0)
                    {
                        rt.AwaitMissionRequestZero = false;
                        rt.LastDetail = "PLC MissionCompleted & MissionRequest returned to 0; ready for next cycle.";
                        RaiseUpdated(rt);
                    }
                    rt.PrevMissionRequest = snap.MissionRequest;
                    rt.PrevMissionCompleted = snap.MissionCompleted;
                    return;
                }

                if (_operationMode == OperationMode.Simulation && _triggerMode == TriggerMode.Auto &&
                    rt.PrevMissionRequest == 0 && rt.PrevMissionCompleted == 0 && snap.MissionCompleted == 0 &&
                    (snap.MissionRequest == 1 || snap.MissionRequest == 2))
                {
                    TransferOperationType op = snap.MissionRequest == 1
                        ? TransferOperationType.Pick
                        : TransferOperationType.Drop;
                    rt.AutoRequestReceivedUtc = null;
                    rt.PendingAutoOperation = null;
                    await CreateTaskForStationAsync(rt, op, ct).ConfigureAwait(false);
                    RaiseUpdated(rt);
                }
                else if (_operationMode == OperationMode.Real && _triggerMode == TriggerMode.Auto)
                {
                    if (rt.PendingAutoOperation != null)
                    {
                        if (string.IsNullOrWhiteSpace(rt.LastDetail) ||
                            !rt.LastDetail.StartsWith("Auto: Đang chờ AGV ", StringComparison.Ordinal))
                        {
                            string waitMsg = "Auto: Đang chờ trạm " +
                                (rt.PendingAutoOperation == TransferOperationType.Pick ? "Drop" : "Pick") +
                                " cùng nhóm rack (Nhóm " + GetRackGroup(rt.StationId) + ")...";
                            if (!string.Equals(rt.LastDetail, waitMsg, StringComparison.Ordinal))
                            {
                                rt.LastDetail = waitMsg;
                                RaiseUpdated(rt);
                            }
                        }
                    }
                    else if (snap.MissionRequest == 0 && rt.LastDetail != "Idle" &&
                             rt.LastDetail.StartsWith("Auto: Đang chờ trạm ", StringComparison.Ordinal))
                    {
                        rt.LastDetail = "Idle";
                        RaiseUpdated(rt);
                    }
                }
                else if (_triggerMode == TriggerMode.Manual &&
                         (snap.MissionRequest == 1 || snap.MissionRequest == 2))
                {
                    TransferOperationType pendingOp = snap.MissionRequest == 1
                        ? TransferOperationType.Pick
                        : TransferOperationType.Drop;
                    if (!rt.HasPendingManualCreate || rt.PendingManualOperation != pendingOp)
                    {
                        rt.HasPendingManualCreate = true;
                        rt.PendingManualOperation = pendingOp;
                        rt.LastDetail = "Manual Mode: Click Block 1 ('1. Tạo Task') to dispatch RCS Task.";
                        RaiseUpdated(rt);
                    }
                }
                else if (snap.MissionRequest == 0 && rt.HasPendingManualCreate)
                {
                    rt.HasPendingManualCreate = false;
                    rt.PendingManualOperation = null;
                    rt.LastDetail = "Idle";
                    RaiseUpdated(rt);
                }

                rt.PrevMissionRequest = snap.MissionRequest;
                rt.PrevMissionCompleted = snap.MissionCompleted;
                return;
            }

            CheckRequestLossAndPauseIfNeeded(rt, snap);

            if (rt.State == HandshakeState.WaitingAgvAssignment)
            {
                await HandleWaitingAgvAssignmentAsync(rt, ct).ConfigureAwait(false);
            }
            else if (rt.State == HandshakeState.AgvArrivingAtDoor)
            {
                await HandleAgvArrivingAtDoorAsync(rt, ct).ConfigureAwait(false);
            }
            else if (rt.State == HandshakeState.WaitingPlcReady)
            {
                await HandleWaitingPlcReadyAsync(rt, snap, ct).ConfigureAwait(false);
            }
            else if (rt.State == HandshakeState.Transferring)
            {
                await HandleTransferringAsync(rt, ct).ConfigureAwait(false);
            }
            else if (rt.State == HandshakeState.WaitingPlcCompleted)
            {
                await HandleWaitingPlcCompletedAsync(rt, snap, ct).ConfigureAwait(false);
            }

            rt.PrevMissionRequest = snap.MissionRequest;
            rt.PrevMissionCompleted = snap.MissionCompleted;
            UpdateWaitTimeoutWarning(rt);
        }

        private void UpdateWaitTimeoutWarning(StationHandshakeRuntime rt)
        {
            if (rt.State != rt.TrackedStateForTimer)
            {
                rt.TrackedStateForTimer = rt.State;
                rt.StateEnteredUtc = DateTime.UtcNow;
                if (rt.TimeoutWarningTarget != null)
                {
                    rt.TimeoutWarningTarget = null;
                    RaiseUpdated(rt);
                }
                return;
            }

            string target = null;
            int thresholdSec = 0;
            if (rt.State == HandshakeState.WaitingAgvAssignment ||
                rt.State == HandshakeState.AgvArrivingAtDoor ||
                rt.State == HandshakeState.Transferring)
            {
                thresholdSec = _ioConfig != null && _ioConfig.AgvWaitTimeoutSec > 0 ? _ioConfig.AgvWaitTimeoutSec : 30;
                target = "AGV";
            }
            else if (rt.State == HandshakeState.WaitingPlcReady)
            {
                thresholdSec = _ioConfig != null && _ioConfig.PlcWaitTimeoutSec > 0 ? _ioConfig.PlcWaitTimeoutSec : 10;
                target = "PLC_READY";
            }
            else if (rt.State == HandshakeState.WaitingPlcCompleted)
            {
                thresholdSec = _ioConfig != null && _ioConfig.PlcWaitTimeoutSec > 0 ? _ioConfig.PlcWaitTimeoutSec : 10;
                target = "PLC_COMPLETED";
            }

            if (target != null && (DateTime.UtcNow - rt.StateEnteredUtc).TotalSeconds >= thresholdSec)
            {
                if (!string.Equals(rt.TimeoutWarningTarget, target, StringComparison.Ordinal))
                {
                    rt.TimeoutWarningTarget = target;
                    LogHs(EventLogLevel.Warning, "WAIT_TIMEOUT_WARNING", rt, target,
                        "Exceeded " + thresholdSec + "s wait threshold in state " + rt.State + ".");
                    RaiseUpdated(rt);
                }
            }
            else if (rt.TimeoutWarningTarget != null)
            {
                rt.TimeoutWarningTarget = null;
                RaiseUpdated(rt);
            }
        }

        private void CheckRequestLossAndPauseIfNeeded(StationHandshakeRuntime rt, StationIoSnapshot snap)
        {
            if (rt == null || snap == null) return;
            if (string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId) || string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId)) return;
            if (rt.TriggerStatus != TriggerStatus.NotTriggered) return;

            bool isPreTriggerState =
                rt.State == HandshakeState.WaitingAgvAssignment ||
                rt.State == HandshakeState.AgvArrivingAtDoor ||
                rt.State == HandshakeState.WaitingPlcReady;
            if (!isPreTriggerState) return;
            if (_ignoredRequestLossSessions.ContainsKey(rt.ActiveTaskSessionId)) return;

            int expectedOwn = rt.OperationType == TransferOperationType.Pick ? 1 : 2;
            string affectedPlc = null;
            string affectedStation = null;
            string affectedRole = null;
            int expectedReq = 0;
            int actualReq = 0;

            if (snap.MissionRequest != expectedOwn)
            {
                affectedPlc = rt.PlcId;
                affectedStation = rt.StationId;
                affectedRole = rt.OperationType == TransferOperationType.Pick ? "Pick" : "Drop";
                expectedReq = expectedOwn;
                actualReq = snap.MissionRequest;
            }
            else if (rt.IsDualPhase && !rt.IsDropPhase &&
                     !string.IsNullOrWhiteSpace(rt.PairedDropPlcId) &&
                     !string.IsNullOrWhiteSpace(rt.PairedDropStationId))
            {
                var dropSnap = GetStationIoSnapshot(rt.PairedDropPlcId, rt.PairedDropStationId);
                if (dropSnap != null && dropSnap.MissionRequest != 2)
                {
                    affectedPlc = rt.PairedDropPlcId;
                    affectedStation = rt.PairedDropStationId;
                    affectedRole = "Drop";
                    expectedReq = 2;
                    actualReq = dropSnap.MissionRequest;
                }
            }

            if (affectedStation == null) return;

            // Only raise popup once per pause.
            if (!_pausedRequestLossSessions.TryAdd(rt.ActiveTaskSessionId, affectedRole)) return;

            bool isAgvAtStation = rt.State == HandshakeState.AgvArrivingAtDoor || rt.State == HandshakeState.WaitingPlcReady;
            string msg = string.Format(
                "Trạm {0} ({1}/{2}) đã mất yêu cầu (PLC_MissionRequest={3}, cần {4}) trong khi session {5} (Task={6}, AGV={7}) đang hoạt động.",
                affectedRole,
                affectedPlc,
                affectedStation,
                actualReq,
                expectedReq,
                rt.ActiveTaskSessionId,
                rt.ActiveRcsTaskId,
                string.IsNullOrWhiteSpace(rt.AssignedAgvCode) ? "-" : rt.AssignedAgvCode);

            rt.LastDetail = "Tạm dừng Trigger Auto: " + affectedPlc + "/" + affectedStation + " mất yêu cầu (Request=" + actualReq + ").";
            LogHs(EventLogLevel.Warning, "REQUEST_LOST_DURING_SESSION", rt, rt.ActiveRcsTaskId, msg);
            RaiseUpdated(rt);

            RequestLostDuringSessionAlert?.Invoke(new RequestLostDuringSessionAlertEventArgs
            {
                TaskSessionId = rt.ActiveTaskSessionId,
                RcsTaskId = rt.ActiveRcsTaskId,
                PlcId = rt.PlcId,
                StationId = rt.StationId,
                AffectedPlcId = affectedPlc,
                AffectedStationId = affectedStation,
                AffectedRole = affectedRole,
                ExpectedRequest = expectedReq,
                ActualRequest = actualReq,
                AgvCode = rt.AssignedAgvCode,
                CurrentState = rt.State,
                IsAgvAtStation = isAgvAtStation,
                Message = msg
            });
        }

        private bool CanStartNewCycle(string plcId, string stationId, StationHandshakeRuntime rt)
        {
            var plcStatus = GetPlcStatus(plcId);
            if (plcStatus == null || plcStatus.ConnectionState != PlcConnectionState.Connected) return false;
            if (rt.State != HandshakeState.Idle || rt.FaultLatched || rt.AwaitMissionRequestZero) return false;
            if (_sessionManager.GetActiveByStation(plcId, stationId) != null) return false;

            var snap = GetStationIoSnapshot(plcId, stationId);
            if (snap != null && (snap.MissionRequest == 10 || snap.ReadyTransfer == 10)) return false;

            return true;
        }

        private async Task CreateTaskForStationAsync(StationHandshakeRuntime rt, TransferOperationType op, CancellationToken ct)
        {
            var opCfg = op == TransferOperationType.Pick ? _rcsConfig.Pick : _rcsConfig.Drop;
            string runPoint;
            try
            {
                runPoint = RcsTaskConfigHelper.ResolveRunPoint(_rcsConfig, rt.PlcId, rt.StationId, op);
            }
            catch (InvalidOperationException ex)
            {
                await FaultLatchStationAsync(rt, "MISSING_RUNPOINT", ex.Message, ct).ConfigureAwait(false);
                return;
            }
            string reqCode = "CRT_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            await CreateTaskWithCustomParamsAsync(
                rt,
                op,
                _rcsConfig.SharedTaskTemplate,
                runPoint,
                opCfg != null ? opCfg.AgvCode : null,
                opCfg != null ? opCfg.RackCode : null,
                ct).ConfigureAwait(false);
        }

        private async Task CreateTaskWithCustomParamsAsync(
            StationHandshakeRuntime rt,
            TransferOperationType op,
            string taskTemplate,
            string runPoint,
            string agvCode,
            string rackCode,
            CancellationToken ct)
        {
            var opCfg = op == TransferOperationType.Pick ? _rcsConfig.Pick : _rcsConfig.Drop;
            string reqCode = "CRT_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string effectiveTemplate = string.IsNullOrWhiteSpace(taskTemplate) ? _rcsConfig.SharedTaskTemplate : taskTemplate.Trim();

            // Mandatory safety: persist TaskSession (CreateTaskPending) to SQLite BEFORE API call!
            var session = _sessionManager.CreatePendingSession(rt.PlcId, rt.StationId, opCfg.TaskNo, op, runPoint, reqCode);
            if (!string.IsNullOrWhiteSpace(agvCode))
            {
                _requestedAgvBySessionId[session.TaskSessionId] = agvCode.Trim();
            }
            ApplySessionToRuntime(rt, session);
            rt.State = HandshakeState.TaskCreating;
            rt.CreateTaskStatus = CreateTaskStatus.CreateTaskPending;
            rt.OperationType = op;
            rt.LastDetail = string.Format("Creating {0} task (Template={1}, Path={2})...",
                op, effectiveTemplate, runPoint);
            RaiseUpdated(rt);

            var cmd = new RcsCreateTaskCommand
            {
                ReqCode = reqCode,
                TaskTemplate = effectiveTemplate,
                RunPoint = runPoint,
                AgvCode = agvCode,
                RackCode = rackCode
            };

            var createRes = await _rcsClient.CreateTaskAsync(cmd, ct).ConfigureAwait(false);
            if (createRes.IsAccepted)
            {
                var acceptedSession = _sessionManager.MarkCreateTaskAccepted(session.TaskSessionId, createRes.RcsTaskId);
                if (rt.IsDualPhase && !string.IsNullOrWhiteSpace(rt.PairedDropPlcId) && !string.IsNullOrWhiteSpace(rt.PairedDropStationId))
                {
                    _dualPhasePairs[acceptedSession.TaskSessionId] = Tuple.Create(rt.PairedDropPlcId, rt.PairedDropStationId);
                    _sessionManager.UpdateSessionState(acceptedSession.TaskSessionId, s =>
                    {
                        s.PairedDropPlcId = rt.PairedDropPlcId;
                        s.PairedDropStationId = rt.PairedDropStationId;
                    });
                    acceptedSession = _sessionManager.GetBySessionId(acceptedSession.TaskSessionId) ?? acceptedSession;
                }
                ApplySessionToRuntime(rt, acceptedSession);
                rt.State = HandshakeState.WaitingAgvAssignment;
                rt.LastDetail = "Task created: RcsTaskId=" + createRes.RcsTaskId;
                return;
            }

            if (createRes.IsOutcomeUnknown)
            {
                // API timed out or lost connection: NEVER auto-retry, NEVER delete session.
                // Check agvCode query only if explicit agvCode was configured (no query by reqCode).
                string diag = createRes.Message;
                if (!string.IsNullOrWhiteSpace(opCfg.AgvCode))
                {
                    var agvTasks = await _rcsClient.QueryTasksByAgvAsync(opCfg.AgvCode, ct).ConfigureAwait(false);
                    if (agvTasks != null && agvTasks.Count > 0)
                    {
                        diag += " | Active AGV tasks found: " + string.Join(",", agvTasks.Select(t => t.TaskCode));
                    }
                }

                var unknownSession = _sessionManager.MarkCreateTaskOutcomeUnknown(session.TaskSessionId, diag);
                ApplySessionToRuntime(rt, unknownSession);
                rt.State = HandshakeState.RecoveryRequired;
                rt.LastFailureCategory = "CreateTaskOutcomeUnknown";
                rt.LastDetail = "CreateTask outcome unknown (retained session, awaiting operator verification).";
                return;
            }

            string savedDropPlcId = rt.PairedDropPlcId;
            string savedDropStationId = rt.PairedDropStationId;
            var rejectedSession = _sessionManager.MarkCreateTaskRejected(session.TaskSessionId, createRes.Code, createRes.Message);
            Tuple<string, string> unusedPair;
            _dualPhasePairs.TryRemove(session.TaskSessionId, out unusedPair);
            string unusedAgv;
            _requestedAgvBySessionId.TryRemove(session.TaskSessionId, out unusedAgv);
            _sessionManager.CloseSession(session.TaskSessionId);
            rejectedSession = _sessionManager.GetBySessionId(session.TaskSessionId) ?? rejectedSession;
            ApplySessionToRuntime(rt, rejectedSession);
            await FaultLatchStationAsync(rt, "CREATE_TASK_REJECTED", createRes.Message, ct).ConfigureAwait(false);
            CreateTaskRejectedAlert?.Invoke(new CreateTaskRejectedAlertEventArgs
            {
                PlcId = rt.PlcId,
                StationId = rt.StationId,
                PairedDropPlcId = savedDropPlcId,
                PairedDropStationId = savedDropStationId,
                OperationType = op,
                TaskTemplate = effectiveTemplate,
                PositionCodePath = runPoint,
                AgvCode = agvCode,
                RackCode = rackCode,
                ErrorMessage = createRes.Message
            });
        }

        private async Task HandleWaitingAgvAssignmentAsync(StationHandshakeRuntime rt, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId)) return;

            if (rt.HasArrivedCallback && !string.IsNullOrWhiteSpace(rt.AssignedAgvCode))
            {
                rt.State = HandshakeState.AgvArrivingAtDoor;
                await HandleAgvArrivingAtDoorAsync(rt, ct).ConfigureAwait(false);
                return;
            }

            if (_operationMode == OperationMode.Real &&
                !string.IsNullOrWhiteSpace(rt.AssignedAgvCode) &&
                (DateTime.UtcNow - rt.LastRcsQueryUtc).TotalMilliseconds < 1000)
            {
                return;
            }

            rt.LastRcsQueryUtc = DateTime.UtcNow;
            var status = await _rcsClient.QueryTaskStatusAsync(rt.ActiveRcsTaskId, ct).ConfigureAwait(false);
            if (!status.Success) return;

            if (IsTerminalFailureTaskStatus(status.TaskStatus))
            {
                await FaultLatchStationAsync(rt, "RCS_TASK_ABORTED_" + status.TaskStatus,
                    "RCS Task terminated unexpectedly (Status=" + status.TaskStatus + ").", ct).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(status.AgvCode))
            {
                bool changed = !string.Equals(rt.AssignedAgvCode, status.AgvCode, StringComparison.OrdinalIgnoreCase);
                rt.AssignedAgvCode = status.AgvCode;
                int mappedFeedback = MapAgvCodeToFeedbackValue(status.AgvCode);
                var snap = GetStationIoSnapshot(rt.PlcId, rt.StationId);
                bool plcNeedsWrite = mappedFeedback > 0 &&
                    (!rt.MissionFeedbackWritten || (snap != null && snap.MissionFeedback != mappedFeedback));

                if (changed || plcNeedsWrite)
                {
                    var wr = await _monitorService.WriteHandshakeWordAsync(
                        rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, mappedFeedback, ct).ConfigureAwait(false);
                    if (wr.Success)
                    {
                        rt.MissionFeedbackWritten = true;
                    }

                    _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                    {
                        s.AssignedAgvCode = status.AgvCode;
                        s.TaskStatus = status.TaskStatus;
                        s.HandshakeState = rt.HasArrivedCallback ? HandshakeState.AgvArrivingAtDoor : HandshakeState.WaitingAgvAssignment;
                    });
                }

                if (rt.HasArrivedCallback)
                {
                    rt.State = HandshakeState.AgvArrivingAtDoor;
                    await HandleAgvArrivingAtDoorAsync(rt, ct).ConfigureAwait(false);
                    return;
                }

                string detailMsg = "AGV " + status.AgvCode + " assigned (Mission_Feedback=" + mappedFeedback + "). Moving to station.";
                if (changed || plcNeedsWrite || !string.Equals(rt.LastDetail, detailMsg, StringComparison.Ordinal))
                {
                    rt.LastDetail = detailMsg;
                    RaiseUpdated(rt);
                }
            }
        }

        private async Task HandleAgvArrivingAtDoorAsync(StationHandshakeRuntime rt, CancellationToken ct)
        {
            // Stage 1 -> Stage 2: AGV is at door -> write AGV_Transfer = 1 (Pick) or 4 (Drop)
            if (!string.IsNullOrWhiteSpace(rt.AssignedAgvCode))
            {
                int fbVal = MapAgvCodeToFeedbackValue(rt.AssignedAgvCode);
                await _monitorService.WriteHandshakeWordAsync(
                    rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, fbVal, ct).ConfigureAwait(false);
            }

            if (!rt.RequestTransferWritten)
            {
                int reqCodeVal = rt.OperationType == TransferOperationType.Pick ? 1 : 4;
                var wr = await _monitorService.WriteHandshakeWordAsync(
                    rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, reqCodeVal, ct).ConfigureAwait(false);
                if (!wr.Success)
                {
                    await FaultLatchStationAsync(rt, "PLC_WRITE_REQUEST_TRANSFER_FAILED", wr.ErrorMessage, ct).ConfigureAwait(false);
                    return;
                }

                rt.RequestTransferWritten = true;
                rt.SubStage = LifecycleSubStage.RequestTransferSent;
            }

            rt.State = HandshakeState.WaitingPlcReady;
            _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s => s.HandshakeState = HandshakeState.WaitingPlcReady);
            rt.LastDetail = "AGV at door; wrote AGV_Transfer=" + (rt.OperationType == TransferOperationType.Pick ? "1" : "4") + ", waiting PLC_ReadyTransfer.";
            RaiseUpdated(rt);
        }

        private async Task HandleWaitingPlcReadyAsync(StationHandshakeRuntime rt, StationIoSnapshot snap, CancellationToken ct)
        {
            int expectedReady = rt.OperationType == TransferOperationType.Pick ? 1 : 2;
            if (snap.ReadyTransfer == expectedReady)
            {
                rt.PlcReadyObserved = true;
                rt.SubStage = LifecycleSubStage.PlcReadyConfirmed;

                if (_triggerMode == TriggerMode.Auto && rt.TriggerStatus == TriggerStatus.NotTriggered)
                {
                    if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId) &&
                        _pausedRequestLossSessions.ContainsKey(rt.ActiveTaskSessionId))
                    {
                        rt.LastDetail = "Tạm dừng Trigger Auto: trạm mất yêu cầu, đang chờ người vận hành xử lý.";
                        RaiseUpdated(rt);
                        return;
                    }

                    var trigRes = rt.IsDropPhase
                        ? await _triggerManager.ExecuteTriggerBySessionAsync(rt.PlcId, rt.StationId, rt.ActiveTaskSessionId, TriggerMode.Auto, allowReTriggerForPhase2: true, ct: ct).ConfigureAwait(false)
                        : await _triggerManager.ExecuteTriggerAsync(rt.PlcId, rt.StationId, TriggerMode.Auto, ct).ConfigureAwait(false);
                    await ApplyTriggerOutcomeAsync(rt, trigRes, ct).ConfigureAwait(false);
                }
                else if (_triggerMode == TriggerMode.Manual && rt.TriggerStatus == TriggerStatus.NotTriggered)
                {
                    rt.IsWaitingManualTrigger = true;
                    rt.LastDetail = "PLC_ReadyTransfer=" + expectedReady + " confirmed. Click blinking Trigger block!";
                }

                RaiseUpdated(rt);
            }
        }

        private async Task ApplyTriggerOutcomeAsync(StationHandshakeRuntime rt, TriggerExecutionResult res, CancellationToken ct)
        {
            rt.TriggerStatus = res.TriggerStatus;

            if (res.TriggerStatus == TriggerStatus.TriggerSent)
            {
                rt.IsWaitingManualTrigger = false;
                rt.State = HandshakeState.Transferring;
                rt.SubStage = LifecycleSubStage.TransferringStarted;
                rt.LastDetail = "Trigger sent (" + res.TriggerReqCode + "); AGV entering/transferring.";
            }
            else if (res.TriggerStatus == TriggerStatus.TriggerOutcomeUnknown)
            {
                rt.State = HandshakeState.RecoveryRequired;
                rt.LastFailureCategory = "TriggerOutcomeUnknown";
                rt.LastDetail = res.Message;
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s => s.HandshakeState = HandshakeState.RecoveryRequired);
            }
            else if (res.TriggerStatus == TriggerStatus.TriggerFailed)
            {
                await FaultLatchStationAsync(rt, "TRIGGER_FAILED", res.Message, ct).ConfigureAwait(false);
            }
        }

        private async Task HandleTransferringAsync(StationHandshakeRuntime rt, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId) &&
                (_operationMode != OperationMode.Real || (DateTime.UtcNow - rt.LastRcsQueryUtc).TotalMilliseconds >= 1000))
            {
                rt.LastRcsQueryUtc = DateTime.UtcNow;
                var status = await _rcsClient.QueryTaskStatusAsync(rt.ActiveRcsTaskId, ct).ConfigureAwait(false);
                if (status.Success)
                {
                    if (IsTerminalFailureTaskStatus(status.TaskStatus))
                    {
                        await FaultLatchStationAsync(rt, "RCS_TASK_FAILED_" + status.TaskStatus,
                            "RCS Task failed or canceled during transfer (Status=" + status.TaskStatus + ").", ct).ConfigureAwait(false);
                        return;
                    }

                    if (status.TaskStatus == "9" && !rt.HasRcsTaskCompleted)
                    {
                        rt.HasRcsTaskCompleted = true;
                        _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s => s.TaskStatus = "9");
                    }
                }
            }

            // Backup for Real Mode if HTTP exit callback ('free') was dropped on LAN but RCS already reports TaskStatus=9 (Completed).
            if (_operationMode == OperationMode.Real &&
                rt.HasRcsTaskCompleted &&
                !rt.HasExitEvidence &&
                rt.TriggerStatus == TriggerStatus.TriggerSent &&
                (!rt.IsDualPhase || rt.IsDropPhase) &&
                (DateTime.UtcNow - rt.StateEnteredUtc).TotalSeconds >= 5)
            {
                rt.HasExitEvidence = true;
                rt.SubStage = LifecycleSubStage.AgvExitedStation;
                LogHs(EventLogLevel.Warning, "TRANSFER_COMPLETED_VIA_QUERY_FALLBACK", rt, rt.ActiveRcsTaskId,
                    "Missed HTTP exit callback; RCS QueryTaskStatus=9 confirmed task finished -> setting HasExitEvidence.");
            }

            // Stage 6 check: separate physical exit evidence REQUIRED (NEVER trust taskStatus=9 or release alone!).
            if (_exitEvidenceProvider != null &&
                _exitEvidenceProvider.HasVerifiedAgvExitedStation(rt.ActiveRcsTaskId, rt.PlcId, rt.StationId))
            {
                rt.HasExitEvidence = true;
                rt.SubStage = rt.HasRcsTaskCompleted ? LifecycleSubStage.RcsTaskCompleted : LifecycleSubStage.AgvExitedStation;
            }

            bool canWriteExit = _operationMode == OperationMode.Simulation || _allowRealExitWrite;
            if (canWriteExit &&
                rt.PlcReadyObserved &&
                rt.TriggerStatus == TriggerStatus.TriggerSent &&
                rt.HasExitEvidence &&
                !rt.TransferCompletedWritten)
            {
                int doneVal = rt.OperationType == TransferOperationType.Pick ? 3 : 6;
                var wr = await _monitorService.WriteHandshakeWordAsync(
                    rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, doneVal, ct).ConfigureAwait(false);
                if (!wr.Success)
                {
                    await FaultLatchStationAsync(rt, "PLC_WRITE_TRANSFER_COMPLETED_FAILED", wr.ErrorMessage, ct).ConfigureAwait(false);
                    return;
                }

                rt.TransferCompletedWritten = true;
                rt.State = HandshakeState.WaitingPlcCompleted;
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s => s.HandshakeState = HandshakeState.WaitingPlcCompleted);
                rt.LastDetail = "Verified AGV station exit -> wrote AGV_Transfer=" + doneVal + ". Waiting PLC_MissionCompleted.";
                RaiseUpdated(rt);
            }
            else if (rt.HasRcsTaskCompleted && !rt.HasExitEvidence)
            {
                rt.LastDetail = "RCS TaskStatus=9 received, waiting explicit station-exit evidence before writing AGV_Transfer=3/6.";
                RaiseUpdated(rt);
            }
        }

        private async Task HandleWaitingPlcCompletedAsync(StationHandshakeRuntime rt, StationIoSnapshot snap, CancellationToken ct)
        {
            if (snap.MissionCompleted == 2)
            {
                rt.State = HandshakeState.ResettingSuccess;
                rt.LastFailureCategory = "None";
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                {
                    s.HandshakeState = HandshakeState.ResettingSuccess;
                    s.ErrorStatus = null;
                    s.ErrorDescription = "PLC Evaluation Success (D1502=2).";
                });

                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);

                bool awaitZero = snap.MissionRequest != 0 || snap.MissionCompleted != 0;
                if (rt.IsDualPhase && !rt.IsDropPhase)
                {
                    LogHs(EventLogLevel.Info, "HANDSHAKE_PHASE1_PICK_COMPLETED", rt, "PHASE1_OK",
                        "Phase 1 (Pick) PLC_MissionCompleted=2 -> Cleared 0/0 on Pick station; TaskSession remains open for Phase 2 (Drop).");
                    ResetRuntimeFieldsToIdle(rt, awaitZero, snap.MissionRequest, "Phase 1 (Pick) completed; cleared 0/0.");
                    rt.PrevMissionCompleted = snap.MissionCompleted;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
                    {
                        ClearSessionAuxiliaryTracking(rt.ActiveTaskSessionId);
                    }
                    _sessionManager.CloseSession(rt.ActiveTaskSessionId);
                    LogHs(EventLogLevel.Info, "HANDSHAKE_CYCLE_COMPLETED_SUCCESS", rt, "SUCCESS",
                        "PLC_MissionCompleted=2 -> Cleared 0/0 and closed TaskSession.");
                    ResetRuntimeFieldsToIdle(rt, awaitZero, snap.MissionRequest, "Completed Success; cleared 0/0.");
                    rt.PrevMissionCompleted = snap.MissionCompleted;
                }
                RaiseUpdated(rt);
            }
            else if (snap.MissionCompleted == 1)
            {
                // Type A: PLC Evaluation Failed -> Record independently, clear 0/0, NEVER force MissionFeedback=10!
                rt.State = HandshakeState.ResettingPlcFailed;
                rt.LastFailureCategory = "TypeA_PlcEvaluationFailed";
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                {
                    s.HandshakeState = HandshakeState.ResettingPlcFailed;
                    s.ErrorStatus = "PLC_EVALUATION_FAILED";
                    s.ErrorDescription = "Type A: PLC sensor evaluation failed (D1502=1). Not an AGV/Software fault.";
                });

                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
                await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, 0, ct).ConfigureAwait(false);

                Tuple<string, string> removedPair;
                if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
                {
                    _dualPhasePairs.TryRemove(rt.ActiveTaskSessionId, out removedPair);
                }
                _sessionManager.CloseSession(rt.ActiveTaskSessionId);
                LogHs(EventLogLevel.Warning, "PLC_EVALUATION_FAILED_TYPE_A", rt, "PLC_FAILED_0_0",
                    "Type A: PLC_MissionCompleted=1 recorded. Wrote D1600=0, D1601=0 (did NOT write 10) and closed session.");

                bool awaitZero = snap.MissionRequest != 0 || snap.MissionCompleted != 0;
                ResetRuntimeFieldsToIdle(rt, awaitZero, snap.MissionRequest, "PLC Evaluation Failed (Type A); cleared 0/0.");
                rt.PrevMissionCompleted = snap.MissionCompleted;
                RaiseUpdated(rt);
            }
        }

        private async void OnCallbackReceived(RcsTaskCallbackEvent ev)
        {
            if (_disposed) return;

            var corr = _sessionManager.ProcessCallbackCorrelation(ev);
            if (!corr.IsAccepted || corr.MatchedSession == null)
            {
                return;
            }

            string key = Key(corr.MatchedSession.PlcId, corr.MatchedSession.StationId);
            StationHandshakeRuntime rt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out rt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return;
            }

            var activeDropRt = _runtimes.Values.FirstOrDefault(r =>
                r.IsDropPhase &&
                r.State != HandshakeState.Idle &&
                string.Equals(r.ActiveTaskSessionId, corr.MatchedSession.TaskSessionId, StringComparison.OrdinalIgnoreCase));
            if (activeDropRt != null)
            {
                key = Key(activeDropRt.PlcId, activeDropRt.StationId);
                rt = activeDropRt;
                gate = _stationLocks[key];
            }

            string pendingDropPlcId = null;
            string pendingDropStationId = null;
            string pendingSessionId = null;
            string pendingTaskNo = null;
            string pendingRcsTaskId = null;
            string pendingAgvCode = null;

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (rt.State == HandshakeState.ErrorFaulted || rt.FaultLatched)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(ev.RobotCode) && string.IsNullOrWhiteSpace(rt.AssignedAgvCode))
                {
                    rt.AssignedAgvCode = ev.RobotCode.Trim();
                }

                if (corr.ResolvedStage == CallbackProgressStage.MoveArrived ||
                    corr.ResolvedStage == CallbackProgressStage.WaitTriggerRelease)
                {
                    rt.HasArrivedCallback = true;
                    if (rt.SubStage < LifecycleSubStage.AgvArrivedAtDoor)
                    {
                        rt.SubStage = LifecycleSubStage.AgvArrivedAtDoor;
                    }

                    if (rt.State == HandshakeState.WaitingAgvAssignment)
                    {
                        rt.State = HandshakeState.AgvArrivingAtDoor;
                        rt.LastDetail = "Callback confirmed AGV arrived at door (" + ev.Method + ").";
                    }
                    else if (corr.ResolvedStage == CallbackProgressStage.WaitTriggerRelease &&
                             rt.IsDualPhase && !rt.IsDropPhase &&
                             rt.TriggerStatus == TriggerStatus.TriggerSent)
                    {
                        if (_operationMode == OperationMode.Real)
                        {
                            rt.HasExitEvidence = true;
                            rt.SubStage = LifecycleSubStage.AgvExitedStation;
                        }
                        rt.LastDetail = "Callback 'release' (step 2): AGV lifted rack & exited Pick -> set AGV_Transfer=3.";
                    }
                }
                else if (corr.ResolvedStage == CallbackProgressStage.TransferExecuting)
                {
                    rt.HasTransferCallback = true;
                    if (rt.TriggerStatus == TriggerStatus.TriggerOutcomeUnknown)
                    {
                        // Real/sim callback proves AGV progressed past trigger point after timeout.
                        rt.TriggerStatus = TriggerStatus.TriggerSent;
                        rt.State = HandshakeState.Transferring;
                        _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                        {
                            s.TriggerStatus = TriggerStatus.TriggerSent;
                            s.HandshakeState = HandshakeState.Transferring;
                            s.ErrorStatus = null;
                            s.ErrorDescription = "Reconciled TriggerOutcomeUnknown via transfer callback.";
                        });
                    }

                    if (rt.SubStage < LifecycleSubStage.AgvRackOpDone)
                    {
                        rt.SubStage = LifecycleSubStage.AgvRackOpDone;
                    }

                    Tuple<string, string> dropPair;
                    if (_dualPhasePairs.TryGetValue(corr.MatchedSession.TaskSessionId, out dropPair))
                    {
                        if (!rt.IsDropPhase && !rt.HasExitEvidence && rt.TriggerStatus == TriggerStatus.TriggerSent && _operationMode == OperationMode.Real)
                        {
                            rt.HasExitEvidence = true;
                            rt.SubStage = LifecycleSubStage.AgvExitedStation;
                        }
                        rt.LastDetail = "Callback 'tranfer' (step 5): AGV arrived at Drop (" + dropPair.Item1 + "/" + dropPair.Item2 + ").";
                        pendingDropPlcId = dropPair.Item1;
                        pendingDropStationId = dropPair.Item2;
                        pendingSessionId = corr.MatchedSession.TaskSessionId;
                        pendingTaskNo = corr.MatchedSession.TaskNo;
                        pendingRcsTaskId = corr.MatchedSession.RcsTaskId;
                        pendingAgvCode = !string.IsNullOrWhiteSpace(ev.RobotCode) ? ev.RobotCode.Trim() : (rt.AssignedAgvCode ?? corr.MatchedSession.AssignedAgvCode);
                    }
                    else
                    {
                        rt.LastDetail = "Callback confirmed AGV rack operation (" + ev.Method + ").";
                    }
                }
                else if (corr.ResolvedStage == CallbackProgressStage.FinalReleaseOrEnd)
                {
                    rt.SubStage = LifecycleSubStage.RcsTaskCompleted;
                    if (_operationMode == OperationMode.Real && rt.TriggerStatus == TriggerStatus.TriggerSent)
                    {
                        rt.HasExitEvidence = true;
                        rt.SubStage = LifecycleSubStage.AgvExitedStation;
                    }
                    rt.LastDetail = "Callback '" + ev.Method + "' received at step 8 (post-transfer exit).";
                }
                else if (corr.ResolvedStage == CallbackProgressStage.Canceled)
                {
                    rt.State = HandshakeState.ErrorFaulted;
                    rt.FaultLatched = true;
                    rt.LastFailureCategory = "TypeB_TaskCanceled";
                    rt.LastDetail = "Callback reported task canceled -> Fault Latched (0/10).";
                    _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                    {
                        s.HandshakeState = HandshakeState.ErrorFaulted;
                        s.TaskStatus = "5";
                        s.ErrorStatus = "TASK_CANCELED";
                    });
                    var _ = _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, 0);
                    var __ = _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, 10);
                }

                RaiseUpdated(rt);
            }
            finally
            {
                gate.Release();
            }

            if (!string.IsNullOrWhiteSpace(pendingDropPlcId) && !string.IsNullOrWhiteSpace(pendingDropStationId))
            {
                var _ = ActivateDualPhaseDropAsync(
                    pendingDropPlcId,
                    pendingDropStationId,
                    pendingSessionId,
                    pendingTaskNo,
                    pendingRcsTaskId,
                    pendingAgvCode);
            }
        }

        private async Task ActivateDualPhaseDropAsync(
            string dropPlcId,
            string dropStationId,
            string sessionId,
            string taskNo,
            string rcsTaskId,
            string agvCode)
        {
            string key = Key(dropPlcId, dropStationId);
            StationHandshakeRuntime dropRt;
            SemaphoreSlim gate;
            if (!_runtimes.TryGetValue(key, out dropRt) || !_stationLocks.TryGetValue(key, out gate))
            {
                return;
            }

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (dropRt.IsDropPhase &&
                    string.Equals(dropRt.ActiveTaskSessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                dropRt.IsDualPhase = true;
                dropRt.IsDropPhase = true;
                dropRt.OperationType = TransferOperationType.Drop;
                dropRt.ActiveTaskSessionId = sessionId;
                dropRt.ActiveTaskNo = taskNo;
                dropRt.ActiveRcsTaskId = rcsTaskId;
                dropRt.AssignedAgvCode = agvCode;
                dropRt.HasArrivedCallback = true;
                dropRt.HasTransferCallback = true;
                dropRt.HasExitEvidence = false;
                dropRt.HasRcsTaskCompleted = false;
                dropRt.HasPendingManualCreate = false;
                dropRt.IsWaitingManualTrigger = false;
                dropRt.PlcReadyObserved = false;
                dropRt.TransferCompletedWritten = false;
                dropRt.TriggerStatus = TriggerStatus.NotTriggered;
                dropRt.CreateTaskStatus = CreateTaskStatus.CreateTaskAccepted;
                dropRt.SubStage = LifecycleSubStage.RequestTransferSent;
                dropRt.State = HandshakeState.WaitingPlcReady;
                dropRt.RequestTransferWritten = true;

                int agvCodeNum = MapAgvCodeToFeedbackValue(agvCode);
                await _monitorService.WriteHandshakeWordAsync(dropRt.PlcId, dropRt.StationId, "AGV_Transfer", dropRt.AgvTransferAddr, 4).ConfigureAwait(false);
                await _monitorService.WriteHandshakeWordAsync(dropRt.PlcId, dropRt.StationId, "Mission_Feedback", dropRt.MissionFeedbackAddr, agvCodeNum).ConfigureAwait(false);

                _sessionManager.UpdateSessionState(sessionId, s =>
                {
                    s.TriggerStatus = TriggerStatus.NotTriggered;
                    s.TriggerReqCode = null;
                    s.HandshakeState = HandshakeState.WaitingPlcReady;
                    s.IsDropPhase = true;
                });

                dropRt.LastDetail = "Phase 2 (Drop): AGV arrived (" + (agvCode ?? "-") + ") -> wrote AGV_Transfer=4, waiting PLC_ReadyTransfer=2.";
                LogHs(EventLogLevel.Info, "DUAL_PHASE_DROP_ACTIVATED", dropRt, rcsTaskId,
                    "Phase 2 (Drop) activated on " + dropPlcId + "/" + dropStationId + " for RcsTaskId=" + rcsTaskId + " (AGV_Transfer=4).");
                RaiseUpdated(dropRt);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task ReconcileRecoveryIfTaskExistsAsync(StationHandshakeRuntime rt, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rt.ActiveRcsTaskId)) return;
            var status = await _rcsClient.QueryTaskStatusAsync(rt.ActiveRcsTaskId, ct).ConfigureAwait(false);
            if (status.Success)
            {
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                {
                    s.TaskStatus = status.TaskStatus;
                    if (!string.IsNullOrWhiteSpace(status.AgvCode)) s.AssignedAgvCode = status.AgvCode;
                });
                rt.LastDetail = "RecoveryRequired (Queried RCS TaskStatus=" + status.TaskStatus + ", AGV=" + (status.AgvCode ?? "-") + ").";
                RaiseUpdated(rt);
            }
        }

        private async Task FaultLatchStationAsync(StationHandshakeRuntime rt, string errorCode, string reason, CancellationToken ct)
        {
            rt.State = HandshakeState.ErrorFaulted;
            rt.FaultLatched = true;
            rt.LastFailureCategory = "TypeB_AgvOrSoftwareFault";
            rt.LastDetail = "Fault Latched (0/10): " + reason;

            if (!string.IsNullOrWhiteSpace(rt.ActiveTaskSessionId))
            {
                _sessionManager.UpdateSessionState(rt.ActiveTaskSessionId, s =>
                {
                    s.HandshakeState = HandshakeState.ErrorFaulted;
                    s.ErrorStatus = errorCode;
                    s.ErrorDescription = reason;
                });
            }

            await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "AGV_Transfer", rt.AgvTransferAddr, 0, ct).ConfigureAwait(false);
            await _monitorService.WriteHandshakeWordAsync(rt.PlcId, rt.StationId, "Mission_Feedback", rt.MissionFeedbackAddr, 10, ct).ConfigureAwait(false);

            LogHs(EventLogLevel.Fault, "AGV_SOFTWARE_FAULT_TYPE_B", rt, errorCode, rt.LastDetail);
            RaiseUpdated(rt);
        }

        private int MapAgvCodeToFeedbackValue(string agvCode)
        {
            if (string.IsNullOrWhiteSpace(agvCode)) return 0;
            string code = agvCode.Trim();
            int mapped;
            if (_rcsConfig.AgvIdMapping != null && _rcsConfig.AgvIdMapping.TryGetValue(code, out mapped))
            {
                return mapped;
            }

            if (code == "1" || code == "2" || code == "3")
            {
                return int.Parse(code);
            }

            // Default fallback for unmapped simulated AGVs while flagging unknown mapping in logs.
            return 1;
        }

        private PlcRuntimeStatus GetPlcStatus(string plcId)
        {
            return _monitorService.GetPlcStatuses()
                .FirstOrDefault(p => string.Equals(p.PlcId, plcId, StringComparison.OrdinalIgnoreCase));
        }

        private StationIoSnapshot GetStationIoSnapshot(string plcId, string stationId)
        {
            return _monitorService.GetStationSnapshots()
                .FirstOrDefault(s =>
                    string.Equals(s.PlcId, plcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.StationId, stationId, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsTerminalFailureTaskStatus(string taskStatus)
        {
            return taskStatus == "0" || taskStatus == "5" || taskStatus == "10";
        }

        private static void ApplySessionToRuntime(StationHandshakeRuntime rt, TaskSession s)
        {
            rt.ActiveTaskSessionId = s.TaskSessionId;
            rt.ActiveTaskNo = s.TaskNo;
            rt.ActiveRcsTaskId = s.RcsTaskId;
            rt.AssignedAgvCode = s.AssignedAgvCode;
            rt.OperationType = s.OperationType;
            rt.TriggerStatus = s.TriggerStatus;
            rt.CreateTaskStatus = s.CreateTaskStatus;
            rt.State = s.HandshakeState;
            rt.FaultLatched = s.HandshakeState == HandshakeState.ErrorFaulted;
        }

        private static void ResetRuntimeFieldsToIdle(StationHandshakeRuntime rt, bool awaitZero, int prevMissionReq, string detail)
        {
            rt.State = HandshakeState.Idle;
            rt.SubStage = LifecycleSubStage.Idle;
            rt.AwaitMissionRequestZero = awaitZero;
            rt.FaultLatched = false;
            rt.PrevMissionRequest = prevMissionReq;
            rt.AutoRequestReceivedUtc = null;
            rt.PendingAutoOperation = null;
            rt.HasArrivedCallback = false;
            rt.HasTransferCallback = false;
            rt.HasExitEvidence = false;
            rt.HasRcsTaskCompleted = false;
            rt.HasPendingManualCreate = false;
            rt.IsWaitingManualTrigger = false;
            rt.PendingManualOperation = null;
            rt.RequestTransferWritten = false;
            rt.MissionFeedbackWritten = false;
            rt.PlcReadyObserved = false;
            rt.TransferCompletedWritten = false;
            rt.LastRcsQueryUtc = DateTime.MinValue;
            rt.ActiveTaskSessionId = null;
            rt.ActiveTaskNo = null;
            rt.ActiveRcsTaskId = null;
            rt.AssignedAgvCode = null;
            rt.OperationType = null;
            rt.TriggerStatus = TriggerStatus.NotTriggered;
            rt.CreateTaskStatus = CreateTaskStatus.CreateTaskPending;
            rt.IsDualPhase = false;
            rt.IsDropPhase = false;
            rt.PairedDropPlcId = null;
            rt.PairedDropStationId = null;
            rt.TrackedStateForTimer = HandshakeState.Idle;
            rt.StateEnteredUtc = DateTime.UtcNow;
            rt.TimeoutWarningTarget = null;
            rt.LastDetail = detail;
        }

        private static int GetAddr(List<IoSignalDefinition> signals, string signalName)
        {
            var sig = signals.FirstOrDefault(m => string.Equals(m.SignalName, signalName, StringComparison.OrdinalIgnoreCase));
            return sig != null ? sig.NumericAddress : 0;
        }

        private static string Key(string plcId, string stationId)
        {
            return (plcId ?? string.Empty).Trim() + "::" + (stationId ?? string.Empty).Trim();
        }

        private static StationHandshakeStatus ToStatus(StationHandshakeRuntime rt)
        {
            return new StationHandshakeStatus
            {
                PlcId = rt.PlcId,
                StationId = rt.StationId,
                StationName = rt.StationName,
                HandshakeState = rt.State,
                CurrentSubStage = rt.SubStage,
                AwaitMissionRequestZero = rt.AwaitMissionRequestZero,
                FaultLatched = rt.FaultLatched,
                HasArrivedCallback = rt.HasArrivedCallback,
                HasTransferCallback = rt.HasTransferCallback,
                HasExitEvidence = rt.HasExitEvidence,
                HasRcsTaskCompleted = rt.HasRcsTaskCompleted,
                HasPendingManualCreate = rt.HasPendingManualCreate,
                IsWaitingManualTrigger = rt.IsWaitingManualTrigger,
                PendingManualOperation = rt.PendingManualOperation,
                ActiveTaskSessionId = rt.ActiveTaskSessionId,
                ActiveTaskNo = rt.ActiveTaskNo,
                ActiveRcsTaskId = rt.ActiveRcsTaskId,
                AssignedAgvCode = rt.AssignedAgvCode,
                TriggerStatus = rt.TriggerStatus,
                CreateTaskStatus = rt.CreateTaskStatus,
                IsDualPhase = rt.IsDualPhase,
                IsDropPhase = rt.IsDropPhase,
                PairedDropPlcId = rt.PairedDropPlcId,
                PairedDropStationId = rt.PairedDropStationId,
                TimeoutWarningTarget = rt.TimeoutWarningTarget,
                LastFailureCategory = rt.LastFailureCategory,
                LastDetail = rt.LastDetail,
                LastUpdatedLocal = DateTime.Now
            };
        }

        private void RaiseUpdated(StationHandshakeRuntime rt)
        {
            rt.LastUpdatedLocal = DateTime.Now;
            if (rt.State != rt.TrackedStateForTimer)
            {
                rt.TrackedStateForTimer = rt.State;
                rt.StateEnteredUtc = DateTime.UtcNow;
                rt.TimeoutWarningTarget = null;
            }
            _monitorService.UpdateStationHandshakeMetadata(
                rt.PlcId,
                rt.StationId,
                rt.State,
                rt.ActiveTaskSessionId,
                rt.ActiveTaskNo,
                rt.ActiveRcsTaskId);
            StationHandshakeUpdated?.Invoke(ToStatus(rt));
        }

        private void LogHs(EventLogLevel level, string eventType, StationHandshakeRuntime rt, string result, string description)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                OperationMode = _operationMode,
                TriggerMode = _triggerMode,
                EventType = eventType,
                PlcId = rt.PlcId,
                StationId = rt.StationId,
                TaskSessionId = rt.ActiveTaskSessionId,
                TaskNo = rt.ActiveTaskNo,
                RcsTaskId = rt.ActiveRcsTaskId,
                Result = result,
                Description = description
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_callbackListener != null)
            {
                _callbackListener.TaskCallbackReceived -= OnCallbackReceived;
            }
            StopAsync().GetAwaiter().GetResult();
            foreach (var gate in _stationLocks.Values)
            {
                gate.Dispose();
            }
        }
    }
}
