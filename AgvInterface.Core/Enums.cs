namespace AgvInterface.Core
{
    public enum OperationMode
    {
        Simulation,
        Real
    }

    public enum TriggerMode
    {
        Auto,
        Manual
    }

    public enum TransferOperationType
    {
        Pick = 1,
        Drop = 2
    }

    public enum PlcConnectionState
    {
        Disconnected,
        Reconnecting,
        Connected,
        CommunicationError
    }

    public enum HandshakeState
    {
        Idle,
        RecoveryRequired,
        TaskCreating,
        WaitingAgvAssignment,
        AgvArrivingAtDoor,
        WaitingPlcReady,
        Transferring,
        WaitingPlcCompleted,
        ResettingSuccess,
        ResettingPlcFailed,
        ErrorFaulted
    }

    public enum CreateTaskStatus
    {
        CreateTaskPending,
        CreateTaskAccepted,
        CreateTaskRejected,
        CreateTaskOutcomeUnknown
    }

    public enum TriggerStatus
    {
        NotTriggered,
        TriggerPending,
        TriggerSent,
        TriggerOutcomeUnknown,
        TriggerFailed
    }

    public enum IoDirection
    {
        PlcToSoftware,
        SoftwareToPlc
    }

    public enum IoDataType
    {
        Int16,
        Bool
    }

    public enum EventLogLevel
    {
        Info,
        Warning,
        Error,
        Fault
    }

    public enum CallbackListenerState
    {
        Stopped,
        Listening,
        BindFailed
    }

    public enum RunPointFieldMapping
    {
        Unverified = 0,
        PositionCodePath = 1,
        WbCode = 2
    }
}
