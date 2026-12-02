using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Services
{
    public enum CallbackProgressStage
    {
        None = 0,
        MoveArrived = 1,
        WaitTriggerRelease = 2,
        TransferExecuting = 3,
        FinalReleaseOrEnd = 4,
        Canceled = 99
    }

    public sealed class CallbackCorrelationOutcome
    {
        public bool IsMatched { get; set; }
        public bool IsAccepted { get; set; }
        public bool IsDuplicateIgnored { get; set; }
        public bool IsOutOfOrderIgnored { get; set; }
        public bool IsUnmatched { get; set; }
        public CallbackProgressStage ResolvedStage { get; set; }
        public TaskSession MatchedSession { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Coordinates persistent TaskSession lifecycle (via ITaskSessionRegistry),
    /// callback correlation by RcsTaskId, composite deduplication, and monotonic progression guard.
    /// </summary>
    public sealed class TaskSessionManager
    {
        private readonly ITaskSessionRegistry _registry;
        private readonly IEventLogger _logger;
        private readonly OperationMode _operationMode;

        private readonly ConcurrentDictionary<string, HashSet<string>> _seenCallbackKeys =
            new ConcurrentDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CallbackProgressStage> _highestCallbackStage =
            new ConcurrentDictionary<string, CallbackProgressStage>(StringComparer.OrdinalIgnoreCase);
        private readonly object _cbLock = new object();

        public TaskSessionManager(ITaskSessionRegistry registry, IEventLogger logger, OperationMode operationMode)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _operationMode = operationMode;
        }

        public TaskSession GetActiveByStation(string plcId, string stationId)
        {
            return _registry.GetActiveByStation(plcId, stationId);
        }

        public TaskSession GetBySessionId(string taskSessionId)
        {
            return _registry.GetBySessionId(taskSessionId);
        }

        public TaskSession GetByRcsTaskId(string rcsTaskId)
        {
            return _registry.GetByRcsTaskId(rcsTaskId);
        }

        public IReadOnlyList<TaskSession> GetUnfinishedSessions()
        {
            return _registry.GetUnfinishedSessions();
        }

        /// <summary>
        /// Persists a new TaskSession in SQLite (CreateTaskPending) BEFORE sending genAgvSchedulingTask.
        /// Enforces single active session per station while allowing shared TaskNo across stations.
        /// </summary>
        public TaskSession CreatePendingSession(
            string plcId,
            string stationId,
            string taskNo,
            TransferOperationType operationType,
            string runPoint,
            string reqCode)
        {
            var session = _registry.CreateSession(plcId, stationId, taskNo, operationType, runPoint, reqCode);
            LogSessionEvent(EventLogLevel.Info, "SESSION_CREATE_PENDING", session, "PENDING",
                string.Format("Persisted TaskSession before CreateTask API (RunPoint={0}, ReqCode={1}).", runPoint, reqCode));
            return session;
        }

        public TaskSession MarkCreateTaskAccepted(string taskSessionId, string rcsTaskId)
        {
            _registry.TryAttachRcsTaskId(taskSessionId, rcsTaskId);
            _registry.UpdateSession(taskSessionId, s =>
            {
                s.CreateTaskStatus = CreateTaskStatus.CreateTaskAccepted;
                s.HandshakeState = HandshakeState.WaitingAgvAssignment;
                s.TaskStatus = "1";
            });

            var updated = _registry.GetBySessionId(taskSessionId);
            LogSessionEvent(EventLogLevel.Info, "SESSION_CREATE_ACCEPTED", updated, "ACCEPTED",
                "Attached RcsTaskId=" + rcsTaskId + " to TaskSession.");
            return updated;
        }

        public TaskSession MarkCreateTaskRejected(string taskSessionId, string errorCode, string message)
        {
            _registry.UpdateSession(taskSessionId, s =>
            {
                s.CreateTaskStatus = CreateTaskStatus.CreateTaskRejected;
                s.HandshakeState = HandshakeState.ErrorFaulted;
                s.ErrorStatus = string.IsNullOrWhiteSpace(errorCode) ? "CREATE_REJECTED" : errorCode;
                s.ErrorDescription = message;
            });

            var updated = _registry.GetBySessionId(taskSessionId);
            LogSessionEvent(EventLogLevel.Error, "SESSION_CREATE_REJECTED", updated, "REJECTED", message);
            return updated;
        }

        public TaskSession MarkCreateTaskOutcomeUnknown(string taskSessionId, string reason)
        {
            _registry.UpdateSession(taskSessionId, s =>
            {
                s.CreateTaskStatus = CreateTaskStatus.CreateTaskOutcomeUnknown;
                s.HandshakeState = HandshakeState.RecoveryRequired;
                s.ErrorStatus = "CREATE_OUTCOME_UNKNOWN";
                s.ErrorDescription = reason;
            });

            var updated = _registry.GetBySessionId(taskSessionId);
            LogSessionEvent(EventLogLevel.Warning, "SESSION_CREATE_OUTCOME_UNKNOWN", updated, "OUTCOME_UNKNOWN",
                "CreateTask timed out or failed without response. Session retained cleanly; NO auto-retry. Reason: " + reason);
            return updated;
        }

        public void UpdateSessionState(string taskSessionId, Action<TaskSession> mutator)
        {
            _registry.UpdateSession(taskSessionId, mutator);
        }

        public void CloseSession(string taskSessionId)
        {
            _registry.CloseSession(taskSessionId);
            var closed = _registry.GetBySessionId(taskSessionId);
            if (closed != null)
            {
                LogSessionEvent(EventLogLevel.Info, "SESSION_CLOSED", closed, "CLOSED",
                    "Closed TaskSession cleanly (Final HandshakeState=" + closed.HandshakeState + ").");
            }
        }

        /// <summary>
        /// Correlates an incoming third-party callback strictly via payload.TaskCode -> RcsTaskId.
        /// Applies composite key deduplication (RcsTaskId + reqCode + method + currentPositionCode)
        /// and a Monotonic State Progression Guard.
        /// </summary>
        public CallbackCorrelationOutcome ProcessCallbackCorrelation(RcsTaskCallbackEvent ev)
        {
            if (ev == null || string.IsNullOrWhiteSpace(ev.TaskCode))
            {
                LogUnmatched(ev, "Callback missing payload.taskCode.");
                return new CallbackCorrelationOutcome
                {
                    IsUnmatched = true,
                    Reason = "Callback missing payload.taskCode."
                };
            }

            TaskSession session = _registry.GetByRcsTaskId(ev.TaskCode);
            if (session == null)
            {
                LogUnmatched(ev, "No TaskSession found matching RcsTaskId=" + ev.TaskCode);
                return new CallbackCorrelationOutcome
                {
                    IsUnmatched = true,
                    Reason = "No TaskSession found for RcsTaskId=" + ev.TaskCode
                };
            }

            string compositeKey = string.Join("|", new[]
            {
                (ev.TaskCode ?? string.Empty).Trim(),
                (ev.ReqCode ?? string.Empty).Trim(),
                (ev.Method ?? string.Empty).Trim(),
                (ev.CurrentPositionCode ?? string.Empty).Trim()
            });

            lock (_cbLock)
            {
                var seenSet = _seenCallbackKeys.GetOrAdd(session.TaskSessionId, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (!seenSet.Add(compositeKey))
                {
                    LogSessionEvent(EventLogLevel.Warning, "CALLBACK_DUPLICATE_IGNORED", session, "DUPLICATE",
                        "Ignored duplicate callback key: " + compositeKey);
                    return new CallbackCorrelationOutcome
                    {
                        IsMatched = true,
                        IsDuplicateIgnored = true,
                        MatchedSession = session,
                        Reason = "Duplicate callback ignored: " + compositeKey
                    };
                }

                CallbackProgressStage currentStage = _highestCallbackStage.GetOrAdd(session.TaskSessionId, CallbackProgressStage.None);
                CallbackProgressStage incomingStage = ResolveIncomingStage(ev.Method, session, currentStage);

                if (session.IsClosed)
                {
                    LogSessionEvent(EventLogLevel.Warning, "CALLBACK_OUT_OF_ORDER_IGNORED", session, "CLOSED_SESSION",
                        "Ignored callback '" + ev.Method + "' because session is already closed.");
                    return new CallbackCorrelationOutcome
                    {
                        IsMatched = true,
                        IsOutOfOrderIgnored = true,
                        MatchedSession = session,
                        ResolvedStage = incomingStage,
                        Reason = "Session already closed."
                    };
                }

                // Monotonic State Progression Guard: reject regressive or late callbacks once progressed further.
                if (incomingStage != CallbackProgressStage.None &&
                    incomingStage != CallbackProgressStage.Canceled &&
                    currentStage != CallbackProgressStage.Canceled &&
                    ((int)incomingStage < (int)currentStage || IsRegressiveVsHandshakeState(incomingStage, session.HandshakeState)))
                {
                    LogSessionEvent(EventLogLevel.Warning, "CALLBACK_OUT_OF_ORDER_IGNORED", session, "OUT_OF_ORDER",
                        string.Format("Ignored out-of-order callback Method={0} (IncomingStage={1} vs CurrentStage={2}, HandshakeState={3}).",
                            ev.Method, incomingStage, currentStage, session.HandshakeState));
                    return new CallbackCorrelationOutcome
                    {
                        IsMatched = true,
                        IsOutOfOrderIgnored = true,
                        MatchedSession = session,
                        ResolvedStage = incomingStage,
                        Reason = "Out-of-order callback ignored (monotonic guard)."
                    };
                }

                if (incomingStage != CallbackProgressStage.None && (int)incomingStage > (int)currentStage)
                {
                    _highestCallbackStage[session.TaskSessionId] = incomingStage;
                }

                if (!string.IsNullOrWhiteSpace(ev.RobotCode) && string.IsNullOrWhiteSpace(session.AssignedAgvCode))
                {
                    _registry.UpdateSession(session.TaskSessionId, s => s.AssignedAgvCode = ev.RobotCode.Trim());
                    session = _registry.GetBySessionId(session.TaskSessionId);
                }

                LogSessionEvent(EventLogLevel.Info, "CALLBACK_CORRELATED", session, incomingStage.ToString(),
                    string.Format("Correlated callback Method={0}, Pos={1}, Robot={2}, ReqCode={3}.",
                        ev.Method, ev.CurrentPositionCode ?? "-", ev.RobotCode ?? "-", ev.ReqCode ?? "-"));

                return new CallbackCorrelationOutcome
                {
                    IsMatched = true,
                    IsAccepted = true,
                    MatchedSession = session,
                    ResolvedStage = incomingStage,
                    Reason = "Correlated and accepted."
                };
            }
        }

        private static CallbackProgressStage ResolveIncomingStage(
            string method,
            TaskSession session,
            CallbackProgressStage currentStage)
        {
            if (string.IsNullOrWhiteSpace(method)) return CallbackProgressStage.None;
            string m = method.Trim().ToLowerInvariant();

            if (m == "move" || m == "start" || m == "applytoagv" || m == "readytopick")
                return CallbackProgressStage.MoveArrived;

            if (m == "pickdone")
                return CallbackProgressStage.WaitTriggerRelease;

            if (m == "tranfer" || m == "transfer" || m == "applyfromagv" || m == "readytodrop")
                return CallbackProgressStage.TransferExecuting;

            if (m == "end" || m == "free")
                return CallbackProgressStage.FinalReleaseOrEnd;

            if (m == "cancel")
                return CallbackProgressStage.Canceled;

            if (m == "release")
            {
                // Q1PICKcopy emits "release" at BOTH subTaskSeq=2 (Pick wait-trigger) and subTaskSeq=8 (final exit).
                // Only treat "release" as FinalReleaseOrEnd (seq 8) AFTER TransferExecuting (seq 5 "tranfer")
                // or when TaskStatus == "9" (Completed) or WaitingPlcCompleted.
                if (currentStage >= CallbackProgressStage.TransferExecuting ||
                    session.TaskStatus == "9" ||
                    session.HandshakeState == HandshakeState.WaitingPlcCompleted)
                {
                    return CallbackProgressStage.FinalReleaseOrEnd;
                }

                return CallbackProgressStage.WaitTriggerRelease;
            }

            return CallbackProgressStage.None;
        }

        private static bool IsRegressiveVsHandshakeState(CallbackProgressStage incomingStage, HandshakeState state)
        {
            if (incomingStage == CallbackProgressStage.MoveArrived &&
                (state == HandshakeState.Transferring ||
                 state == HandshakeState.WaitingPlcCompleted ||
                 state == HandshakeState.ResettingSuccess ||
                 state == HandshakeState.ResettingPlcFailed))
            {
                return true;
            }

            if (incomingStage == CallbackProgressStage.WaitTriggerRelease &&
                (state == HandshakeState.WaitingPlcCompleted ||
                 state == HandshakeState.ResettingSuccess ||
                 state == HandshakeState.ResettingPlcFailed))
            {
                return true;
            }

            if (incomingStage == CallbackProgressStage.TransferExecuting &&
                state == HandshakeState.ResettingPlcFailed)
            {
                return true;
            }

            return false;
        }

        private void LogUnmatched(RcsTaskCallbackEvent ev, string reason)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = EventLogLevel.Warning,
                OperationMode = _operationMode,
                EventType = "CALLBACK_UNMATCHED",
                RcsTaskId = ev != null ? ev.TaskCode : null,
                Result = "UNMATCHED",
                Description = reason + (ev != null && !string.IsNullOrEmpty(ev.MaskedRawBody) ? (" | Raw=" + ev.MaskedRawBody) : string.Empty)
            });
        }

        private void LogSessionEvent(EventLogLevel level, string eventType, TaskSession session, string result, string description)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                OperationMode = _operationMode,
                EventType = eventType,
                PlcId = session != null ? session.PlcId : null,
                StationId = session != null ? session.StationId : null,
                TaskSessionId = session != null ? session.TaskSessionId : null,
                TaskNo = session != null ? session.TaskNo : null,
                RcsTaskId = session != null ? session.RcsTaskId : null,
                Result = result,
                Description = description
            });
        }
    }
}
