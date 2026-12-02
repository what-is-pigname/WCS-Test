using System;

namespace AgvInterface.Core.Models
{
    /// <summary>
    /// Represents a single execution session for a station, linking internal TaskSessionId,
    /// user-configured TaskNo, and RCS-assigned RcsTaskId.
    /// </summary>
    public class TaskSession
    {
        public string TaskSessionId { get; set; }
        public string TaskNo { get; set; }
        public string PlcId { get; set; }
        public string StationId { get; set; }
        public TransferOperationType OperationType { get; set; }
        public string RunPoint { get; set; }
        public string RcsTaskId { get; set; }
        public CreateTaskStatus CreateTaskStatus { get; set; } = CreateTaskStatus.CreateTaskPending;
        public string ReqCode { get; set; }
        public string TriggerReqCode { get; set; }
        public string AssignedAgvCode { get; set; }
        public string TaskStatus { get; set; }
        public TriggerStatus TriggerStatus { get; set; } = TriggerStatus.NotTriggered;
        public HandshakeState HandshakeState { get; set; } = HandshakeState.TaskCreating;
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public string ErrorStatus { get; set; }
        public string ErrorDescription { get; set; }
        public string PairedDropPlcId { get; set; }
        public string PairedDropStationId { get; set; }
        public bool IsDropPhase { get; set; }
        public bool IsClosed { get; set; }
    }
}
