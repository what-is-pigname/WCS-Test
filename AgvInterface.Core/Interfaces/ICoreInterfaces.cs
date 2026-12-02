using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Interfaces
{
    public interface IPlcClient : IDisposable
    {
        string PlcId { get; }
        PlcConnectionState ConnectionState { get; }
        bool IsTcpConnected { get; }
        bool IsCommunicationHealthy { get; }
        DateTime? LastSuccessfulIoUtc { get; }
        string LastErrorMessage { get; }

        event Action<string, PlcConnectionState, string> ConnectionStateChanged;

        Task ConnectAsync(CancellationToken ct = default(CancellationToken));
        Task DisconnectAsync();
        Task<PlcWordReadResult> ReadWordsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken));
        Task<PlcBitReadResult> ReadBitsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken));
        Task<PlcWriteResult> WriteWordAsync(string deviceType, int address, int value, CancellationToken ct = default(CancellationToken));
        Task<PlcWriteResult> WriteWordsAsync(string deviceType, int startAddress, int[] values, CancellationToken ct = default(CancellationToken));
    }

    public interface IRcsClient : IDisposable
    {
        bool IsConnected { get; }

        Task<bool> CheckHealthAsync(CancellationToken ct = default(CancellationToken));
        Task<RcsCreateTaskResult> CreateTaskAsync(RcsCreateTaskCommand command, CancellationToken ct = default(CancellationToken));
        Task<RcsTaskStatusResult> QueryTaskStatusAsync(string taskCode, CancellationToken ct = default(CancellationToken));
        Task<IReadOnlyList<RcsTaskStatusResult>> QueryTasksByAgvAsync(string agvCode, CancellationToken ct = default(CancellationToken));
        Task<IReadOnlyList<RcsAgvSnapshot>> QueryAgvStatusAsync(string mapCodeOrShortName = null, CancellationToken ct = default(CancellationToken));
        Task<RcsCommandResult> ContinueTaskAsync(string taskCode, string reqCode = null, CancellationToken ct = default(CancellationToken));
        Task<RcsCommandResult> CancelTaskAsync(string taskCode, string forceCancel = "0", CancellationToken ct = default(CancellationToken));
    }

    public interface IRcsCallbackListener : IDisposable
    {
        CallbackListenerState State { get; }
        string ListeningUrl { get; }
        string LastError { get; }

        event Action<RcsTaskCallbackEvent> TaskCallbackReceived;
        event Action<CallbackListenerState, string> StateChanged;

        void Start(CallbackListenerConfig config);
        void Stop();
    }

    public interface ITaskSessionRegistry
    {
        TaskSession CreateSession(string plcId, string stationId, string taskNo, TransferOperationType operationType, string runPoint, string reqCode);
        bool TryAttachRcsTaskId(string taskSessionId, string rcsTaskId);
        TaskSession GetBySessionId(string taskSessionId);
        TaskSession GetByRcsTaskId(string rcsTaskId);
        TaskSession GetActiveByStation(string plcId, string stationId);
        IReadOnlyList<TaskSession> GetUnfinishedSessions();
        IReadOnlyList<TaskSession> GetByTaskNo(string taskNo);
        void UpdateSession(string taskSessionId, Action<TaskSession> mutator);
        void CloseSession(string taskSessionId);
    }

    public interface IConfigurationProvider
    {
        PlcIoConfiguration LoadPlcIoConfig(string filePath);
        void EnsureSamplePlcIoConfig(string filePath);
        RcsTaskConfig LoadRcsTaskConfig(string filePath);
        void SaveRcsTaskConfig(string filePath, RcsTaskConfig config);
    }

    public interface IEventLogger : IDisposable
    {
        event Action<LogEvent> EventLogged;
        void Log(LogEvent logEvent);
        void Flush();
    }

    /// <summary>
    /// Separate evidence source verifying that an AGV has physically exited the station zone
    /// before software writes AGV_Transfer = 3 (Pick) or 6 (Drop).
    /// Must NOT treat taskStatus=9 or callback method="release" alone as exit evidence.
    /// </summary>
    public interface IAgvExitEvidenceProvider
    {
        bool HasVerifiedAgvExitedStation(string rcsTaskId, string plcId, string stationId);
    }
}
