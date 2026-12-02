using System;
using System.Collections.Generic;

namespace AgvInterface.Core.Models
{
    public class RcsConnectionConfig
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 8182;
        public string ClientCode { get; set; } = "ETEK";
        public string TokenCode { get; set; } = string.Empty;
        public int TimeoutMs { get; set; } = 10000;
        public string MapCode { get; set; } = string.Empty;
        public string MapShortName { get; set; } = string.Empty;
    }

    public class CallbackListenerConfig
    {
        public string BindLanIp { get; set; } = string.Empty;
        public int Port { get; set; } = 8080;
        public string CallbackPath { get; set; } = "/agvcallteam";
        public bool Enabled { get; set; } = true;
    }

    public class RcsOperationTemplateConfig
    {
        public string TaskNo { get; set; } = string.Empty;
        public string AgvCode { get; set; } = string.Empty;
        public string RackCode { get; set; } = string.Empty;
    }

    public class StationRunPointConfig
    {
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public string MapPositionCode { get; set; } = string.Empty;
        public string PickRunPoint { get; set; } = string.Empty;
        public string DropRunPoint { get; set; } = string.Empty;
    }

    public class RcsTimeoutsConfig
    {
        public int AgvAssignmentTimeoutMs { get; set; } = 60000;
        public int AgvApproachTimeoutMs { get; set; } = 300000;
        public int PlcReadyTimeoutMs { get; set; } = 30000;
        public int AgvTransferTimeoutMs { get; set; } = 120000;
        public int PlcCompletedTimeoutMs { get; set; } = 15000;
        public int TaskStatusPollIntervalMs { get; set; } = 1000;
    }

    public class RcsTaskConfig
    {
        public RcsConnectionConfig Connection { get; set; } = new RcsConnectionConfig();
        public CallbackListenerConfig CallbackListener { get; set; } = new CallbackListenerConfig();
        public string SharedTaskTemplate { get; set; } = "Q1PICKcopy";
        public RunPointFieldMapping RunPointMapping { get; set; } = RunPointFieldMapping.Unverified;
        public RcsOperationTemplateConfig Pick { get; set; } = new RcsOperationTemplateConfig();
        public RcsOperationTemplateConfig Drop { get; set; } = new RcsOperationTemplateConfig();
        public List<StationRunPointConfig> StationRunPoints { get; set; } = new List<StationRunPointConfig>();
        public Dictionary<string, int> AgvIdMapping { get; set; } = new Dictionary<string, int>();
        public RcsTimeoutsConfig Timeouts { get; set; } = new RcsTimeoutsConfig();
    }

    public class RcsCreateTaskCommand
    {
        public string ReqCode { get; set; }
        public string TaskTemplate { get; set; }
        public string RunPoint { get; set; }
        public string AgvCode { get; set; }
        public string RackCode { get; set; }
    }

    public class RcsCreateTaskResult
    {
        public bool IsAccepted { get; set; }
        public bool IsNeedNotResend { get; set; }
        public bool IsRetryable { get; set; }
        public bool IsOutcomeUnknown { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string RcsTaskId { get; set; }
        public string ReqCode { get; set; }
    }

    public class RcsTaskStatusResult
    {
        public bool Success { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string TaskCode { get; set; }
        public string TaskTyp { get; set; }
        public string TaskStatus { get; set; }
        public string AgvCode { get; set; }
    }

    public class RcsAgvSnapshot
    {
        public string RobotCode { get; set; }
        public string Status { get; set; }
        public string Stop { get; set; }
        public string ExclType { get; set; }
        public string PosX { get; set; }
        public string PosY { get; set; }
        public string Speed { get; set; }
        public string PodCode { get; set; }
        public string MapCode { get; set; }
    }

    public class RcsCommandResult
    {
        public bool Success { get; set; }
        public bool IsNeedNotResend { get; set; }
        public bool IsRetryable { get; set; }
        public bool IsOutcomeUnknown { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string ReqCode { get; set; }
    }

    public class RcsTaskCallbackEvent
    {
        public DateTime ReceivedAtUtc { get; set; }
        public string RemoteIp { get; set; }
        public string RequestPath { get; set; }
        public string HttpMethod { get; set; }
        public int HttpStatus { get; set; }
        public string ReqCode { get; set; }
        public string ReqTime { get; set; }
        public string TaskCode { get; set; }
        public string RobotCode { get; set; }
        public string Method { get; set; }
        public string CurrentPositionCode { get; set; }
        public string CooX { get; set; }
        public string CooY { get; set; }
        public string PodCode { get; set; }
        public string WbCode { get; set; }
        public string MaskedRawBody { get; set; }
    }

    public class RcsWarningEvent
    {
        public DateTime ReceivedAtUtc { get; set; }
        public string RobotCode { get; set; }
        public string TaskCode { get; set; }
        public string BeginTime { get; set; }
        public string WarnContent { get; set; }
    }
}
