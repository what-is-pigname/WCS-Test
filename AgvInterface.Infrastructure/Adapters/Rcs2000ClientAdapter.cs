using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;
using Rcs2000.Client;
using Rcs2000.Client.Models;
using Rcs2000.Client.Models.Requests;
using Rcs2000.Client.Models.Responses;

namespace AgvInterface.Infrastructure.Adapters
{
    /// <summary>
    /// Adapter wrapping Rcs2000.Client without modifying sub_app\RCS2000Demo.
    /// Enforces RunPoint Open Question guard, CreateTask/ContinueTask OutcomeUnknown handling,
    /// and Stage 4 safety lock against accidental real RCS dispatch.
    /// </summary>
    public sealed class Rcs2000ClientAdapter : IRcsClient
    {
        private readonly IRcs2000Client _client;
        private readonly RcsConnectionConfig _config;
        private readonly RunPointFieldMapping _runPointMapping;
        private readonly Func<bool> _canCreateTask;
        private readonly Func<bool> _canContinueTask;
        private readonly Func<bool> _canCancelTask;
        private readonly bool _ownsClient;
        private bool _isConnected;
        private bool _disposed;

        public bool IsConnected { get { return _isConnected; } }
        public RunPointFieldMapping RunPointMapping { get { return _runPointMapping; } }
        public bool IsControlLocked { get { return !_canCreateTask() && !_canContinueTask() && !_canCancelTask(); } }

        public Rcs2000ClientAdapter(
            RcsConnectionConfig config,
            RunPointFieldMapping runPointMapping = RunPointFieldMapping.Unverified,
            bool allowControlCalls = false)
            : this(config, runPointMapping, () => allowControlCalls, () => allowControlCalls, () => allowControlCalls)
        {
        }

        public Rcs2000ClientAdapter(
            RcsConnectionConfig config,
            RunPointFieldMapping runPointMapping,
            Func<bool> canCreateTask,
            Func<bool> canContinueTask,
            Func<bool> canCancelTask)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _config = config;
            _runPointMapping = runPointMapping;
            _canCreateTask = canCreateTask ?? (() => false);
            _canContinueTask = canContinueTask ?? (() => false);
            _canCancelTask = canCancelTask ?? (() => false);
            _ownsClient = true;

            var options = new Rcs2000Options
            {
                Host = config.Host,
                Port = config.Port,
                ClientCode = config.ClientCode,
                TokenCode = config.TokenCode,
                TimeoutMs = config.TimeoutMs > 0 ? config.TimeoutMs : 10000
            };

            _client = new Rcs2000Client(options);
        }

        public Rcs2000ClientAdapter(
            IRcs2000Client innerClient,
            RcsConnectionConfig config = null,
            RunPointFieldMapping runPointMapping = RunPointFieldMapping.Unverified,
            bool allowControlCalls = true,
            bool ownsClient = false)
        {
            _client = innerClient ?? throw new ArgumentNullException(nameof(innerClient));
            _config = config ?? new RcsConnectionConfig();
            _runPointMapping = runPointMapping;
            _canCreateTask = () => allowControlCalls;
            _canContinueTask = () => allowControlCalls;
            _canCancelTask = () => allowControlCalls;
            _ownsClient = ownsClient;
        }

        public async Task<bool> CheckHealthAsync(CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            string mapName = !string.IsNullOrWhiteSpace(_config.MapShortName)
                ? _config.MapShortName
                : _config.MapCode;

            bool ok = await _client.PingAsync(mapName, ct).ConfigureAwait(false);
            _isConnected = ok;
            return ok;
        }

        public async Task<RcsCreateTaskResult> CreateTaskAsync(RcsCreateTaskCommand command, CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            if (command == null) throw new ArgumentNullException(nameof(command));

            string reqCode = string.IsNullOrWhiteSpace(command.ReqCode)
                ? Guid.NewGuid().ToString("N").Substring(0, 16)
                : command.ReqCode.Trim();

            if (!_canCreateTask())
            {
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    Code = "STAGE4_REAL_RCS_LOCKED",
                    ReqCode = reqCode,
                    Message = "Real RCS task creation is locked (AllowRealRcsCreateTask = false)."
                };
            }

            if (_runPointMapping == RunPointFieldMapping.Unverified && !string.IsNullOrWhiteSpace(command.RunPoint))
            {
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    Code = "UNVERIFIED_RUNPOINT_MAPPING",
                    ReqCode = reqCode,
                    Message = "Open Question: RunPoint to API field mapping (positionCodePath vs wbCode for Q1PICKcopy) is unverified. Refusing to guess."
                };
            }

            var request = new GenAgvSchedulingTaskRequest
            {
                reqCode = reqCode,
                taskTyp = command.TaskTemplate,
                agvCode = string.IsNullOrWhiteSpace(command.AgvCode) ? null : command.AgvCode.Trim(),
                podCode = string.IsNullOrWhiteSpace(command.RackCode) ? null : command.RackCode.Trim()
            };

            if (!string.IsNullOrWhiteSpace(command.RunPoint))
            {
                string trimmedRp = command.RunPoint.Trim();
                if (_runPointMapping == RunPointFieldMapping.PositionCodePath)
                {
                    var points = trimmedRp
                        .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .Where(p => !string.IsNullOrEmpty(p))
                        .Select(p => new PositionCodePathItem { type = "00", positionCode = p })
                        .ToList();
                    if (points.Count > 0)
                    {
                        request.positionCodePath = points;
                    }
                }
                else if (_runPointMapping == RunPointFieldMapping.WbCode)
                {
                    request.wbCode = trimmedRp;
                }
            }

            try
            {
                RcsResponse<string> resp = await _client.GenAgvSchedulingTaskAsync(request, ct).ConfigureAwait(false);
                _isConnected = true;

                return new RcsCreateTaskResult
                {
                    IsAccepted = resp.IsSuccess && !string.IsNullOrWhiteSpace(resp.data),
                    IsNeedNotResend = resp.IsNeedNotResend,
                    IsRetryable = resp.IsRetryable,
                    IsOutcomeUnknown = false,
                    Code = resp.code,
                    Message = resp.message,
                    RcsTaskId = resp.data,
                    ReqCode = string.IsNullOrWhiteSpace(resp.reqCode) ? reqCode : resp.reqCode
                };
            }
            catch (Rcs2000Exception ex)
            {
                _isConnected = false;
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsOutcomeUnknown = true,
                    Code = !string.IsNullOrWhiteSpace(ex.StatusCode) ? ex.StatusCode : "TIMEOUT_OR_COMM_ERROR",
                    Message = ex.Message,
                    ReqCode = reqCode
                };
            }
            catch (OperationCanceledException ex)
            {
                _isConnected = false;
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsOutcomeUnknown = true,
                    Code = "TIMEOUT_OR_CANCELED",
                    Message = ex.Message,
                    ReqCode = reqCode
                };
            }
            catch (Exception ex)
            {
                _isConnected = false;
                return new RcsCreateTaskResult
                {
                    IsAccepted = false,
                    IsOutcomeUnknown = true,
                    Code = "TRANSPORT_ERROR",
                    Message = ex.Message,
                    ReqCode = reqCode
                };
            }
        }

        public async Task<RcsTaskStatusResult> QueryTaskStatusAsync(string taskCode, CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(taskCode))
            {
                return new RcsTaskStatusResult { Success = false, Code = "INVALID_TASKCODE", Message = "taskCode is required." };
            }

            var req = new QueryTaskStatusRequest
            {
                taskCodes = new List<string> { taskCode.Trim() }
            };

            try
            {
                var resp = await _client.QueryTaskStatusAsync(req, ct).ConfigureAwait(false);
                _isConnected = true;
                var first = resp.data != null ? resp.data.FirstOrDefault() : null;
                return new RcsTaskStatusResult
                {
                    Success = resp.IsSuccess && first != null,
                    Code = resp.code,
                    Message = resp.message,
                    TaskCode = first != null ? first.taskCode : taskCode.Trim(),
                    TaskTyp = first != null ? first.taskTyp : null,
                    TaskStatus = first != null ? first.taskStatus : null,
                    AgvCode = first != null ? first.agvCode : null
                };
            }
            catch (Exception ex)
            {
                _isConnected = false;
                return new RcsTaskStatusResult
                {
                    Success = false,
                    Code = "COMM_ERROR",
                    Message = ex.Message,
                    TaskCode = taskCode.Trim()
                };
            }
        }

        public async Task<IReadOnlyList<RcsTaskStatusResult>> QueryTasksByAgvAsync(string agvCode, CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(agvCode))
            {
                return new List<RcsTaskStatusResult>();
            }

            var req = new QueryTaskStatusRequest { agvCode = agvCode.Trim() };
            try
            {
                var resp = await _client.QueryTaskStatusAsync(req, ct).ConfigureAwait(false);
                _isConnected = true;
                if (!resp.IsSuccess || resp.data == null)
                {
                    return new List<RcsTaskStatusResult>();
                }

                return resp.data.Select(d => new RcsTaskStatusResult
                {
                    Success = true,
                    Code = resp.code,
                    Message = resp.message,
                    TaskCode = d.taskCode,
                    TaskTyp = d.taskTyp,
                    TaskStatus = d.taskStatus,
                    AgvCode = d.agvCode
                }).ToList();
            }
            catch
            {
                _isConnected = false;
                return new List<RcsTaskStatusResult>();
            }
        }

        public async Task<IReadOnlyList<RcsAgvSnapshot>> QueryAgvStatusAsync(string mapCodeOrShortName = null, CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            var req = new QueryAgvStatusRequest
            {
                mapCode = mapCodeOrShortName,
                mapShortName = mapCodeOrShortName
            };

            try
            {
                var resp = await _client.QueryAgvStatusAsync(req, ct).ConfigureAwait(false);
                _isConnected = true;
                if (!resp.IsSuccess || resp.data == null)
                {
                    return new List<RcsAgvSnapshot>();
                }

                return resp.data.Select(a => new RcsAgvSnapshot
                {
                    RobotCode = a.robotCode,
                    Status = a.status,
                    Stop = a.stop,
                    ExclType = a.exclType,
                    PosX = a.posX,
                    PosY = a.posY,
                    Speed = a.speed,
                    PodCode = a.podCode,
                    MapCode = a.mapCode
                }).ToList();
            }
            catch
            {
                _isConnected = false;
                return new List<RcsAgvSnapshot>();
            }
        }

        public async Task<RcsCommandResult> ContinueTaskAsync(string taskCode, string reqCode = null, CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(taskCode))
            {
                return new RcsCommandResult { Success = false, Code = "INVALID_TASKCODE", Message = "taskCode is required." };
            }

            string effectiveReqCode = string.IsNullOrWhiteSpace(reqCode)
                ? Guid.NewGuid().ToString("N").Substring(0, 16)
                : reqCode.Trim();

            if (!_canContinueTask())
            {
                return new RcsCommandResult
                {
                    Success = false,
                    Code = "STAGE4_REAL_RCS_LOCKED",
                    ReqCode = effectiveReqCode,
                    Message = "Real RCS continueTask is locked (AllowRealRcsContinueTask = false)."
                };
            }

            // Task-level trigger: send taskCode only; leave taskSeq null so RCS advances the active waiting point.
            var req = new ContinueTaskRequest
            {
                reqCode = effectiveReqCode,
                taskCode = taskCode.Trim()
            };

            try
            {
                var resp = await _client.ContinueTaskAsync(req, ct).ConfigureAwait(false);
                _isConnected = true;
                return new RcsCommandResult
                {
                    Success = resp.IsSuccess || resp.IsNeedNotResend,
                    IsNeedNotResend = resp.IsNeedNotResend,
                    IsRetryable = resp.IsRetryable,
                    IsOutcomeUnknown = false,
                    Code = resp.code,
                    Message = resp.message,
                    ReqCode = string.IsNullOrWhiteSpace(resp.reqCode) ? effectiveReqCode : resp.reqCode
                };
            }
            catch (Exception ex)
            {
                _isConnected = false;
                return new RcsCommandResult
                {
                    Success = false,
                    IsOutcomeUnknown = true,
                    Code = "TIMEOUT_OR_COMM_ERROR",
                    Message = ex.Message,
                    ReqCode = effectiveReqCode
                };
            }
        }

        public async Task<RcsCommandResult> CancelTaskAsync(string taskCode, string forceCancel = "0", CancellationToken ct = default(CancellationToken))
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(taskCode))
            {
                return new RcsCommandResult { Success = false, Code = "INVALID_TASKCODE", Message = "taskCode is required." };
            }

            string effectiveReqCode = Guid.NewGuid().ToString("N").Substring(0, 16);
            if (!_canCancelTask())
            {
                return new RcsCommandResult
                {
                    Success = false,
                    Code = "STAGE4_REAL_RCS_LOCKED",
                    ReqCode = effectiveReqCode,
                    Message = "Real RCS cancelTask is locked (AllowRealRcsCancelTask = false)."
                };
            }

            var req = new CancelTaskRequest
            {
                reqCode = effectiveReqCode,
                taskCode = taskCode.Trim(),
                forceCancel = string.IsNullOrWhiteSpace(forceCancel) ? "0" : forceCancel.Trim()
            };

            try
            {
                var resp = await _client.CancelTaskAsync(req, ct).ConfigureAwait(false);
                _isConnected = true;
                return new RcsCommandResult
                {
                    Success = resp.IsSuccess || resp.IsNeedNotResend,
                    IsNeedNotResend = resp.IsNeedNotResend,
                    IsRetryable = resp.IsRetryable,
                    IsOutcomeUnknown = false,
                    Code = resp.code,
                    Message = resp.message,
                    ReqCode = string.IsNullOrWhiteSpace(resp.reqCode) ? effectiveReqCode : resp.reqCode
                };
            }
            catch (Exception ex)
            {
                _isConnected = false;
                return new RcsCommandResult
                {
                    Success = false,
                    IsOutcomeUnknown = true,
                    Code = "TIMEOUT_OR_COMM_ERROR",
                    Message = ex.Message,
                    ReqCode = effectiveReqCode
                };
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(Rcs2000ClientAdapter));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsClient)
            {
                _client.Dispose();
            }
        }
    }
}
