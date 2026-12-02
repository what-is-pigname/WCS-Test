using System;
using System.Collections.Generic;

namespace AgvInterface.Core.Models
{
    public class PlcRuntimeStatus
    {
        public string PlcId { get; set; }
        public string PlcName { get; set; }
        public string IpAddress { get; set; }
        public int Port { get; set; }
        public bool IsPortUnverified { get; set; } = true;
        public PlcConnectionState ConnectionState { get; set; } = PlcConnectionState.Disconnected;
        public bool IsPolling { get; set; }
        public DateTime? LastSuccessfulIoUtc { get; set; }
        public string LastErrorMessage { get; set; }
        public long LastPollDurationMs { get; set; }
        public int ConsecutiveErrors { get; set; }
        public OperationMode OperationMode { get; set; }
        public bool IsWriteLocked { get; set; }
    }

    public class StationIoSnapshot
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string StationName { get; set; }
        public int MissionRequest { get; set; }
        public int ReadyTransfer { get; set; }
        public int MissionCompleted { get; set; }
        public int AgvTransfer { get; set; }
        public int MissionFeedback { get; set; }
        public HandshakeState HandshakeState { get; set; } = HandshakeState.Idle;
        public bool RequiresRecovery { get; set; }
        public DateTime? LastUpdatedLocal { get; set; }
        public string ActiveTaskSessionId { get; set; }
        public string ActiveTaskNo { get; set; }
        public string ActiveRcsTaskId { get; set; }
    }

    public class IoPointLiveValue
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string SignalName { get; set; }
        public string Address { get; set; }
        public IoDataType DataType { get; set; }
        public IoDirection Direction { get; set; }
        public string CurrentValue { get; set; } = "-";
        public string DecodedMeaning { get; set; } = string.Empty;
        public string ValueContext { get; set; } = string.Empty;
        public DateTime? LastChangedLocal { get; set; }
    }

    public class PlcMonitorCycleSnapshot
    {
        public PlcRuntimeStatus PlcStatus { get; set; }
        public IReadOnlyList<StationIoSnapshot> Stations { get; set; }
        public IReadOnlyList<IoPointLiveValue> IoPoints { get; set; }
    }
}
