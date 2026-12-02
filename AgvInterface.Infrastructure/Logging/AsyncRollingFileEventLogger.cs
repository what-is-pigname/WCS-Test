using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Logging
{
    /// <summary>
    /// Non-blocking asynchronous daily rolling JSONL event logger.
    /// Guarantees PLC 200ms polling loops never stall on disk I/O.
    /// </summary>
    public class AsyncRollingFileEventLogger : IEventLogger
    {
        private sealed class QueueItem
        {
            public LogEvent Event { get; set; }
            public ManualResetEventSlim FlushBarrier { get; set; }
        }

        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly string _logDirectory;
        private readonly string _filePrefix;
        private readonly BlockingCollection<QueueItem> _queue = new BlockingCollection<QueueItem>(16384);
        private readonly Thread _workerThread;
        private volatile bool _disposed;

        public event Action<LogEvent> EventLogged;

        public string LogDirectory => _logDirectory;

        public AsyncRollingFileEventLogger(string logDirectory, string filePrefix = "agv_interface")
        {
            if (string.IsNullOrWhiteSpace(logDirectory))
                throw new ArgumentException("Log directory is required.", nameof(logDirectory));

            _logDirectory = Path.GetFullPath(logDirectory);
            _filePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "agv_interface" : filePrefix.Trim();
            if (!Directory.Exists(_logDirectory))
                Directory.CreateDirectory(_logDirectory);

            _workerThread = new Thread(ProcessLoop)
            {
                IsBackground = true,
                Name = "AgvInterface-AsyncEventLogger"
            };
            _workerThread.Start();
        }

        public void Log(LogEvent logEvent)
        {
            if (logEvent == null || _disposed) return;

            if (logEvent.TimestampLocal == default(DateTime))
                logEvent.TimestampLocal = DateTime.Now;

            if (!string.IsNullOrEmpty(logEvent.Description))
                logEvent.Description = MaskSensitiveTokens(logEvent.Description);

            try
            {
                EventLogged?.Invoke(logEvent);
            }
            catch
            {
                // UI subscriber errors must never disrupt core/logging pipeline
            }

            if (!_queue.IsAddingCompleted)
            {
                try
                {
                    _queue.TryAdd(new QueueItem { Event = logEvent });
                }
                catch (InvalidOperationException)
                {
                    // Concurrent completion during shutdown
                }
            }
        }

        public void Flush()
        {
            if (_disposed || _queue.IsAddingCompleted) return;
            using (var barrier = new ManualResetEventSlim(false))
            {
                if (_queue.TryAdd(new QueueItem { FlushBarrier = barrier }, 2000))
                {
                    barrier.Wait(5000);
                }
            }
        }

        private void ProcessLoop()
        {
            string currentDate = null;
            StreamWriter writer = null;

            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    if (item.Event != null)
                    {
                        string dateKey = item.Event.TimestampLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (!string.Equals(currentDate, dateKey, StringComparison.Ordinal) || writer == null)
                        {
                            writer?.Flush();
                            writer?.Dispose();
                            currentDate = dateKey;
                            string filePath = Path.Combine(_logDirectory, _filePrefix + "_" + dateKey + ".jsonl");
                            var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                            writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = false };
                        }

                        var payload = new
                        {
                            timestamp = item.Event.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                            level = item.Event.Level.ToString(),
                            operationMode = item.Event.OperationMode.ToString(),
                            triggerMode = item.Event.TriggerMode.HasValue ? item.Event.TriggerMode.Value.ToString() : null,
                            eventType = item.Event.EventType,
                            plcId = item.Event.PlcId,
                            stationId = item.Event.StationId,
                            signalName = item.Event.SignalName,
                            address = item.Event.Address,
                            dataType = item.Event.DataType,
                            oldValue = item.Event.OldValue,
                            newValue = item.Event.NewValue,
                            taskSessionId = item.Event.TaskSessionId,
                            taskNo = item.Event.TaskNo,
                            rcsTaskId = item.Event.RcsTaskId,
                            result = item.Event.Result,
                            description = item.Event.Description
                        };

                        writer.WriteLine(Serializer.Serialize(payload));
                        if (_queue.Count == 0)
                            writer.Flush();
                    }

                    if (item.FlushBarrier != null)
                    {
                        writer?.Flush();
                        item.FlushBarrier.Set();
                    }
                }
            }
            finally
            {
                try
                {
                    writer?.Flush();
                    writer?.Dispose();
                }
                catch
                {
                }
            }
        }

        public static string MaskSensitiveTokens(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return Regex.Replace(
                text,
                "(\"tokenCode\"\\s*:\\s*\")[^\"]*(\")",
                "$1******$2",
                RegexOptions.IgnoreCase);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
            _workerThread.Join(5000);
            _queue.Dispose();
        }
    }
}
