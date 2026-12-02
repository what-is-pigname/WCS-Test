using System;
using System.Collections.Generic;

namespace AgvInterface.Core.Models
{
    public class PlcConfig
    {
        public string PlcId { get; set; }
        public string PlcName { get; set; }
        public string Protocol { get; set; } = "MC_3E_BINARY";
        public string IpAddress { get; set; }
        public int Port { get; set; } = 5000;
        public byte NetworkNo { get; set; } = 0;
        public byte PcNo { get; set; } = 0xFF;
        public int ConnectionTimeoutMs { get; set; } = 3000;
        public int PollingIntervalMs { get; set; } = 200;
        public int ReconnectDelayMs { get; set; } = 3000;
        public bool Enable { get; set; } = true;
    }

    public class StationConfig
    {
        public string StationId { get; set; }
        public string PlcId { get; set; }
        public string StationName { get; set; }
        public int SortOrder { get; set; }
        public int RackGroup { get; set; } = 0;
        public bool Enable { get; set; } = true;
    }

    public class IoSignalDefinition
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string SignalName { get; set; }
        public string Address { get; set; }
        public string DeviceType { get; set; }
        public int NumericAddress { get; set; }
        public IoDataType DataType { get; set; }
        public IoDirection Direction { get; set; }
        public string Description { get; set; }
        public string ValueContext { get; set; }
        public bool Enable { get; set; } = true;
    }

    public class ValueDefinition
    {
        public string SignalName { get; set; }
        public string Value { get; set; }
        public string HandshakeStage { get; set; }
        public string Description { get; set; }
        public string HandlingAction { get; set; }
        public string CorrespondingState { get; set; }
    }

    public class PlcIoConfiguration
    {
        public List<PlcConfig> Plcs { get; set; } = new List<PlcConfig>();
        public List<StationConfig> Stations { get; set; } = new List<StationConfig>();
        public List<IoSignalDefinition> IoMappings { get; set; } = new List<IoSignalDefinition>();
        public List<ValueDefinition> ValueDefinitions { get; set; } = new List<ValueDefinition>();
        public int AgvWaitTimeoutSec { get; set; } = 30;
        public int PlcWaitTimeoutSec { get; set; } = 10;
    }

    public class IoChangeEvent
    {
        public DateTime TimestampLocal { get; set; }
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string SignalName { get; set; }
        public string Address { get; set; }
        public IoDataType DataType { get; set; }
        public string OldValue { get; set; }
        public string NewValue { get; set; }
        public string Description { get; set; }
    }

    public class PlcWordReadResult
    {
        public bool Success { get; set; }
        public int[] Values { get; set; }
        public ushort EndCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    public class PlcBitReadResult
    {
        public bool Success { get; set; }
        public bool[] Values { get; set; }
        public ushort EndCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    public class PlcWriteResult
    {
        public bool Success { get; set; }
        public ushort EndCode { get; set; }
        public bool IsAmbiguous { get; set; }
        public string ErrorMessage { get; set; }
    }
}
