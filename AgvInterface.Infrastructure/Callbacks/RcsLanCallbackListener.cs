using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Callbacks
{
    /// <summary>
    /// Independent LAN-bound HTTP POST listener for Hikrobot RCS-2000 callbacks (appCode 1003, /agvcallteam).
    /// Strictly refuses localhost/127.0.0.1 fallback, logs token-masked raw requests,
    /// responds asynchronously without blocking PLC polling, and dispatches queued events cleanly.
    /// </summary>
    public sealed class RcsLanCallbackListener : IRcsCallbackListener
    {
        private static readonly Regex TokenMaskRegex = new Regex(
            "\"(tokenCode|token)\"\\s*:\\s*\"[^\"]*\"",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 32
        };

        private readonly IEventLogger _logger;
        private readonly bool _allowExplicitTestHostBind;
        private readonly object _sync = new object();

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask;
        private Task _queueWorkerTask;
        private BlockingCollection<RcsTaskCallbackEvent> _eventQueue;
        private CallbackListenerState _state = CallbackListenerState.Stopped;
        private string _listeningUrl = string.Empty;
        private string _lastError = string.Empty;
        private string _expectedPath = "/agvcallteam";
        private bool _disposed;

        public CallbackListenerState State { get { return _state; } }
        public string ListeningUrl { get { return _listeningUrl; } }
        public string LastError { get { return _lastError; } }

        public event Action<RcsTaskCallbackEvent> TaskCallbackReceived;
        public event Action<CallbackListenerState, string> StateChanged;

        public RcsLanCallbackListener(IEventLogger logger)
            : this(logger, allowExplicitTestHostBind: false)
        {
        }

        internal RcsLanCallbackListener(IEventLogger logger, bool allowExplicitTestHostBind)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _allowExplicitTestHostBind = allowExplicitTestHostBind;
        }

        public void Start(CallbackListenerConfig config)
        {
            ThrowIfDisposed();
            if (config == null) throw new ArgumentNullException(nameof(config));

            Stop();

            string ip = (config.BindLanIp ?? string.Empty).Trim();
            string path = NormalizePath(config.CallbackPath);
            _expectedPath = path;

            if (string.IsNullOrWhiteSpace(ip))
            {
                SetState(CallbackListenerState.BindFailed, "BindLanIp is required. No localhost fallback is permitted.", string.Empty);
                LogLifecycle(EventLogLevel.Error, "CALLBACK_BIND_FAILED", null, _lastError);
                return;
            }

            if (!_allowExplicitTestHostBind &&
                (string.Equals(ip, "localhost", StringComparison.OrdinalIgnoreCase) || ip == "127.0.0.1" || ip == "::1"))
            {
                SetState(CallbackListenerState.BindFailed,
                    "Refusing to bind loopback address '" + ip + "'. Configure machine LAN IP (no localhost fallback).",
                    string.Empty);
                LogLifecycle(EventLogLevel.Error, "CALLBACK_BIND_FAILED", null, _lastError);
                return;
            }

            if (config.Port < 1 || config.Port > 65535)
            {
                SetState(CallbackListenerState.BindFailed, "Invalid callback port: " + config.Port, string.Empty);
                LogLifecycle(EventLogLevel.Error, "CALLBACK_BIND_FAILED", null, _lastError);
                return;
            }

            string displayUrl = string.Format("http://{0}:{1}{2}", ip, config.Port, path);
            string listenerPrefix = displayUrl.EndsWith("/") ? displayUrl : displayUrl + "/";

            lock (_sync)
            {
                try
                {
                    _cts = new CancellationTokenSource();
                    _eventQueue = new BlockingCollection<RcsTaskCallbackEvent>(4096);

                    _listener = new HttpListener();
                    _listener.Prefixes.Add(listenerPrefix);
                    _listener.Start();

                    _queueWorkerTask = Task.Run(() => DrainQueueLoop(_cts.Token));
                    _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

                    SetState(CallbackListenerState.Listening, string.Empty, displayUrl);
                    LogLifecycle(EventLogLevel.Info, "CALLBACK_LISTENER_STARTED", null,
                        "Listening on " + displayUrl + " (appCode=1003, no localhost fallback).");
                }
                catch (HttpListenerException ex)
                {
                    CleanupHandlesLocked();
                    string msg = string.Format(
                        "Failed to bind HTTP listener at {0} (NativeError={1}): {2}. Ensure Windows URLACL or Administrator privilege is configured.",
                        listenerPrefix, ex.ErrorCode, ex.Message);
                    SetState(CallbackListenerState.BindFailed, msg, displayUrl);
                    LogLifecycle(EventLogLevel.Error, "CALLBACK_BIND_FAILED", null, msg);
                }
                catch (Exception ex)
                {
                    CleanupHandlesLocked();
                    string msg = "Callback listener start error: " + ex.Message;
                    SetState(CallbackListenerState.BindFailed, msg, displayUrl);
                    LogLifecycle(EventLogLevel.Error, "CALLBACK_BIND_FAILED", null, msg);
                }
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                CleanupHandlesLocked();
                if (_state != CallbackListenerState.Stopped)
                {
                    SetState(CallbackListenerState.Stopped, string.Empty, string.Empty);
                    LogLifecycle(EventLogLevel.Info, "CALLBACK_LISTENER_STOPPED", null, "Callback listener stopped.");
                }
            }
        }

        /// <summary>
        /// Enqueues a synthetic or pre-captured HTTP callback payload into the exact same queue/masking/logging pipeline.
        /// Used by offline Simulation UI and automated tests.
        /// </summary>
        public RcsTaskCallbackEvent EnqueueSimulatedHttpPost(
            string rawJsonBody,
            string remoteIp = "127.0.0.1:0",
            string requestPath = "/agvcallteam")
        {
            var ev = ParseAndBuildEvent(rawJsonBody, remoteIp, requestPath, "POST", 200);
            LogHttpAccess(ev);

            if (_eventQueue != null && !_eventQueue.IsAddingCompleted)
            {
                _eventQueue.Add(ev);
            }
            else
            {
                TaskCallbackReceived?.Invoke(ev);
            }

            return ev;
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListener listener = _listener;
                if (listener == null || !listener.IsListening)
                {
                    break;
                }

                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }

                var _ = Task.Run(() => HandleHttpContextAsync(context));
            }
        }

        private async Task HandleHttpContextAsync(HttpListenerContext context)
        {
            string remoteIp = context.Request.RemoteEndPoint != null
                ? context.Request.RemoteEndPoint.ToString()
                : "Unknown";
            string requestPath = context.Request.Url != null ? context.Request.Url.AbsolutePath : "/";
            string httpMethod = context.Request.HttpMethod ?? "UNKNOWN";
            string rawBody = string.Empty;
            string reqCode = "UNKNOWN";
            int statusCode = 200;

            try
            {
                if (!string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    statusCode = 405;
                    await WriteJsonResponseAsync(context.Response, 405, "{\"code\":\"1\",\"message\":\"Method Not Allowed\",\"reqCode\":\"\"}").ConfigureAwait(false);
                    LogHttpAccess(ParseAndBuildEvent(string.Empty, remoteIp, requestPath, httpMethod, statusCode));
                    return;
                }

                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                {
                    rawBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                }

                RcsTaskCallbackEvent callbackEvent = ParseAndBuildEvent(rawBody, remoteIp, requestPath, httpMethod, 200);
                if (!string.IsNullOrWhiteSpace(callbackEvent.ReqCode))
                {
                    reqCode = callbackEvent.ReqCode;
                }

                LogHttpAccess(callbackEvent);

                if (_eventQueue != null && !_eventQueue.IsAddingCompleted)
                {
                    _eventQueue.Add(callbackEvent);
                }

                string ack = string.Format(
                    "{{\"code\":\"0\",\"message\":\"successful\",\"reqCode\":\"{0}\"}}",
                    EscapeJsonString(reqCode));
                await WriteJsonResponseAsync(context.Response, 200, ack).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                statusCode = 400;
                string errAck = string.Format(
                    "{{\"code\":\"1\",\"message\":\"{0}\",\"reqCode\":\"{1}\"}}",
                    EscapeJsonString(ex.Message),
                    EscapeJsonString(reqCode));
                try
                {
                    await WriteJsonResponseAsync(context.Response, 400, errAck).ConfigureAwait(false);
                }
                catch
                {
                }

                LogLifecycle(EventLogLevel.Error, "CALLBACK_HTTP_ERROR", null,
                    string.Format("RemoteIp={0}, Path={1}, Method={2}, HttpStatus={3}, Error={4}",
                        remoteIp, requestPath, httpMethod, statusCode, ex.Message));
            }
        }

        private void DrainQueueLoop(CancellationToken ct)
        {
            var queue = _eventQueue;
            if (queue == null) return;

            try
            {
                foreach (var ev in queue.GetConsumingEnumerable(ct))
                {
                    try
                    {
                        TaskCallbackReceived?.Invoke(ev);
                    }
                    catch (Exception ex)
                    {
                        LogLifecycle(EventLogLevel.Error, "CALLBACK_HANDLER_ERROR", ev.TaskCode,
                            "Callback subscriber exception: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        internal static RcsTaskCallbackEvent ParseAndBuildEvent(
            string rawJsonBody,
            string remoteIp,
            string requestPath,
            string httpMethod,
            int httpStatus)
        {
            string masked = MaskTokens(rawJsonBody);
            Dictionary<string, object> dict = null;
            if (!string.IsNullOrWhiteSpace(rawJsonBody))
            {
                dict = Json.DeserializeObject(rawJsonBody) as Dictionary<string, object>;
                if (dict == null)
                {
                    throw new FormatException("Callback payload must be a JSON object.");
                }
            }

            return new RcsTaskCallbackEvent
            {
                ReceivedAtUtc = DateTime.UtcNow,
                RemoteIp = remoteIp,
                RequestPath = requestPath,
                HttpMethod = httpMethod,
                HttpStatus = httpStatus,
                ReqCode = ReadString(dict, "reqCode"),
                ReqTime = ReadString(dict, "reqTime"),
                TaskCode = ReadString(dict, "taskCode"),
                RobotCode = ReadString(dict, "robotCode"),
                Method = ReadString(dict, "method"),
                CurrentPositionCode = ReadString(dict, "currentPositionCode"),
                CooX = ReadString(dict, "cooX"),
                CooY = ReadString(dict, "cooY"),
                PodCode = ReadString(dict, "podCode"),
                WbCode = ReadString(dict, "wbCode"),
                MaskedRawBody = masked
            };
        }

        public static string MaskTokens(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson)) return string.Empty;
            return TokenMaskRegex.Replace(rawJson, "\"$1\":\"***MASKED***\"");
        }

        private static string ReadString(Dictionary<string, object> dict, string key)
        {
            if (dict == null) return null;
            object val;
            if (dict.TryGetValue(key, out val) && val != null)
            {
                return Convert.ToString(val);
            }
            return null;
        }

        private static async Task WriteJsonResponseAsync(HttpListenerResponse response, int statusCode, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            response.StatusCode = statusCode;
            response.ContentType = "application/json;charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }

        private static string NormalizePath(string path)
        {
            string p = string.IsNullOrWhiteSpace(path) ? "/agvcallteam" : path.Trim();
            if (!p.StartsWith("/")) p = "/" + p;
            return p;
        }

        private static string EscapeJsonString(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return input.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        private void LogHttpAccess(RcsTaskCallbackEvent ev)
        {
            LogLifecycle(EventLogLevel.Info, "CALLBACK_HTTP_RECEIVED", ev.TaskCode,
                string.Format("RemoteIp={0} | Time={1:O} | {2} {3} -> HTTP {4} | Method={5} | Robot={6} | Pos={7} | Raw={8}",
                    ev.RemoteIp, ev.ReceivedAtUtc, ev.HttpMethod, ev.RequestPath, ev.HttpStatus,
                    ev.Method ?? "-", ev.RobotCode ?? "-", ev.CurrentPositionCode ?? "-", ev.MaskedRawBody));
        }

        private void LogLifecycle(EventLogLevel level, string eventType, string rcsTaskId, string description)
        {
            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = level,
                EventType = eventType,
                RcsTaskId = rcsTaskId,
                Result = _state.ToString(),
                Description = description
            });
        }

        private void SetState(CallbackListenerState state, string error, string url)
        {
            _state = state;
            _lastError = error ?? string.Empty;
            _listeningUrl = url ?? string.Empty;
            StateChanged?.Invoke(state, _lastError);
        }

        private void CleanupHandlesLocked()
        {
            try { _eventQueue?.CompleteAdding(); } catch { }
            try { _cts?.Cancel(); } catch { }
            try
            {
                if (_listener != null && _listener.IsListening)
                {
                    _listener.Stop();
                }
                _listener?.Close();
            }
            catch { }

            try { _queueWorkerTask?.Wait(500); } catch { }
            try { _acceptTask?.Wait(500); } catch { }

            _eventQueue?.Dispose();
            _cts?.Dispose();
            _listener = null;
            _eventQueue = null;
            _cts = null;
            _queueWorkerTask = null;
            _acceptTask = null;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(RcsLanCallbackListener));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
