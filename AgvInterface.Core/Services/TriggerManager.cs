using System;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Services
{
    public sealed class TriggerExecutionResult
    {
        public bool IsTriggered { get; set; }
        public TriggerStatus TriggerStatus { get; set; }
        public string TaskSessionId { get; set; }
        public string TaskNo { get; set; }
        public string RcsTaskId { get; set; }
        public string TriggerReqCode { get; set; }
        public string ReconciledTaskStatus { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Coordinates safe task-level triggers (ContinueTaskAsync) shared identically by Auto and Manual Trigger modes.
    /// Resolves RcsTaskId strictly through (PlcId, StationId) active TaskSession rather than TaskNo alone,
    /// prevents duplicate triggers via TriggerStatus guards, and never auto-retries on TriggerOutcomeUnknown.
    /// </summary>
    public sealed class TriggerManager
    {
        private readonly TaskSessionManager _sessionManager;
        private readonly IRcsClient _rcsClient;
        private readonly IEventLogger _logger;
        private readonly OperationMode _operationMode;

        public TriggerManager(
            TaskSessionManager sessionManager,
            IRcsClient rcsClient,
            IEventLogger logger,
            OperationMode operationMode)
        {
            _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
            _rcsClient = rcsClient ?? throw new ArgumentNullException(nameof(rcsClient));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _operationMode = operationMode;
        }

        public Task<TriggerExecutionResult> ExecuteTriggerAsync(
            string plcId,
            string stationId,
            TriggerMode triggerMode,
            CancellationToken ct = default(CancellationToken))
        {
            var session = _sessionManager.GetActiveByStation(plcId, stationId);
            return ExecuteTriggerCoreAsync(plcId, stationId, session, triggerMode, allowReTriggerForPhase2: false, ct: ct);
        }

        public Task<TriggerExecutionResult> ExecuteTriggerBySessionAsync(
            string plcId,
            string stationId,
            string taskSessionId,
            TriggerMode triggerMode,
            bool allowReTriggerForPhase2 = false,
            CancellationToken ct = default(CancellationToken))
        {
            var session = string.IsNullOrWhiteSpace(taskSessionId)
                ? _sessionManager.GetActiveByStation(plcId, stationId)
                : _sessionManager.GetBySessionId(taskSessionId);
            return ExecuteTriggerCoreAsync(plcId, stationId, session, triggerMode, allowReTriggerForPhase2, ct);
        }

        private async Task<TriggerExecutionResult> ExecuteTriggerCoreAsync(
            string plcId,
            string stationId,
            TaskSession session,
            TriggerMode triggerMode,
            bool allowReTriggerForPhase2,
            CancellationToken ct)
        {
            if (session == null || session.IsClosed)
            {
                return RejectBeforeSend(plcId, stationId, triggerMode, null, "No active TaskSession on station.");
            }

            if (string.IsNullOrWhiteSpace(session.RcsTaskId))
            {
                return RejectBeforeSend(plcId, stationId, triggerMode, session, "Active TaskSession has no attached RcsTaskId.");
            }

            if (allowReTriggerForPhase2 && session.TriggerStatus == TriggerStatus.TriggerSent)
            {
                _sessionManager.UpdateSessionState(session.TaskSessionId, s =>
                {
                    s.TriggerStatus = TriggerStatus.NotTriggered;
                    s.TriggerReqCode = null;
                });
                session = _sessionManager.GetBySessionId(session.TaskSessionId) ?? session;
            }

            if (session.TriggerStatus != TriggerStatus.NotTriggered)
            {
                return RejectBeforeSend(plcId, stationId, triggerMode, session,
                    "Trigger blocked: current TriggerStatus is already " + session.TriggerStatus + ".");
            }

            string triggerReqCode = "TRG_" + Guid.NewGuid().ToString("N").Substring(0, 12);

            _sessionManager.UpdateSessionState(session.TaskSessionId, s =>
            {
                s.TriggerStatus = TriggerStatus.TriggerPending;
                s.TriggerReqCode = triggerReqCode;
            });

            LogTrigger(EventLogLevel.Info, triggerMode, allowReTriggerForPhase2 ? "TRIGGER_PHASE2_PENDING" : "TRIGGER_PENDING", session, triggerReqCode,
                "Sending task-level ContinueTaskAsync for RcsTaskId=" + session.RcsTaskId + " (Station=" + plcId + "/" + stationId + ")");

            var cmdRes = await _rcsClient.ContinueTaskAsync(session.RcsTaskId, triggerReqCode, ct).ConfigureAwait(false);

            if (cmdRes.Success)
            {
                _sessionManager.UpdateSessionState(session.TaskSessionId, s =>
                {
                    s.TriggerStatus = TriggerStatus.TriggerSent;
                    s.HandshakeState = HandshakeState.Transferring;
                });

                LogTrigger(EventLogLevel.Info, triggerMode, allowReTriggerForPhase2 ? "TRIGGER_PHASE2_SENT" : "TRIGGER_SENT", session, triggerReqCode,
                    "ContinueTask accepted (code=" + (cmdRes.Code ?? "0") + ", Station=" + plcId + "/" + stationId + ").");

                return new TriggerExecutionResult
                {
                    IsTriggered = true,
                    TriggerStatus = TriggerStatus.TriggerSent,
                    TaskSessionId = session.TaskSessionId,
                    TaskNo = session.TaskNo,
                    RcsTaskId = session.RcsTaskId,
                    TriggerReqCode = triggerReqCode,
                    Message = cmdRes.Message ?? "Trigger sent successfully."
                };
            }

            if (cmdRes.IsOutcomeUnknown)
            {
                // Persist TriggerOutcomeUnknown immediately and DO NOT auto-retry!
                var queryRes = await _rcsClient.QueryTaskStatusAsync(session.RcsTaskId, ct).ConfigureAwait(false);
                string taskStatus = queryRes != null && queryRes.Success ? queryRes.TaskStatus : null;

                _sessionManager.UpdateSessionState(session.TaskSessionId, s =>
                {
                    s.TriggerStatus = TriggerStatus.TriggerOutcomeUnknown;
                    s.TaskStatus = taskStatus ?? s.TaskStatus;
                    s.ErrorStatus = "TRIGGER_OUTCOME_UNKNOWN";
                    s.ErrorDescription = cmdRes.Message + (taskStatus != null ? (" | QueryTaskStatus=" + taskStatus) : string.Empty);
                });

                LogTrigger(EventLogLevel.Warning, triggerMode, "TRIGGER_OUTCOME_UNKNOWN", session, triggerReqCode,
                    "ContinueTask timed out or lost connection; NO auto-retry. QueryTaskStatus=" + (taskStatus ?? "UNAVAILABLE"));

                return new TriggerExecutionResult
                {
                    IsTriggered = false,
                    TriggerStatus = TriggerStatus.TriggerOutcomeUnknown,
                    TaskSessionId = session.TaskSessionId,
                    TaskNo = session.TaskNo,
                    RcsTaskId = session.RcsTaskId,
                    TriggerReqCode = triggerReqCode,
                    ReconciledTaskStatus = taskStatus,
                    Message = "TriggerOutcomeUnknown (no auto-retry). Queried TaskStatus=" + (taskStatus ?? "UNAVAILABLE")
                };
            }

            _sessionManager.UpdateSessionState(session.TaskSessionId, s =>
            {
                s.TriggerStatus = TriggerStatus.TriggerFailed;
                s.HandshakeState = HandshakeState.ErrorFaulted;
                s.ErrorStatus = "TRIGGER_REJECTED_" + (cmdRes.Code ?? "ERR");
                s.ErrorDescription = cmdRes.Message;
            });

            LogTrigger(EventLogLevel.Error, triggerMode, "TRIGGER_FAILED", session, triggerReqCode,
                "ContinueTask rejected: " + cmdRes.Message);

            return new TriggerExecutionResult
            {
                IsTriggered = false,
                TriggerStatus = TriggerStatus.TriggerFailed,
                TaskSessionId = session.TaskSessionId,
                TaskNo = session.TaskNo,
                RcsTaskId = session.RcsTaskId,
                TriggerReqCode = triggerReqCode,
                Message = cmdRes.Message ?? "Trigger failed."
            };
        }

        private TriggerExecutionResult RejectBeforeSend(
            string plcId,
            string stationId,
            TriggerMode triggerMode,
            TaskSession session,
            string reason)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = EventLogLevel.Warning,
                OperationMode = _operationMode,
                TriggerMode = triggerMode,
                EventType = "TRIGGER_REJECTED_PRECHECK",
                PlcId = plcId,
                StationId = stationId,
                TaskSessionId = session != null ? session.TaskSessionId : null,
                TaskNo = session != null ? session.TaskNo : null,
                RcsTaskId = session != null ? session.RcsTaskId : null,
                Result = "BLOCKED",
                Description = reason
            });

            return new TriggerExecutionResult
            {
                IsTriggered = false,
                TriggerStatus = session != null ? session.TriggerStatus : TriggerStatus.NotTriggered,
                TaskSessionId = session != null ? session.TaskSessionId : null,
                TaskNo = session != null ? session.TaskNo : null,
                RcsTaskId = session != null ? session.RcsTaskId : null,
                Message = reason
            };
        }

        private void LogTrigger(
            EventLogLevel level,
            TriggerMode triggerMode,
            string eventType,
            TaskSession session,
            string triggerReqCode,
            string description)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                OperationMode = _operationMode,
                TriggerMode = triggerMode,
                EventType = eventType,
                PlcId = session.PlcId,
                StationId = session.StationId,
                TaskSessionId = session.TaskSessionId,
                TaskNo = session.TaskNo,
                RcsTaskId = session.RcsTaskId,
                Result = triggerReqCode,
                Description = description
            });
        }
    }
}
