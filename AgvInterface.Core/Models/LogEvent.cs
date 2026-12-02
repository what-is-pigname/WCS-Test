using System;

namespace AgvInterface.Core.Models
{
    public class LogEvent
    {
        public DateTime TimestampLocal { get; set; } = DateTime.Now;
        public EventLogLevel Level { get; set; } = EventLogLevel.Info;
        public OperationMode OperationMode { get; set; }
        public TriggerMode? TriggerMode { get; set; }
        public string EventType { get; set; }
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string SignalName { get; set; }
        public string Address { get; set; }
        public string DataType { get; set; }
        public string OldValue { get; set; }
        public string NewValue { get; set; }
        public string TaskSessionId { get; set; }
        public string TaskNo { get; set; }
        public string RcsTaskId { get; set; }
        public string Result { get; set; }
        public string Description { get; set; }
    }
}
