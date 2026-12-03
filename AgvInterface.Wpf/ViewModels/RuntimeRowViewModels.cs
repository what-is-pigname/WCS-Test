using System;
using System.Collections.Generic;
using System.Windows.Input;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Core.Services;

namespace AgvInterface.Wpf.ViewModels
{
    public sealed class PlcCardViewModel : ViewModelBase
    {
        private string _plcId;
        private string _plcName;
        private string _ipAddress;
        private int _port;
        private bool _isPortUnverified = true;
        private PlcConnectionState _connectionState;
        private bool _isPolling;
        private DateTime? _lastSuccessfulIoUtc;
        private string _lastErrorMessage;
        private long _lastPollDurationMs;
        private int _consecutiveErrors;
        private OperationMode _operationMode;
        private bool _isWriteLocked;

        private bool _simConnFailure;
        private bool _simTimeoutIo;
        private bool _simAmbiguousWrite;
        private string _simForceEndCodeHex = string.Empty;
        private int _simLatencyMs;

        public string PlcId
        {
            get { return _plcId; }
            set { SetProperty(ref _plcId, value); }
        }

        public string PlcName
        {
            get { return _plcName; }
            set { SetProperty(ref _plcName, value); }
        }

        public string IpAddress
        {
            get { return _ipAddress; }
            set
            {
                if (SetProperty(ref _ipAddress, value))
                {
                    OnPropertyChanged(nameof(EndpointDisplay));
                }
            }
        }

        public int Port
        {
            get { return _port; }
            set
            {
                if (SetProperty(ref _port, value))
                {
                    OnPropertyChanged(nameof(EndpointDisplay));
                }
            }
        }

        public bool IsPortUnverified
        {
            get { return _isPortUnverified; }
            set
            {
                if (SetProperty(ref _isPortUnverified, value))
                {
                    OnPropertyChanged(nameof(EndpointDisplay));
                }
            }
        }

        public string EndpointDisplay
        {
            get
            {
                string suffix = IsPortUnverified ? " [Unverified Port]" : string.Empty;
                return string.Format("{0}:{1}{2}", IpAddress, Port, suffix);
            }
        }

        public PlcConnectionState ConnectionState
        {
            get { return _connectionState; }
            set { SetProperty(ref _connectionState, value); }
        }

        public bool IsPolling
        {
            get { return _isPolling; }
            set
            {
                if (SetProperty(ref _isPolling, value))
                {
                    OnPropertyChanged(nameof(PollingDisplay));
                }
            }
        }

        public string PollingDisplay
        {
            get { return IsPolling ? "Polling (200 ms)" : "Idle"; }
        }

        public DateTime? LastSuccessfulIoUtc
        {
            get { return _lastSuccessfulIoUtc; }
            set
            {
                if (SetProperty(ref _lastSuccessfulIoUtc, value))
                {
                    OnPropertyChanged(nameof(LastSuccessfulIoLocalDisplay));
                }
            }
        }

        public string LastSuccessfulIoLocalDisplay
        {
            get
            {
                return LastSuccessfulIoUtc.HasValue
                    ? LastSuccessfulIoUtc.Value.ToLocalTime().ToString("HH:mm:ss.fff")
                    : "-";
            }
        }

        public string LastErrorMessage
        {
            get { return _lastErrorMessage; }
            set { SetProperty(ref _lastErrorMessage, value); }
        }

        public long LastPollDurationMs
        {
            get { return _lastPollDurationMs; }
            set { SetProperty(ref _lastPollDurationMs, value); }
        }

        public int ConsecutiveErrors
        {
            get { return _consecutiveErrors; }
            set { SetProperty(ref _consecutiveErrors, value); }
        }

        public OperationMode OperationMode
        {
            get { return _operationMode; }
            set { SetProperty(ref _operationMode, value); }
        }

        public bool IsWriteLocked
        {
            get { return _isWriteLocked; }
            set
            {
                if (SetProperty(ref _isWriteLocked, value))
                {
                    OnPropertyChanged(nameof(WriteLockDisplay));
                }
            }
        }

        public string WriteLockDisplay
        {
            get { return IsWriteLocked ? "LOCKED (Stage 3 Real Safety)" : "Allowed (Simulation)"; }
        }

        public bool SimConnFailure
        {
            get { return _simConnFailure; }
            set { SetProperty(ref _simConnFailure, value); }
        }

        public bool SimTimeoutIo
        {
            get { return _simTimeoutIo; }
            set { SetProperty(ref _simTimeoutIo, value); }
        }

        public bool SimAmbiguousWrite
        {
            get { return _simAmbiguousWrite; }
            set { SetProperty(ref _simAmbiguousWrite, value); }
        }

        public string SimForceEndCodeHex
        {
            get { return _simForceEndCodeHex; }
            set { SetProperty(ref _simForceEndCodeHex, value); }
        }

        public int SimLatencyMs
        {
            get { return _simLatencyMs; }
            set { SetProperty(ref _simLatencyMs, value); }
        }

        public void ApplyFrom(PlcRuntimeStatus status)
        {
            if (status == null)
            {
                return;
            }

            PlcId = status.PlcId;
            PlcName = status.PlcName;
            IpAddress = status.IpAddress;
            Port = status.Port;
            IsPortUnverified = status.IsPortUnverified;
            ConnectionState = status.ConnectionState;
            IsPolling = status.IsPolling;
            LastSuccessfulIoUtc = status.LastSuccessfulIoUtc;
            LastErrorMessage = status.LastErrorMessage ?? string.Empty;
            LastPollDurationMs = status.LastPollDurationMs;
            ConsecutiveErrors = status.ConsecutiveErrors;
            OperationMode = status.OperationMode;
            IsWriteLocked = status.IsWriteLocked;
        }
    }

    public sealed class StationRowViewModel : ViewModelBase
    {
        private string _plcId;
        private string _stationId;
        private string _stationName;
        private int _missionRequest;
        private int _readyTransfer;
        private int _missionCompleted;
        private int _agvTransfer;
        private int _missionFeedback;
        private bool _requiresRecovery;
        private DateTime? _lastUpdatedLocal;
        private HandshakeState _handshakeState = HandshakeState.Idle;
        private LifecycleSubStage _currentSubStage = LifecycleSubStage.Idle;
        private TriggerStatus _triggerStatus = TriggerStatus.NotTriggered;
        private CreateTaskStatus _createTaskStatus = CreateTaskStatus.CreateTaskPending;
        private string _activeTaskSessionId;
        private string _activeTaskNo;
        private string _activeRcsTaskId;
        private string _assignedAgvCode;
        private bool _faultLatched;
        private bool _hasArrivedCallback;
        private bool _hasTransferCallback;
        private bool _hasExitEvidence;
        private bool _hasRcsTaskCompleted;
        private bool _hasPendingManualCreate;
        private bool _isWaitingManualTrigger;
        private TransferOperationType? _pendingManualOperation;
        private bool _isDualPhase;
        private bool _isDropPhase;
        private string _pairedDropPlcId;
        private string _pairedDropStationId;
        private string _timeoutWarningTarget;
        private string _lastDetail = "Idle";

        public string PlcId
        {
            get { return _plcId; }
            set { SetProperty(ref _plcId, value); }
        }

        public string StationId
        {
            get { return _stationId; }
            set { SetProperty(ref _stationId, value); }
        }

        public string StationName
        {
            get { return _stationName; }
            set { SetProperty(ref _stationName, value); }
        }

        public int MissionRequest
        {
            get { return _missionRequest; }
            set
            {
                if (SetProperty(ref _missionRequest, value))
                    OnPropertyChanged(nameof(MissionRequestDisplay));
            }
        }

        public string MissionRequestDisplay
        {
            get
            {
                switch (_missionRequest)
                {
                    case 0: return string.Empty;
                    case 1: return "1: Pick";
                    case 2: return "2: Drop";
                    case 10: return "10: Error";
                    default: return _missionRequest.ToString();
                }
            }
        }

        public int ReadyTransfer
        {
            get { return _readyTransfer; }
            set
            {
                if (SetProperty(ref _readyTransfer, value))
                    OnPropertyChanged(nameof(ReadyTransferDisplay));
            }
        }

        public string ReadyTransferDisplay
        {
            get
            {
                switch (_readyTransfer)
                {
                    case 0: return string.Empty;
                    case 1: return "1: Allow Pick";
                    case 2: return "2: Allow Drop";
                    case 10: return "10: Error";
                    default: return _readyTransfer.ToString();
                }
            }
        }

        public int MissionCompleted
        {
            get { return _missionCompleted; }
            set
            {
                if (SetProperty(ref _missionCompleted, value))
                    OnPropertyChanged(nameof(MissionCompletedDisplay));
            }
        }

        public string MissionCompletedDisplay
        {
            get
            {
                switch (_missionCompleted)
                {
                    case 0: return string.Empty;
                    case 1: return "1: Fail";
                    case 2: return "2: Success";
                    default: return _missionCompleted.ToString();
                }
            }
        }

        public int AgvTransfer
        {
            get { return _agvTransfer; }
            set
            {
                if (SetProperty(ref _agvTransfer, value))
                    OnPropertyChanged(nameof(AgvTransferDisplay));
            }
        }

        public string AgvTransferDisplay
        {
            get
            {
                switch (_agvTransfer)
                {
                    case 0: return string.Empty;
                    case 1: return "1: Req Pick";
                    case 3: return "3: Pick Done";
                    case 4: return "4: Req Drop";
                    case 6: return "6: Drop Done";
                    default: return _agvTransfer.ToString();
                }
            }
        }

        public int MissionFeedback
        {
            get { return _missionFeedback; }
            set
            {
                if (SetProperty(ref _missionFeedback, value))
                    OnPropertyChanged(nameof(MissionFeedbackDisplay));
            }
        }

        public string MissionFeedbackDisplay
        {
            get
            {
                if (_missionFeedback == 0) return string.Empty;
                if (_missionFeedback == 10) return "10: Fault";
                if (_missionFeedback >= 1 && _missionFeedback <= 9) return _missionFeedback + ": AGV" + _missionFeedback;
                return _missionFeedback.ToString();
            }
        }

        public bool RequiresRecovery
        {
            get { return _requiresRecovery; }
            set
            {
                if (SetProperty(ref _requiresRecovery, value))
                {
                    OnPropertyChanged(nameof(Stage3HandshakeStatus));
                }
            }
        }

        public HandshakeState HandshakeState
        {
            get { return _handshakeState; }
            set
            {
                if (SetProperty(ref _handshakeState, value))
                {
                    OnPropertyChanged(nameof(Stage3HandshakeStatus));
                }
            }
        }

        public LifecycleSubStage CurrentSubStage
        {
            get { return _currentSubStage; }
            set
            {
                if (SetProperty(ref _currentSubStage, value))
                {
                    OnPropertyChanged(nameof(Stage3HandshakeStatus));
                }
            }
        }

        public TriggerStatus TriggerStatus
        {
            get { return _triggerStatus; }
            set { SetProperty(ref _triggerStatus, value); }
        }

        public CreateTaskStatus CreateTaskStatus
        {
            get { return _createTaskStatus; }
            set { SetProperty(ref _createTaskStatus, value); }
        }

        public string ActiveTaskSessionId
        {
            get { return _activeTaskSessionId; }
            set
            {
                if (SetProperty(ref _activeTaskSessionId, value))
                {
                    OnPropertyChanged(nameof(Stage3HandshakeStatus));
                }
            }
        }

        public string ActiveTaskNo
        {
            get { return _activeTaskNo; }
            set { SetProperty(ref _activeTaskNo, value); }
        }

        public string ActiveRcsTaskId
        {
            get { return _activeRcsTaskId; }
            set
            {
                if (SetProperty(ref _activeRcsTaskId, value))
                {
                    OnPropertyChanged(nameof(Stage3HandshakeStatus));
                }
            }
        }

        public string AssignedAgvCode
        {
            get { return _assignedAgvCode; }
            set { SetProperty(ref _assignedAgvCode, value); }
        }

        public bool FaultLatched
        {
            get { return _faultLatched; }
            set { SetProperty(ref _faultLatched, value); }
        }

        public bool HasArrivedCallback
        {
            get { return _hasArrivedCallback; }
            set { SetProperty(ref _hasArrivedCallback, value); }
        }

        public bool HasTransferCallback
        {
            get { return _hasTransferCallback; }
            set { SetProperty(ref _hasTransferCallback, value); }
        }

        public bool HasExitEvidence
        {
            get { return _hasExitEvidence; }
            set { SetProperty(ref _hasExitEvidence, value); }
        }

        public bool HasRcsTaskCompleted
        {
            get { return _hasRcsTaskCompleted; }
            set { SetProperty(ref _hasRcsTaskCompleted, value); }
        }

        public bool IsDualPhase
        {
            get { return _isDualPhase; }
            set { SetProperty(ref _isDualPhase, value); }
        }

        public bool IsDropPhase
        {
            get { return _isDropPhase; }
            set { SetProperty(ref _isDropPhase, value); }
        }

        public string PairedDropPlcId
        {
            get { return _pairedDropPlcId; }
            set { SetProperty(ref _pairedDropPlcId, value); }
        }

        public string PairedDropStationId
        {
            get { return _pairedDropStationId; }
            set { SetProperty(ref _pairedDropStationId, value); }
        }

        public string TimeoutWarningTarget
        {
            get { return _timeoutWarningTarget; }
            set
            {
                if (SetProperty(ref _timeoutWarningTarget, value))
                {
                    OnPropertyChanged(nameof(IsAgvTimeoutWarning));
                    OnPropertyChanged(nameof(IsPlcReadyTimeoutWarning));
                    OnPropertyChanged(nameof(IsPlcCompletedTimeoutWarning));
                }
            }
        }

        public bool IsAgvTimeoutWarning
        {
            get { return string.Equals(_timeoutWarningTarget, "AGV", StringComparison.Ordinal); }
        }

        public bool IsPlcReadyTimeoutWarning
        {
            get { return string.Equals(_timeoutWarningTarget, "PLC_READY", StringComparison.Ordinal); }
        }

        public bool IsPlcCompletedTimeoutWarning
        {
            get { return string.Equals(_timeoutWarningTarget, "PLC_COMPLETED", StringComparison.Ordinal); }
        }

        public bool HasPendingManualCreate
        {
            get { return _hasPendingManualCreate; }
            set { SetProperty(ref _hasPendingManualCreate, value); }
        }

        public bool IsWaitingManualTrigger
        {
            get { return _isWaitingManualTrigger; }
            set { SetProperty(ref _isWaitingManualTrigger, value); }
        }

        public TransferOperationType? PendingManualOperation
        {
            get { return _pendingManualOperation; }
            set { SetProperty(ref _pendingManualOperation, value); }
        }

        public string LastDetail
        {
            get { return _lastDetail; }
            set { SetProperty(ref _lastDetail, value); }
        }

        public string Stage3HandshakeStatus
        {
            get
            {
                if (RequiresRecovery && HandshakeState == HandshakeState.RecoveryRequired)
                {
                    return "RECOVERY_REQUIRED | RCS=" + (ActiveRcsTaskId ?? "-");
                }

                return string.Format("{0} ({1}) | RCS={2}", HandshakeState, CurrentSubStage, ActiveRcsTaskId ?? "-");
            }
        }

        public DateTime? LastUpdatedLocal
        {
            get { return _lastUpdatedLocal; }
            set
            {
                if (SetProperty(ref _lastUpdatedLocal, value))
                {
                    OnPropertyChanged(nameof(LastUpdatedDisplay));
                }
            }
        }

        public string LastUpdatedDisplay
        {
            get
            {
                return LastUpdatedLocal.HasValue
                    ? LastUpdatedLocal.Value.ToString("HH:mm:ss.fff")
                    : "-";
            }
        }

        public string DisplayKey
        {
            get { return PlcId + " / " + StationId; }
        }

        public void ApplyFrom(StationIoSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            PlcId = snapshot.PlcId;
            StationId = snapshot.StationId;
            StationName = snapshot.StationName;
            MissionRequest = snapshot.MissionRequest;
            ReadyTransfer = snapshot.ReadyTransfer;
            MissionCompleted = snapshot.MissionCompleted;
            AgvTransfer = snapshot.AgvTransfer;
            MissionFeedback = snapshot.MissionFeedback;
            RequiresRecovery = snapshot.RequiresRecovery;
            HandshakeState = snapshot.HandshakeState;
            ActiveTaskSessionId = snapshot.ActiveTaskSessionId;
            ActiveTaskNo = snapshot.ActiveTaskNo;
            ActiveRcsTaskId = snapshot.ActiveRcsTaskId;
            LastUpdatedLocal = snapshot.LastUpdatedLocal;
        }

        public void ApplyFrom(StationHandshakeStatus status)
        {
            if (status == null)
            {
                return;
            }

            HandshakeState = status.HandshakeState;
            CurrentSubStage = status.CurrentSubStage;
            TriggerStatus = status.TriggerStatus;
            CreateTaskStatus = status.CreateTaskStatus;
            ActiveTaskSessionId = status.ActiveTaskSessionId;
            ActiveTaskNo = status.ActiveTaskNo;
            ActiveRcsTaskId = status.ActiveRcsTaskId;
            AssignedAgvCode = status.AssignedAgvCode;
            FaultLatched = status.FaultLatched;
            HasArrivedCallback = status.HasArrivedCallback;
            HasTransferCallback = status.HasTransferCallback;
            HasExitEvidence = status.HasExitEvidence;
            HasRcsTaskCompleted = status.HasRcsTaskCompleted;
            HasPendingManualCreate = status.HasPendingManualCreate;
            IsWaitingManualTrigger = status.IsWaitingManualTrigger;
            PendingManualOperation = status.PendingManualOperation;
            IsDualPhase = status.IsDualPhase;
            IsDropPhase = status.IsDropPhase;
            PairedDropPlcId = status.PairedDropPlcId;
            PairedDropStationId = status.PairedDropStationId;
            TimeoutWarningTarget = status.TimeoutWarningTarget;
            LastDetail = status.LastDetail;
            LastUpdatedLocal = status.LastUpdatedLocal;
        }
    }

    public sealed class IoPointRowViewModel : ViewModelBase
    {
        private string _plcId;
        private string _stationId;
        private string _signalName;
        private string _address;
        private IoDataType _dataType;
        private IoDirection _direction;
        private string _currentValue = "-";
        private string _decodedMeaning = string.Empty;
        private string _valueContext = string.Empty;
        private DateTime? _lastChangedLocal;

        public string PlcId
        {
            get { return _plcId; }
            set { SetProperty(ref _plcId, value); }
        }

        public string StationId
        {
            get { return _stationId; }
            set { SetProperty(ref _stationId, value); }
        }

        public string SignalName
        {
            get { return _signalName; }
            set { SetProperty(ref _signalName, value); }
        }

        public string Address
        {
            get { return _address; }
            set { SetProperty(ref _address, value); }
        }

        public IoDataType DataType
        {
            get { return _dataType; }
            set { SetProperty(ref _dataType, value); }
        }

        public IoDirection Direction
        {
            get { return _direction; }
            set { SetProperty(ref _direction, value); }
        }

        public string CurrentValue
        {
            get { return _currentValue; }
            set { SetProperty(ref _currentValue, value); }
        }

        public string DecodedMeaning
        {
            get { return _decodedMeaning; }
            set { SetProperty(ref _decodedMeaning, value); }
        }

        public string ValueContext
        {
            get { return _valueContext; }
            set { SetProperty(ref _valueContext, value); }
        }

        public DateTime? LastChangedLocal
        {
            get { return _lastChangedLocal; }
            set
            {
                if (SetProperty(ref _lastChangedLocal, value))
                {
                    OnPropertyChanged(nameof(LastChangedDisplay));
                }
            }
        }

        public string LastChangedDisplay
        {
            get
            {
                return LastChangedLocal.HasValue
                    ? LastChangedLocal.Value.ToString("HH:mm:ss.fff")
                    : "-";
            }
        }

        public void ApplyFrom(IoPointLiveValue value)
        {
            if (value == null)
            {
                return;
            }

            PlcId = value.PlcId;
            StationId = value.StationId;
            SignalName = value.SignalName;
            Address = value.Address;
            DataType = value.DataType;
            Direction = value.Direction;
            CurrentValue = value.CurrentValue;
            DecodedMeaning = value.DecodedMeaning;
            ValueContext = value.ValueContext;
            LastChangedLocal = value.LastChangedLocal;
        }
    }

    public sealed class CycleStageBlockItem : ViewModelBase
    {
        private bool _isActive;
        private bool _isFault;
        private bool _isBlinking;

        public int StepIndex { get; set; }
        public string Title { get; set; }
        public ICommand ClickCommand { get; set; }

        public bool IsActive
        {
            get { return _isActive; }
            set { SetProperty(ref _isActive, value); }
        }

        public bool IsFault
        {
            get { return _isFault; }
            set { SetProperty(ref _isFault, value); }
        }

        public bool IsBlinking
        {
            get { return _isBlinking; }
            set { SetProperty(ref _isBlinking, value); }
        }
    }

    public sealed class StationCycleBlockViewModel : ViewModelBase
    {
        private string _headerText;
        private string _subHeaderText;
        private bool _showResetAction;
        private bool _isQueuedWaiting;
        private DateTime _lastActivityLocal;

        public string PlcId { get; set; }
        public string StationId { get; set; }
        public List<CycleStageBlockItem> Stages { get; private set; }
        public ICommand ResetCommand { get; private set; }

        public bool ShowResetAction
        {
            get { return _showResetAction; }
            set { SetProperty(ref _showResetAction, value); }
        }

        public bool IsQueuedWaiting
        {
            get { return _isQueuedWaiting; }
            set { SetProperty(ref _isQueuedWaiting, value); }
        }

        public string HeaderText
        {
            get { return _headerText; }
            set { SetProperty(ref _headerText, value); }
        }

        public string SubHeaderText
        {
            get { return _subHeaderText; }
            set { SetProperty(ref _subHeaderText, value); }
        }

        public DateTime LastActivityLocal
        {
            get { return _lastActivityLocal; }
            set { SetProperty(ref _lastActivityLocal, value); }
        }

        public StationCycleBlockViewModel(
            string plcId,
            string stationId,
            Action<string, string> onBlock1CreateClick = null,
            Action<string, string> onBlock4TriggerClick = null,
            Action<string, string> onResetClick = null)
        {
            PlcId = plcId;
            StationId = stationId;
            ResetCommand = onResetClick != null ? new RelayCommand(() => onResetClick(PlcId, StationId)) : null;
            Stages = new List<CycleStageBlockItem>
            {
                new CycleStageBlockItem
                {
                    StepIndex = 1,
                    Title = "1. Tạo Task",
                    ClickCommand = onBlock1CreateClick != null ? new RelayCommand(() => onBlock1CreateClick(PlcId, StationId)) : null
                },
                new CycleStageBlockItem { StepIndex = 2, Title = "2. Gán AGV" },
                new CycleStageBlockItem { StepIndex = 3, Title = "3. Đến Cửa" },
                new CycleStageBlockItem
                {
                    StepIndex = 4,
                    Title = "4. PLC Ready / Trigger",
                    ClickCommand = onBlock4TriggerClick != null ? new RelayCommand(() => onBlock4TriggerClick(PlcId, StationId)) : null
                },
                new CycleStageBlockItem { StepIndex = 5, Title = "5. Đang Thao Tác" },
                new CycleStageBlockItem { StepIndex = 6, Title = "6. AGV Rời Trạm" },
                new CycleStageBlockItem { StepIndex = 7, Title = "7. PLC Xác Nhận" }
            };
        }

        public void UpdateFrom(StationRowViewModel row)
        {
            if (row == null) return;

            LastActivityLocal = DateTime.Now;
            bool queued = row.HandshakeState == HandshakeState.Idle && !row.HasPendingManualCreate;
            IsQueuedWaiting = queued;

            string opLabel = row.MissionRequest == 1 ? "PICK" : (row.MissionRequest == 2 ? "DROP" : (row.AgvTransfer == 4 || row.AgvTransfer == 6 ? "DROP" : "TASK"));
            if (queued)
            {
                HeaderText = string.Format("{0} / {1}  [{2} - SẮP CHẠY]", PlcId, StationId, opLabel);
                SubHeaderText = string.IsNullOrWhiteSpace(row.LastDetail) ? "Đang chờ ghép cặp / chờ AGV..." : row.LastDetail;
            }
            else if (row.IsDualPhase && !row.IsDropPhase && !string.IsNullOrWhiteSpace(row.PairedDropStationId))
            {
                HeaderText = string.Format("{0} / {1} -> {2}  [PICK & DROP - PHA 1]", PlcId, StationId, row.PairedDropStationId);
                SubHeaderText = row.HasPendingManualCreate
                    ? "Chờ bấm khối [1. Tạo Task] để gửi lệnh tới RCS"
                    : string.Format("RCS: {0}  |  AGV: {1}  |  {2}",
                        string.IsNullOrWhiteSpace(row.ActiveRcsTaskId) ? "-" : row.ActiveRcsTaskId,
                        string.IsNullOrWhiteSpace(row.AssignedAgvCode) ? "-" : row.AssignedAgvCode,
                        row.HandshakeState);
            }
            else if (row.IsDualPhase && row.IsDropPhase)
            {
                HeaderText = string.Format("{0} / {1}  [PICK & DROP - PHA 2 (DROP)]", PlcId, StationId);
                SubHeaderText = string.Format("RCS: {0}  |  AGV: {1}  |  {2}",
                    string.IsNullOrWhiteSpace(row.ActiveRcsTaskId) ? "-" : row.ActiveRcsTaskId,
                    string.IsNullOrWhiteSpace(row.AssignedAgvCode) ? "-" : row.AssignedAgvCode,
                    row.HandshakeState);
            }
            else
            {
                HeaderText = string.Format("{0} / {1}  [{2}]", PlcId, StationId, opLabel);
                SubHeaderText = row.HasPendingManualCreate
                    ? "Chờ bấm khối [1. Tạo Task] để gửi lệnh tới RCS"
                    : string.Format("RCS: {0}  |  AGV: {1}  |  {2}",
                        string.IsNullOrWhiteSpace(row.ActiveRcsTaskId) ? "-" : row.ActiveRcsTaskId,
                        string.IsNullOrWhiteSpace(row.AssignedAgvCode) ? "-" : row.AssignedAgvCode,
                        row.HandshakeState);
            }

            int activeStep = queued ? 0 : (row.HasPendingManualCreate ? 1 : ResolveActiveStep(row));
            bool isFault = row.HandshakeState == HandshakeState.ErrorFaulted || row.HandshakeState == HandshakeState.RecoveryRequired;
            ShowResetAction = isFault;

            foreach (var st in Stages)
            {
                if (st.StepIndex == 4)
                {
                    st.Title = row.IsDualPhase
                        ? (row.IsDropPhase ? "4. Drop: Trigger #2" : "4. Pick: Trigger #1")
                        : "4. PLC Ready / Trigger";
                }
                else if (st.StepIndex == 5)
                {
                    st.Title = row.IsDualPhase
                        ? (row.IsDropPhase ? "5. Đang Thả Hàng" : "5. Sang Drop (tranfer)")
                        : "5. Đang Thao Tác";
                }
                st.IsActive = !isFault && st.StepIndex == activeStep;
                st.IsFault = isFault && st.StepIndex == activeStep;
                st.IsBlinking = (st.StepIndex == 1 && row.HasPendingManualCreate) ||
                                (st.StepIndex == 4 && row.IsWaitingManualTrigger);
            }
        }

        private static int ResolveActiveStep(StationRowViewModel row)
        {
            switch (row.HandshakeState)
            {
                case HandshakeState.TaskCreating:
                    return 1;
                case HandshakeState.WaitingAgvAssignment:
                    return 2;
                case HandshakeState.AgvArrivingAtDoor:
                    return 3;
                case HandshakeState.WaitingPlcReady:
                    return 4;
                case HandshakeState.Transferring:
                    return row.HasExitEvidence ? 6 : 5;
                case HandshakeState.WaitingPlcCompleted:
                case HandshakeState.ResettingSuccess:
                case HandshakeState.ResettingPlcFailed:
                    return 7;
                case HandshakeState.ErrorFaulted:
                case HandshakeState.RecoveryRequired:
                    return row.HasExitEvidence ? 6 : (row.TriggerStatus == TriggerStatus.TriggerSent ? 5 : (row.AssignedAgvCode != null ? 3 : 1));
                default:
                    return 0;
            }
        }
    }
}
