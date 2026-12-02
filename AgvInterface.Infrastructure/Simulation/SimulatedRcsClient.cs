using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Simulation
{
    public sealed class SimulatedRcsTaskRecord
    {
        public string RcsTaskId { get; set; }
        public string TaskTemplate { get; set; }
        public string RunPoint { get; set; }
        public string ReqCode { get; set; }
        public string TriggerReqCode { get; set; }
        public string AgvCode { get; set; }
        public string RackCode { get; set; }
        public string TaskStatus { get; set; } = "1";
        public bool WaitingTrigger { get; set; }
        public bool HasArrivedAtDoor { get; set; }
        public bool HasPerformedTransfer { get; set; }
        public bool HasExitedStation { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string LastNote { get; set; }
    }

    /// <summary>
    /// Full-featured Simulation RCS-2000 engine supporting task lifecycle progression,
    /// separate AGV exit-station physical evidence (IAgvExitEvidenceProvider),
    /// and failure/timeout/callback fault injection.
    /// </summary>
    public sealed class SimulatedRcsClient : IRcsClient, IAgvExitEvidenceProvider
    {
        private readonly IEventLogger _logger;
        private readonly Action<string> _rawCallbackSink;
        private readonly ConcurrentDictionary<string, SimulatedRcsTaskRecord> _tasks =
            new ConcurrentDictionary<string, SimulatedRcsTaskRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _reqCodeToTaskId =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();

        private int _taskSequence;
        private bool _disposed;

        public bool IsSimulation { get { return true; } }
        public bool IsConnected { get; set; } = true;

        // Fault injection toggles
        public bool SimulateApiDisconnected { get; set; }
        public bool SimulateCreateTaskTimeout { get; set; }
        public bool GhostAcceptCreateOnTimeout { get; set; }
        public bool RejectNextCreateTask { get; set; }
        public string RejectMessage { get; set; } = "Simulated RCS rejected task (RunPoint locked or invalid template).";

        public bool SimulateContinueTaskTimeout { get; set; }
        public bool GhostAcceptContinueOnTimeout { get; set; }
        public bool RejectNextContinueTask { get; set; }

        public bool SimulateQueryTimeout { get; set; }
        public int SimulatedLatencyMs { get; set; }
        public int SimulatedCallbackDelayMs { get; set; }

        public event Action<SimulatedRcsTaskRecord> TaskUpdated;
        public event Action<RcsTaskCallbackEvent> SimulatedCallbackEmitted;

        public SimulatedRcsClient(IEventLogger logger, Action<string> rawCallbackSink = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _rawCallbackSink = rawCallbackSink;
        }

        public IReadOnlyList<SimulatedRcsTaskRecord> GetAllTasksSnapshot()
        {
            return _tasks.Values.OrderByDescending(t => t.CreatedAtUtc).ToList();
        }

        public SimulatedRcsTaskRecord GetTask(string rcsTaskId)
        {
            if (string.IsNullOrWhiteSpace(rcsTaskId)) return null;
            SimulatedRcsTaskRecord rec;
            return _tasks.TryGetValue(rcsTaskId.Trim(), out rec) ? rec : null;
        }

        public async Task<bool> CheckHealthAsync(CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);
            return IsConnected && !SimulateApiDisconnected;
        }

        public async Task<RcsCreateTaskResult> CreateTaskAsync(RcsCreateTaskCommand command, CancellationToken ct = default(CancellationToken))
        {
            if (command == null) throw new ArgumentNullException(nameof(command));
            await ApplyLatencyAsync(ct).ConfigureAwait(false);

            string reqCode = string.IsNullOrWhiteSpace(command.ReqCode)
                ? Guid.NewGuid().ToString("N").Substring(0, 16)
                : command.ReqCode.Trim();

            if (SimulateApiDisconnected)
            {
                IsConnected = false;
                LogSim(EventLogLevel.Error, "SIM_RCS_CREATE_DISCONNECTED", null, "Simulated RCS API disconnected.");
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsOutcomeUnknown = true,
                    Code = "SIM_DISCONNECTED",
                    ReqCode = reqCode,
                    Message = "Simulated RCS connection failure."
                };
            }

            if (SimulateCreateTaskTimeout)
            {
                if (GhostAcceptCreateOnTimeout)
                {
                    CreateRecordInternal(command, reqCode);
                }

                LogSim(EventLogLevel.Warning, "SIM_RCS_CREATE_TIMEOUT", null,
                    "Simulated createTask API timeout (GhostAccepted=" + GhostAcceptCreateOnTimeout + ").");
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsOutcomeUnknown = true,
                    Code = "TIMEOUT",
                    ReqCode = reqCode,
                    Message = "Simulated CreateTask HTTP timeout."
                };
            }

            if (RejectNextCreateTask)
            {
                RejectNextCreateTask = false;
                LogSim(EventLogLevel.Warning, "SIM_RCS_TASK_REJECTED", null, RejectMessage);
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    Code = "1",
                    ReqCode = reqCode,
                    Message = RejectMessage
                };
            }

            string existingId;
            if (_reqCodeToTaskId.TryGetValue(reqCode, out existingId))
            {
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsNeedNotResend = true,
                    Code = "6",
                    ReqCode = reqCode,
                    RcsTaskId = existingId,
                    Message = "Task with same reqCode already exists."
                };
            }

            var rec = CreateRecordInternal(command, reqCode);
            LogSim(EventLogLevel.Info, "SIM_RCS_TASK_CREATED", rec.RcsTaskId,
                string.Format("Created simulated task Template={0}, RunPoint={1}, ReqCode={2}",
                    rec.TaskTemplate, rec.RunPoint, rec.ReqCode));

            return new RcsCreateTaskResult
            {
                IsAccepted = true,
                Code = "0",
                ReqCode = reqCode,
                RcsTaskId = rec.RcsTaskId,
                Message = "successful (Simulation)"
            };
        }

        private SimulatedRcsTaskRecord CreateRecordInternal(RcsCreateTaskCommand command, string reqCode)
        {
            int seq = Interlocked.Increment(ref _taskSequence);
            string id = string.Format("SIM_{0}_{1:D4}_{2}",
                string.IsNullOrWhiteSpace(command.TaskTemplate) ? "Q1PICKcopy" : command.TaskTemplate.Trim(),
                seq,
                Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant());

            var rec = new SimulatedRcsTaskRecord
            {
                RcsTaskId = id,
                TaskTemplate = command.TaskTemplate,
                RunPoint = command.RunPoint,
                ReqCode = reqCode,
                AgvCode = command.AgvCode,
                RackCode = command.RackCode,
                TaskStatus = "1",
                CreatedAtUtc = DateTime.UtcNow,
                LastNote = "Created (Simulation)"
            };

            _tasks[id] = rec;
            _reqCodeToTaskId[reqCode] = id;
            TaskUpdated?.Invoke(rec);
            return rec;
        }

        public async Task<RcsTaskStatusResult> QueryTaskStatusAsync(string taskCode, CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);

            if (SimulateApiDisconnected || SimulateQueryTimeout)
            {
                return new RcsTaskStatusResult
                {
                    Success = false,
                    Code = SimulateApiDisconnected ? "SIM_DISCONNECTED" : "TIMEOUT",
                    Message = "Simulated queryTaskStatus failed.",
                    TaskCode = taskCode
                };
            }

            var rec = GetTask(taskCode);
            if (rec == null)
            {
                return new RcsTaskStatusResult
                {
                    Success = false,
                    Code = "1",
                    Message = "Task not found: " + taskCode,
                    TaskCode = taskCode
                };
            }

            return new RcsTaskStatusResult
            {
                Success = true,
                Code = "0",
                Message = "successful",
                TaskCode = rec.RcsTaskId,
                TaskTyp = rec.TaskTemplate,
                TaskStatus = rec.TaskStatus,
                AgvCode = rec.AgvCode
            };
        }

        public async Task<IReadOnlyList<RcsTaskStatusResult>> QueryTasksByAgvAsync(string agvCode, CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);
            if (SimulateApiDisconnected || SimulateQueryTimeout || string.IsNullOrWhiteSpace(agvCode))
            {
                return new List<RcsTaskStatusResult>();
            }

            return _tasks.Values
                .Where(t => string.Equals(t.AgvCode, agvCode.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(t => new RcsTaskStatusResult
                {
                    Success = true,
                    Code = "0",
                    TaskCode = t.RcsTaskId,
                    TaskTyp = t.TaskTemplate,
                    TaskStatus = t.TaskStatus,
                    AgvCode = t.AgvCode
                })
                .ToList();
        }

        public async Task<IReadOnlyList<RcsAgvSnapshot>> QueryAgvStatusAsync(string mapCodeOrShortName = null, CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);
            return _tasks.Values
                .Where(t => !string.IsNullOrWhiteSpace(t.AgvCode))
                .GroupBy(t => t.AgvCode)
                .Select(g =>
                {
                    var latest = g.OrderByDescending(x => x.CreatedAtUtc).First();
                    return new RcsAgvSnapshot
                    {
                        RobotCode = g.Key,
                        Status = latest.TaskStatus == "2" ? "2" : "4",
                        Stop = "0",
                        ExclType = "0",
                        PodCode = latest.RackCode,
                        MapCode = mapCodeOrShortName ?? "SIM_MAP"
                    };
                })
                .ToList();
        }

        public async Task<RcsCommandResult> ContinueTaskAsync(string taskCode, string reqCode = null, CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);
            string effectiveReq = string.IsNullOrWhiteSpace(reqCode)
                ? Guid.NewGuid().ToString("N").Substring(0, 16)
                : reqCode.Trim();

            if (SimulateApiDisconnected)
            {
                return new RcsCommandResult
                {
                    Success = false,
                    IsOutcomeUnknown = true,
                    Code = "SIM_DISCONNECTED",
                    ReqCode = effectiveReq,
                    Message = "Simulated RCS disconnected on continueTask."
                };
            }

            if (SimulateContinueTaskTimeout)
            {
                var recGhost = GetTask(taskCode);
                if (GhostAcceptContinueOnTimeout && recGhost != null)
                {
                    recGhost.WaitingTrigger = false;
                    recGhost.TriggerReqCode = effectiveReq;
                    recGhost.LastNote = "Trigger Ghost-Accepted on Timeout";
                    TaskUpdated?.Invoke(recGhost);
                }

                LogSim(EventLogLevel.Warning, "SIM_RCS_TRIGGER_TIMEOUT", taskCode,
                    "Simulated continueTask timeout (GhostAccepted=" + GhostAcceptContinueOnTimeout + ").");

                return new RcsCommandResult
                {
                    Success = false,
                    IsOutcomeUnknown = true,
                    Code = "TIMEOUT",
                    ReqCode = effectiveReq,
                    Message = "Simulated ContinueTask HTTP timeout."
                };
            }

            if (RejectNextContinueTask)
            {
                RejectNextContinueTask = false;
                LogSim(EventLogLevel.Warning, "SIM_RCS_TRIGGER_REJECTED", taskCode, "Simulated continueTask business rejection.");
                return new RcsCommandResult
                {
                    Success = false,
                    Code = "1",
                    ReqCode = effectiveReq,
                    Message = "Simulated Trigger rejected by RCS."
                };
            }

            var rec = GetTask(taskCode);
            if (rec == null)
            {
                return new RcsCommandResult { Success = false, Code = "1", ReqCode = effectiveReq, Message = "Task not found." };
            }

            rec.WaitingTrigger = false;
            rec.TriggerReqCode = effectiveReq;
            rec.LastNote = "Trigger Accepted";
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Info, "SIM_RCS_TRIGGER_ACCEPTED", rec.RcsTaskId,
                "Trigger accepted (ReqCode=" + effectiveReq + ").");

            return new RcsCommandResult
            {
                Success = true,
                Code = "0",
                ReqCode = effectiveReq,
                Message = "successful (Simulation)"
            };
        }

        public async Task<RcsCommandResult> CancelTaskAsync(string taskCode, string forceCancel = "0", CancellationToken ct = default(CancellationToken))
        {
            await ApplyLatencyAsync(ct).ConfigureAwait(false);
            string effectiveReq = Guid.NewGuid().ToString("N").Substring(0, 16);

            var rec = GetTask(taskCode);
            if (rec == null)
            {
                return new RcsCommandResult { Success = false, Code = "1", ReqCode = effectiveReq, Message = "Task not found." };
            }

            rec.TaskStatus = "5";
            rec.WaitingTrigger = false;
            rec.LastNote = "Canceled (Simulation)";
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Warning, "SIM_RCS_TASK_CANCELED", rec.RcsTaskId, "Simulated task canceled.");
            EmitCallback(rec, "cancel", rec.RunPoint, Guid.NewGuid().ToString("N").Substring(0, 12));

            return new RcsCommandResult
            {
                Success = true,
                Code = "0",
                ReqCode = effectiveReq,
                Message = "successful (Simulation)"
            };
        }

        // ─── Interactive Simulation Progression Methods (UI + Integration Tests) ───

        public void SimulateAgvAssigned(string rcsTaskId, string agvCode = "22444")
        {
            var rec = RequireTask(rcsTaskId);
            rec.AgvCode = agvCode;
            rec.TaskStatus = "2";
            rec.LastNote = "AGV Assigned (" + agvCode + ")";
            TaskUpdated?.Invoke(rec);
            LogSim(EventLogLevel.Info, "SIM_AGV_ASSIGNED", rec.RcsTaskId, "Assigned AGV=" + agvCode);
        }

        public void SimulateAgvArrived(string rcsTaskId, bool emitWaitingTriggerRelease = true, string customReqCode = null)
        {
            var rec = RequireTask(rcsTaskId);
            if (string.IsNullOrWhiteSpace(rec.AgvCode)) rec.AgvCode = "22444";
            rec.TaskStatus = "2";
            rec.HasArrivedAtDoor = true;
            rec.WaitingTrigger = true;
            rec.LastNote = "AGV Arrived / Waiting Trigger";
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Info, "SIM_AGV_ARRIVED_AT_DOOR", rec.RcsTaskId,
                "AGV=" + rec.AgvCode + " arrived at RunPoint=" + rec.RunPoint);

            EmitCallback(rec, "Move", rec.RunPoint, customReqCode ?? ("SIM_MOVE_" + Guid.NewGuid().ToString("N").Substring(0, 8)));
            if (emitWaitingTriggerRelease)
            {
                EmitCallback(rec, "release", rec.RunPoint, "SIM_WAITTRIG_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            }
        }

        public void SimulatePerformingTransfer(string rcsTaskId, TransferOperationType opType, string customReqCode = null)
        {
            var rec = RequireTask(rcsTaskId);
            rec.HasPerformedTransfer = true;
            rec.WaitingTrigger = false;
            rec.LastNote = opType == TransferOperationType.Pick ? "AGV Performing Pick" : "AGV Performing Drop";
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Info,
                opType == TransferOperationType.Pick ? "SIM_AGV_PERFORMING_PICK" : "SIM_AGV_PERFORMING_DROP",
                rec.RcsTaskId,
                rec.LastNote);

            EmitCallback(rec, "tranfer", rec.RunPoint, customReqCode ?? ("SIM_TRF_" + Guid.NewGuid().ToString("N").Substring(0, 8)));
        }

        public void SimulateAgvLeavesStation(string rcsTaskId, bool alsoCompleteTask = false)
        {
            var rec = RequireTask(rcsTaskId);
            rec.HasExitedStation = true;
            rec.LastNote = "AGV Exited Station Zone";
            if (alsoCompleteTask)
            {
                rec.TaskStatus = "9";
                rec.LastNote = "AGV Exited & Task Completed";
            }
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Info, "SIM_AGV_LEFT_STATION", rec.RcsTaskId,
                "Simulated station-exit physical clearance confirmed for " + rec.RcsTaskId);

            if (alsoCompleteTask)
            {
                EmitCallback(rec, "release", rec.RunPoint + "_EXIT", "SIM_EXIT_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            }
        }

        public void SimulateTaskCompleted(string rcsTaskId, bool includeExitEvidence = false, string customReqCode = null)
        {
            var rec = RequireTask(rcsTaskId);
            rec.TaskStatus = "9";
            if (includeExitEvidence)
            {
                rec.HasExitedStation = true;
            }
            rec.LastNote = includeExitEvidence ? "Task Completed + Exit Verified" : "Task Completed (NO Exit Evidence Yet)";
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Info, "SIM_RCS_TASK_COMPLETED", rec.RcsTaskId,
                "TaskStatus=9 (HasExitedStation=" + rec.HasExitedStation + ")");

            EmitCallback(rec, "release", rec.RunPoint, customReqCode ?? ("SIM_END_" + Guid.NewGuid().ToString("N").Substring(0, 8)));
        }

        public void SimulateTaskFailed(string rcsTaskId, string reason = "Simulated AGV hardware fault")
        {
            var rec = RequireTask(rcsTaskId);
            rec.TaskStatus = "10";
            rec.WaitingTrigger = false;
            rec.LastNote = "Task Failed: " + reason;
            TaskUpdated?.Invoke(rec);

            LogSim(EventLogLevel.Error, "SIM_RCS_TASK_FAILED", rec.RcsTaskId, reason);
        }

        public void EmitCustomCallback(string rcsTaskId, string method, string currentPositionCode, string reqCode, string agvCode = null)
        {
            SimulatedRcsTaskRecord rec = GetTask(rcsTaskId);
            string effectiveAgv = agvCode ?? (rec != null ? rec.AgvCode : "22444");
            EmitRawCallback(rcsTaskId, method, currentPositionCode, reqCode, effectiveAgv);
        }

        public bool HasVerifiedAgvExitedStation(string rcsTaskId, string plcId, string stationId)
        {
            var rec = GetTask(rcsTaskId);
            return rec != null && rec.HasExitedStation;
        }

        private void EmitCallback(SimulatedRcsTaskRecord rec, string method, string currentPositionCode, string reqCode)
        {
            EmitRawCallback(rec.RcsTaskId, method, currentPositionCode, reqCode, rec.AgvCode ?? "22444");
        }

        private void EmitRawCallback(string taskCode, string method, string positionCode, string reqCode, string robotCode)
        {
            string json = string.Format(
                "{{\"reqCode\":\"{0}\",\"reqTime\":\"{1}\",\"taskCode\":\"{2}\",\"robotCode\":\"{3}\",\"method\":\"{4}\",\"currentPositionCode\":\"{5}\"}}",
                Escape(reqCode),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Escape(taskCode),
                Escape(robotCode),
                Escape(method),
                Escape(positionCode));

            Action dispatch = () =>
            {
                if (_rawCallbackSink != null)
                {
                    _rawCallbackSink(json);
                }

                var ev = new RcsTaskCallbackEvent
                {
                    ReceivedAtUtc = DateTime.UtcNow,
                    RemoteIp = "SIM_RCS",
                    RequestPath = "/agvcallteam",
                    HttpMethod = "POST",
                    HttpStatus = 200,
                    ReqCode = reqCode,
                    TaskCode = taskCode,
                    RobotCode = robotCode,
                    Method = method,
                    CurrentPositionCode = positionCode,
                    MaskedRawBody = json
                };
                SimulatedCallbackEmitted?.Invoke(ev);
            };

            if (SimulatedCallbackDelayMs > 0)
            {
                int delay = SimulatedCallbackDelayMs;
                Task.Run(async () =>
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    dispatch();
                });
            }
            else
            {
                dispatch();
            }
        }

        private async Task ApplyLatencyAsync(CancellationToken ct)
        {
            if (SimulatedLatencyMs > 0)
            {
                await Task.Delay(SimulatedLatencyMs, ct).ConfigureAwait(false);
            }
        }

        private SimulatedRcsTaskRecord RequireTask(string rcsTaskId)
        {
            var rec = GetTask(rcsTaskId);
            if (rec == null)
            {
                throw new InvalidOperationException("Simulated RCS task not found: " + rcsTaskId);
            }
            return rec;
        }

        private static string Escape(string s)
        {
            return (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private void LogSim(EventLogLevel level, string eventType, string rcsTaskId, string description)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                OperationMode = OperationMode.Simulation,
                EventType = eventType,
                RcsTaskId = rcsTaskId,
                Result = "SIMULATION",
                Description = description
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
        }
    }
}
