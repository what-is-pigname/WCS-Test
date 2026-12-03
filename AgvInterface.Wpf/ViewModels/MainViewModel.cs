using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;
using AgvInterface.Core.Services;
using AgvInterface.Infrastructure.Adapters;
using AgvInterface.Infrastructure.Callbacks;
using AgvInterface.Infrastructure.Configuration;
using AgvInterface.Infrastructure.Logging;
using AgvInterface.Infrastructure.Persistence;
using AgvInterface.Infrastructure.Simulation;

namespace AgvInterface.Wpf.ViewModels
{
    public sealed class MainViewModel : ViewModelBase, IDisposable
    {
        private const int MaxUiLogEntries = 800;
        private const int MaxDashboardLogEntries = 20;

        private readonly string _baseDataDir;
        private readonly Action<Action> _dispatchToUi;
        private readonly ExcelIoConfigProvider _excelProvider = new ExcelIoConfigProvider();
        private readonly JsonRcsTaskConfigProvider _rcsConfigProvider = new JsonRcsTaskConfigProvider();
        private readonly AsyncRollingFileEventLogger _logger;
        private readonly SqliteTaskSessionRepository _sessionRepo;

        private readonly Dictionary<string, IPlcClient> _activeClients = new Dictionary<string, IPlcClient>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SimulatedPlcClient> _simClients = new Dictionary<string, SimulatedPlcClient>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _startupClearedPlcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _collectionLock = new object();

        private PlcIoConfiguration _ioConfig;
        private RcsTaskConfig _rcsConfig;
        private StationMonitorService _monitorService;
        private IRcsClient _rcsClient;
        private SimulatedRcsClient _simRcsClient;
        private IAgvExitEvidenceProvider _exitEvidenceProvider;
        private RcsLanCallbackListener _callbackListener;
        private TaskSessionManager _sessionManager;
        private TriggerManager _triggerManager;
        private HandshakeCoordinator _handshakeCoordinator;
        private bool _disposed;
        private bool _isSwitchingMode;

        private string _rcsStatusDisplay = "[SIMULATED RCS] Ready";
        private CallbackListenerState _callbackState = CallbackListenerState.Stopped;
        private string _callbackListeningUrl = "-";
        private bool _isHandshakeRunning;
        private SimulatedRcsTaskRecord _selectedSimRcsTask;

        private bool _simRcsDisconnected;
        private bool _simRcsCreateTimeout;
        private bool _simRcsGhostCreate;
        private bool _simRcsRejectNextCreate;
        private bool _simRcsContinueTimeout;
        private bool _simRcsGhostContinue;
        private bool _simRcsRejectNextContinue;

        // Phase 5: 6 Granular Real Mode Permissions (default false on startup/mode switch)
        private bool _allowRealPlcRead;
        private bool _allowRealPlcWrite;
        private bool _allowRealRcsQuery;
        private bool _allowRealRcsCreateTask;
        private bool _allowRealRcsContinueTask;
        private bool _allowRealRcsCancelTask;

        // Gate 5.4 Controlled Real RCS Task Test fields
        private string _realTestTaskTemplate = "Q1PICKcopy";
        private string _realTestRunPoint = string.Empty;
        private string _realTestAgvCode = "34296";
        private string _realTestRackCode = string.Empty;
        private string _realLastRcsTaskId = string.Empty;
        private string _realRcsQueryOutput = string.Empty;
        private int _agvCountOnMap;
        private bool _realRcsConnected;

        // Interactive Manual Create Task Prompt (from clicking Block 1 on Dashboard)
        private bool _isManualTaskPromptVisible;
        private string _promptPlcId;
        private string _promptStationId;
        private TransferOperationType _promptOperationType = TransferOperationType.Pick;
        private string _promptTaskTemplate = "Q1PICKcopy";
        private string _promptPositionCodePath = string.Empty;
        private string _promptSelectedDropStationKey = "(Không ghép)";
        private string _promptAgvCode = "34296";
        private string _promptRackCode = "100011";

        private OperationMode _selectedOperationMode = OperationMode.Simulation;
        private TriggerMode _selectedTriggerMode = TriggerMode.Manual;
        private string _statusMessage = "Initialized in Simulation Mode (Stage 3 MVP).";
        private string _configStatusMessage = "Configuration loaded.";
        private string _diagnosticsStatusMessage = "Ready.";

        private PlcCardViewModel _selectedPlcCard;
        private StationRowViewModel _selectedStation;

        // IO filter fields
        private string _ioFilterPlcId = "ALL";
        private string _ioFilterStationId = "ALL";
        private string _ioFilterDirection = "ALL";
        private string _ioSearchText = string.Empty;

        // Log filter fields
        private string _logFilterLevel = "ALL";
        private string _logFilterPlcId = "ALL";
        private string _logSearchText = string.Empty;

        // Manual Read/Write fields
        private string _manualPlcId = "EF-G";
        private string _manualDeviceType = "D";
        private int _manualStartAddress = 1500;
        private int _manualReadCount = 5;
        private string _manualReadOutput = string.Empty;
        private int _manualWriteAddress = 1500;
        private int _manualWriteValue = 1;
        private string _manualWriteOutput = string.Empty;

        // RCS Task Config editable fields
        private string _rcsHost;
        private int _rcsPort;
        private string _rcsClientCode;
        private string _rcsTokenCode;
        private int _rcsTimeoutMs;
        private string _rcsMapCode;
        private string _rcsMapShortName;
        private string _callbackBindLanIp;
        private int _callbackPort;
        private string _callbackPath;
        private bool _callbackEnabled;
        private string _sharedTaskTemplate;
        private string _pickTaskNo;
        private string _pickAgvCode;
        private string _pickRackCode;
        private string _dropTaskNo;
        private string _dropAgvCode;
        private string _dropRackCode;

        // Diagnostics properties
        private string _sqliteJournalMode = "-";
        private string _sqliteIntegrityStatus = "-";
        private int _unfinishedSessionCount;
        private int _totalRecentSessionCount;
        private string _lastBackupPath = "-";

        public MainViewModel()
            : this(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RuntimeData"), null)
        {
        }

        public MainViewModel(string baseDataDir, Action<Action> dispatchToUi)
        {
            if (string.IsNullOrWhiteSpace(baseDataDir))
            {
                throw new ArgumentException("Base data directory is required.", nameof(baseDataDir));
            }

            _baseDataDir = Path.GetFullPath(baseDataDir);
            _dispatchToUi = dispatchToUi ?? CreateDefaultDispatcher();

            string configDir = Path.Combine(_baseDataDir, "Config");
            string dataDir = Path.Combine(_baseDataDir, "Data");
            LogDirectory = Path.Combine(_baseDataDir, "Logs");

            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(LogDirectory);

            ExcelConfigPath = Path.Combine(configDir, "PlcIoConfig.xlsx");
            RcsConfigPath = Path.Combine(configDir, "RcsTaskConfig.json");
            DatabasePath = Path.Combine(dataDir, "agv_interface.db");

            _excelProvider.EnsureSamplePlcIoConfig(ExcelConfigPath);
            _rcsConfigProvider.EnsureDefaultConfig(RcsConfigPath);

            _logger = new AsyncRollingFileEventLogger(LogDirectory, "agv_interface");
            _logger.EventLogged += OnLoggerEventLogged;

            _sessionRepo = new SqliteTaskSessionRepository(DatabasePath);

            PlcCards = new ObservableCollection<PlcCardViewModel>();
            Stations = new ObservableCollection<StationRowViewModel>();
            IoPoints = new ObservableCollection<IoPointRowViewModel>();
            EventLogs = new ObservableCollection<LogEvent>();
            RecentDashboardLogs = new ObservableCollection<LogEvent>();
            UnfinishedSessions = new ObservableCollection<TaskSession>();
            StationRunPoints = new ObservableCollection<StationRunPointConfig>();
            SimRcsTasks = new ObservableCollection<SimulatedRcsTaskRecord>();
            ActiveCycleBlocks = new ObservableCollection<StationCycleBlockViewModel>();

            BindingOperations.EnableCollectionSynchronization(PlcCards, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(Stations, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(IoPoints, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(EventLogs, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(RecentDashboardLogs, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(UnfinishedSessions, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(StationRunPoints, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(SimRcsTasks, _collectionLock);
            BindingOperations.EnableCollectionSynchronization(ActiveCycleBlocks, _collectionLock);

            IoPointsView = CollectionViewSource.GetDefaultView(IoPoints);
            IoPointsView.Filter = FilterIoPoint;

            EventLogsView = CollectionViewSource.GetDefaultView(EventLogs);
            EventLogsView.Filter = FilterEventLog;

            InitializeCommands();
            LoadAllConfiguration(initialBoot: true);
            RebuildMonitorService(OperationMode.Simulation);
            RefreshDiagnostics();
        }

        private static Action<Action> CreateDefaultDispatcher()
        {
            return action =>
            {
                if (action == null)
                {
                    return;
                }

                var app = Application.Current;
                if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            };
        }

        public string ExcelConfigPath { get; private set; }
        public string RcsConfigPath { get; private set; }
        public string DatabasePath { get; private set; }
        public string LogDirectory { get; private set; }

        public ObservableCollection<PlcCardViewModel> PlcCards { get; private set; }
        public ObservableCollection<StationRowViewModel> Stations { get; private set; }
        public ObservableCollection<IoPointRowViewModel> IoPoints { get; private set; }
        public ICollectionView IoPointsView { get; private set; }
        public ObservableCollection<LogEvent> EventLogs { get; private set; }
        public ICollectionView EventLogsView { get; private set; }
        public ObservableCollection<LogEvent> RecentDashboardLogs { get; private set; }
        public ObservableCollection<TaskSession> UnfinishedSessions { get; private set; }
        public ObservableCollection<StationRunPointConfig> StationRunPoints { get; private set; }
        public ObservableCollection<SimulatedRcsTaskRecord> SimRcsTasks { get; private set; }
        public ObservableCollection<StationCycleBlockViewModel> ActiveCycleBlocks { get; private set; }

        public string PlcConnectedSummary
        {
            get
            {
                int total = PlcCards != null ? PlcCards.Count : 0;
                int connected = PlcCards != null ? PlcCards.Count(c => c.ConnectionState == PlcConnectionState.Connected) : 0;
                return string.Format("PLC: {0}/{1}", connected, total);
            }
        }

        public bool IsAnyPlcConnected
        {
            get { return PlcCards != null && PlcCards.Any(c => c.ConnectionState == PlcConnectionState.Connected); }
        }

        public bool IsAllPlcConnected
        {
            get
            {
                return PlcCards != null &&
                       PlcCards.Count > 0 &&
                       PlcCards.All(c => c.ConnectionState == PlcConnectionState.Connected);
            }
        }

        public string RcsHeaderSummary
        {
            get
            {
                if (IsSimulationMode) return "RCS: SIM";
                return _realRcsConnected ? "RCS: Connected" : "RCS: Disconnected";
            }
        }

        public bool IsRcsHeaderConnected
        {
            get { return IsSimulationMode || _realRcsConnected; }
        }

        public string AgvCountSummary
        {
            get { return "AGV: " + _agvCountOnMap; }
        }

        public string CallbackHeaderSummary
        {
            get { return CallbackState == CallbackListenerState.Listening ? "Callback: ON" : "Callback: OFF"; }
        }

        public bool IsCallbackOn
        {
            get { return CallbackState == CallbackListenerState.Listening; }
        }

        public SimulatedRcsTaskRecord SelectedSimRcsTask
        {
            get { return _selectedSimRcsTask; }
            set { SetProperty(ref _selectedSimRcsTask, value); }
        }

        public string RcsStatusDisplay
        {
            get { return _rcsStatusDisplay; }
            set { SetProperty(ref _rcsStatusDisplay, value); }
        }

        public CallbackListenerState CallbackState
        {
            get { return _callbackState; }
            set { SetProperty(ref _callbackState, value); }
        }

        public string CallbackListeningUrl
        {
            get { return _callbackListeningUrl; }
            set { SetProperty(ref _callbackListeningUrl, value); }
        }

        public bool IsHandshakeRunning
        {
            get { return _isHandshakeRunning; }
            set
            {
                if (SetProperty(ref _isHandshakeRunning, value))
                    RaiseHeaderSummaryChanged();
            }
        }

        public bool SimRcsDisconnected { get { return _simRcsDisconnected; } set { SetProperty(ref _simRcsDisconnected, value); } }
        public bool SimRcsCreateTimeout { get { return _simRcsCreateTimeout; } set { SetProperty(ref _simRcsCreateTimeout, value); } }
        public bool SimRcsGhostCreate { get { return _simRcsGhostCreate; } set { SetProperty(ref _simRcsGhostCreate, value); } }
        public bool SimRcsRejectNextCreate { get { return _simRcsRejectNextCreate; } set { SetProperty(ref _simRcsRejectNextCreate, value); } }
        public bool SimRcsContinueTimeout { get { return _simRcsContinueTimeout; } set { SetProperty(ref _simRcsContinueTimeout, value); } }
        public bool SimRcsGhostContinue { get { return _simRcsGhostContinue; } set { SetProperty(ref _simRcsGhostContinue, value); } }
        public bool SimRcsRejectNextContinue { get { return _simRcsRejectNextContinue; } set { SetProperty(ref _simRcsRejectNextContinue, value); } }

        public bool AllowRealPlcRead { get { return _allowRealPlcRead; } set { if (SetProperty(ref _allowRealPlcRead, value)) OnPropertyChanged(nameof(ModeSafetyBanner)); } }
        public bool AllowRealPlcWrite
        {
            get { return _allowRealPlcWrite; }
            set
            {
                if (SetProperty(ref _allowRealPlcWrite, value))
                {
                    OnPropertyChanged(nameof(IsRealWriteLocked));
                    OnPropertyChanged(nameof(CanWriteManualWord));
                    OnPropertyChanged(nameof(ModeSafetyBanner));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }
        public bool AllowRealRcsQuery { get { return _allowRealRcsQuery; } set { if (SetProperty(ref _allowRealRcsQuery, value)) OnPropertyChanged(nameof(ModeSafetyBanner)); } }
        public bool AllowRealRcsCreateTask { get { return _allowRealRcsCreateTask; } set { if (SetProperty(ref _allowRealRcsCreateTask, value)) OnPropertyChanged(nameof(ModeSafetyBanner)); } }
        public bool AllowRealRcsContinueTask { get { return _allowRealRcsContinueTask; } set { if (SetProperty(ref _allowRealRcsContinueTask, value)) OnPropertyChanged(nameof(ModeSafetyBanner)); } }
        public bool AllowRealRcsCancelTask { get { return _allowRealRcsCancelTask; } set { if (SetProperty(ref _allowRealRcsCancelTask, value)) OnPropertyChanged(nameof(ModeSafetyBanner)); } }

        public string RealTestTaskTemplate { get { return _realTestTaskTemplate; } set { SetProperty(ref _realTestTaskTemplate, value); } }
        public string RealTestRunPoint { get { return _realTestRunPoint; } set { SetProperty(ref _realTestRunPoint, value); } }
        public string RealTestAgvCode { get { return _realTestAgvCode; } set { SetProperty(ref _realTestAgvCode, value); } }
        public string RealTestRackCode { get { return _realTestRackCode; } set { SetProperty(ref _realTestRackCode, value); } }
        public string RealLastRcsTaskId { get { return _realLastRcsTaskId; } set { SetProperty(ref _realLastRcsTaskId, value); } }
        public string RealRcsQueryOutput { get { return _realRcsQueryOutput; } set { SetProperty(ref _realRcsQueryOutput, value); } }

        public bool IsManualTaskPromptVisible { get { return _isManualTaskPromptVisible; } set { SetProperty(ref _isManualTaskPromptVisible, value); } }
        public string PromptStationHeader { get { return string.Format("{0} / {1} ({2})", _promptPlcId, _promptStationId, _promptOperationType); } }
        public string PromptTaskTemplate { get { return _promptTaskTemplate; } set { SetProperty(ref _promptTaskTemplate, value); } }
        public string PromptPositionCodePath { get { return _promptPositionCodePath; } set { SetProperty(ref _promptPositionCodePath, value); } }
        public string PromptSelectedDropStationKey { get { return _promptSelectedDropStationKey; } set { SetProperty(ref _promptSelectedDropStationKey, value); } }
        public List<string> PromptDropStationOptions
        {
            get
            {
                var list = new List<string> { "(Không ghép)" };
                if (_ioConfig != null && _ioConfig.Stations != null)
                {
                    foreach (var st in _ioConfig.Stations.Where(s => s.Enable).OrderBy(s => s.SortOrder))
                    {
                        if (string.Equals(st.PlcId, _promptPlcId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(st.StationId, _promptStationId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        list.Add(st.PlcId + " / " + st.StationId);
                    }
                }
                return list;
            }
        }
        public string PromptAgvCode { get { return _promptAgvCode; } set { SetProperty(ref _promptAgvCode, value); } }
        public string PromptRackCode { get { return _promptRackCode; } set { SetProperty(ref _promptRackCode, value); } }

        public ICommand ConfirmManualPromptCommand { get; private set; }
        public ICommand CancelManualPromptCommand { get; private set; }

        public Array OperationModes { get { return Enum.GetValues(typeof(OperationMode)); } }
        public Array TriggerModes { get { return Enum.GetValues(typeof(TriggerMode)); } }
        public string[] FilterPlcOptions
        {
            get
            {
                var items = new List<string> { "ALL" };
                if (_ioConfig != null && _ioConfig.Plcs != null)
                {
                    items.AddRange(_ioConfig.Plcs.Select(p => p.PlcId));
                }
                return items.ToArray();
            }
        }

        public string[] FilterStationOptions
        {
            get
            {
                var items = new List<string> { "ALL" };
                if (_ioConfig != null && _ioConfig.Stations != null)
                {
                    items.AddRange(_ioConfig.Stations.Select(s => s.StationId));
                }
                return items.ToArray();
            }
        }

        public string[] FilterDirectionOptions { get { return new[] { "ALL", "PlcToSoftware", "SoftwareToPlc" }; } }
        public string[] FilterLogLevelOptions { get { return new[] { "ALL", "Info", "Warning", "Error", "Fault" }; } }
        public string[] ManualPlcOptions
        {
            get
            {
                return _ioConfig != null && _ioConfig.Plcs != null
                    ? _ioConfig.Plcs.Select(p => p.PlcId).ToArray()
                    : new[] { "EF-G", "A2" };
            }
        }
        public string[] ManualDeviceTypes { get { return new[] { "D", "W", "M" }; } }

        public OperationMode SelectedOperationMode
        {
            get { return _selectedOperationMode; }
            set
            {
                if (_selectedOperationMode == value || _isSwitchingMode)
                {
                    return;
                }

                var _ = SwitchOperationModeAsync(value);
            }
        }

        public TriggerMode SelectedTriggerMode
        {
            get { return _selectedTriggerMode; }
            set
            {
                if (SetProperty(ref _selectedTriggerMode, value))
                {
                    if (_handshakeCoordinator != null)
                    {
                        _handshakeCoordinator.TriggerMode = value;
                    }

                    RaiseHeaderSummaryChanged();
                    _logger.Log(new LogEvent
                    {
                        Level = EventLogLevel.Info,
                        OperationMode = _selectedOperationMode,
                        TriggerMode = _selectedTriggerMode,
                        EventType = "TRIGGER_MODE_CHANGED",
                        Result = _selectedTriggerMode.ToString(),
                        Description = "Trigger mode updated to " + _selectedTriggerMode + "."
                    });
                }
            }
        }

        public bool IsSimulationMode { get { return _selectedOperationMode == OperationMode.Simulation; } }
        private string _bindPodCode = string.Empty;
        private string _bindPositionCode = string.Empty;
        private string _bindRackOutput = string.Empty;

        public string BindPodCode
        {
            get { return _bindPodCode; }
            set { SetProperty(ref _bindPodCode, value); }
        }

        public string BindPositionCode
        {
            get { return _bindPositionCode; }
            set { SetProperty(ref _bindPositionCode, value); }
        }

        public string BindRackOutput
        {
            get { return _bindRackOutput; }
            set { SetProperty(ref _bindRackOutput, value); }
        }

        public bool IsRealMode { get { return _selectedOperationMode == OperationMode.Real; } }
        public bool IsRealWriteLocked { get { return _monitorService == null || !_monitorService.IsWriteAllowed; } }
        public bool CanWriteManualWord { get { return !IsRealWriteLocked; } }

        public string ModeSafetyBanner
        {
            get
            {
                if (!IsRealMode)
                {
                    return "[SIM] Chế độ mô phỏng — Không tác động phần cứng thật";
                }

                var unlocked = new System.Collections.Generic.List<string>();
                if (AllowRealPlcRead) unlocked.Add("PLC Read");
                if (AllowRealPlcWrite) unlocked.Add("PLC Write");
                if (AllowRealRcsQuery) unlocked.Add("RCS Query");
                if (AllowRealRcsCreateTask) unlocked.Add("Create Task");
                if (AllowRealRcsContinueTask) unlocked.Add("Continue Task");
                if (AllowRealRcsCancelTask) unlocked.Add("Cancel Task");

                if (unlocked.Count == 0)
                {
                    return "[REAL] Đã khóa toàn bộ quyền Real (0/6)";
                }

                return string.Format("[REAL] Quyền đang mở ({0}/6): {1}", unlocked.Count, string.Join(" | ", unlocked));
            }
        }

        public bool IsAutoReady
        {
            get
            {
                return IsAllPlcConnected &&
                       IsRcsHeaderConnected &&
                       IsCallbackOn &&
                       SelectedTriggerMode == TriggerMode.Auto &&
                       IsHandshakeRunning;
            }
        }

        public string AutoReadinessSummary
        {
            get
            {
                if (IsAutoReady)
                {
                    return "Auto Ready: ĐỦ ĐIỀU KIỆN";
                }

                var missing = new System.Collections.Generic.List<string>();
                if (!IsAllPlcConnected) missing.Add(PlcConnectedSummary);
                if (!IsRcsHeaderConnected) missing.Add("RCS");
                if (!IsCallbackOn) missing.Add("Callback");
                if (SelectedTriggerMode != TriggerMode.Auto) missing.Add("Trigger=Manual");
                if (!IsHandshakeRunning) missing.Add("Handshake=IDLE");
                return "Auto Ready: CHƯA ĐỦ (" + string.Join(", ", missing) + ")";
            }
        }

        public string TriggerModeNotice
        {
            get { return AutoReadinessSummary; }
        }

        public string StatusMessage
        {
            get { return _statusMessage; }
            set { SetProperty(ref _statusMessage, value); }
        }

        public string ConfigStatusMessage
        {
            get { return _configStatusMessage; }
            set { SetProperty(ref _configStatusMessage, value); }
        }

        public string DiagnosticsStatusMessage
        {
            get { return _diagnosticsStatusMessage; }
            set { SetProperty(ref _diagnosticsStatusMessage, value); }
        }

        public PlcCardViewModel SelectedPlcCard
        {
            get { return _selectedPlcCard; }
            set { SetProperty(ref _selectedPlcCard, value); }
        }

        public StationRowViewModel SelectedStation
        {
            get { return _selectedStation; }
            set { SetProperty(ref _selectedStation, value); }
        }

        public string IoFilterPlcId
        {
            get { return _ioFilterPlcId; }
            set
            {
                if (SetProperty(ref _ioFilterPlcId, value))
                {
                    IoPointsView.Refresh();
                }
            }
        }

        public string IoFilterStationId
        {
            get { return _ioFilterStationId; }
            set
            {
                if (SetProperty(ref _ioFilterStationId, value))
                {
                    IoPointsView.Refresh();
                }
            }
        }

        public string IoFilterDirection
        {
            get { return _ioFilterDirection; }
            set
            {
                if (SetProperty(ref _ioFilterDirection, value))
                {
                    IoPointsView.Refresh();
                }
            }
        }

        public string IoSearchText
        {
            get { return _ioSearchText; }
            set
            {
                if (SetProperty(ref _ioSearchText, value))
                {
                    IoPointsView.Refresh();
                }
            }
        }

        public string LogFilterLevel
        {
            get { return _logFilterLevel; }
            set
            {
                if (SetProperty(ref _logFilterLevel, value))
                {
                    EventLogsView.Refresh();
                }
            }
        }

        public string LogFilterPlcId
        {
            get { return _logFilterPlcId; }
            set
            {
                if (SetProperty(ref _logFilterPlcId, value))
                {
                    EventLogsView.Refresh();
                }
            }
        }

        public string LogSearchText
        {
            get { return _logSearchText; }
            set
            {
                if (SetProperty(ref _logSearchText, value))
                {
                    EventLogsView.Refresh();
                }
            }
        }

        public string ManualPlcId
        {
            get { return _manualPlcId; }
            set { SetProperty(ref _manualPlcId, value); }
        }

        public string ManualDeviceType
        {
            get { return _manualDeviceType; }
            set { SetProperty(ref _manualDeviceType, value); }
        }

        public int ManualStartAddress
        {
            get { return _manualStartAddress; }
            set { SetProperty(ref _manualStartAddress, value); }
        }

        public int ManualReadCount
        {
            get { return _manualReadCount; }
            set { SetProperty(ref _manualReadCount, value); }
        }

        public string ManualReadOutput
        {
            get { return _manualReadOutput; }
            set { SetProperty(ref _manualReadOutput, value); }
        }

        public int ManualWriteAddress
        {
            get { return _manualWriteAddress; }
            set { SetProperty(ref _manualWriteAddress, value); }
        }

        public int ManualWriteValue
        {
            get { return _manualWriteValue; }
            set { SetProperty(ref _manualWriteValue, value); }
        }

        public string ManualWriteOutput
        {
            get { return _manualWriteOutput; }
            set { SetProperty(ref _manualWriteOutput, value); }
        }

        public string RcsHost
        {
            get { return _rcsHost; }
            set
            {
                if (SetProperty(ref _rcsHost, value))
                    OnPropertyChanged(nameof(RcsEndpointUrl));
            }
        }

        public int RcsPort
        {
            get { return _rcsPort; }
            set
            {
                if (SetProperty(ref _rcsPort, value))
                    OnPropertyChanged(nameof(RcsEndpointUrl));
            }
        }

        public string RcsEndpointUrl
        {
            get
            {
                return IsSimulationMode
                    ? "Simulation (Virtual RCS)"
                    : string.Format("http://{0}:{1}", RcsHost, RcsPort);
            }
        }
        public string RcsClientCode { get { return _rcsClientCode; } set { SetProperty(ref _rcsClientCode, value); } }
        public string RcsTokenCode { get { return _rcsTokenCode; } set { SetProperty(ref _rcsTokenCode, value); } }
        public int RcsTimeoutMs { get { return _rcsTimeoutMs; } set { SetProperty(ref _rcsTimeoutMs, value); } }
        public string RcsMapCode { get { return _rcsMapCode; } set { SetProperty(ref _rcsMapCode, value); } }
        public string RcsMapShortName { get { return _rcsMapShortName; } set { SetProperty(ref _rcsMapShortName, value); } }
        public string CallbackBindLanIp { get { return _callbackBindLanIp; } set { SetProperty(ref _callbackBindLanIp, value); } }
        public int CallbackPort { get { return _callbackPort; } set { SetProperty(ref _callbackPort, value); } }
        public string CallbackPath { get { return _callbackPath; } set { SetProperty(ref _callbackPath, value); } }
        public bool CallbackEnabled { get { return _callbackEnabled; } set { SetProperty(ref _callbackEnabled, value); } }
        public string SharedTaskTemplate { get { return _sharedTaskTemplate; } set { SetProperty(ref _sharedTaskTemplate, value); } }
        public string PickTaskNo { get { return _pickTaskNo; } set { SetProperty(ref _pickTaskNo, value); } }
        public string PickAgvCode { get { return _pickAgvCode; } set { SetProperty(ref _pickAgvCode, value); } }
        public string PickRackCode { get { return _pickRackCode; } set { SetProperty(ref _pickRackCode, value); } }
        public string DropTaskNo { get { return _dropTaskNo; } set { SetProperty(ref _dropTaskNo, value); } }
        public string DropAgvCode { get { return _dropAgvCode; } set { SetProperty(ref _dropAgvCode, value); } }
        public string DropRackCode { get { return _dropRackCode; } set { SetProperty(ref _dropRackCode, value); } }

        public string SqliteJournalMode { get { return _sqliteJournalMode; } set { SetProperty(ref _sqliteJournalMode, value); } }
        public string SqliteIntegrityStatus { get { return _sqliteIntegrityStatus; } set { SetProperty(ref _sqliteIntegrityStatus, value); } }
        public int UnfinishedSessionCount { get { return _unfinishedSessionCount; } set { SetProperty(ref _unfinishedSessionCount, value); } }
        public int TotalRecentSessionCount { get { return _totalRecentSessionCount; } set { SetProperty(ref _totalRecentSessionCount, value); } }
        public string LastBackupPath { get { return _lastBackupPath; } set { SetProperty(ref _lastBackupPath, value); } }

        public int LoadedPlcCount { get { return _ioConfig != null ? _ioConfig.Plcs.Count : 0; } }
        public int LoadedStationCount { get { return _ioConfig != null ? _ioConfig.Stations.Count : 0; } }
        public int LoadedIoMappingCount { get { return _ioConfig != null ? _ioConfig.IoMappings.Count : 0; } }
        public int LoadedValueDefCount { get { return _ioConfig != null ? _ioConfig.ValueDefinitions.Count : 0; } }

        public ICommand ConnectAllCommand { get; private set; }
        public ICommand DisconnectAllCommand { get; private set; }
        public ICommand StartPollingAllCommand { get; private set; }
        public ICommand StopPollingAllCommand { get; private set; }

        public ICommand ConnectPlcCommand { get; private set; }
        public ICommand DisconnectPlcCommand { get; private set; }
        public ICommand StartPlcPollingCommand { get; private set; }
        public ICommand StopPlcPollingCommand { get; private set; }
        public ICommand PollPlcOnceCommand { get; private set; }

        public ICommand SimInjectPickRequestCommand { get; private set; }
        public ICommand SimInjectDropRequestCommand { get; private set; }
        public ICommand SimInjectReadyPickCommand { get; private set; }
        public ICommand SimInjectCompletedSuccessCommand { get; private set; }
        public ICommand SimInjectCompletedFailCommand { get; private set; }
        public ICommand SimClearStationCommand { get; private set; }
        public ICommand SimApplyFaultsCommand { get; private set; }
        public ICommand SimResetFaultsCommand { get; private set; }

        public ICommand ManualReadCommand { get; private set; }
        public ICommand ManualWriteCommand { get; private set; }

        public ICommand SaveRcsConfigCommand { get; private set; }
        public ICommand ReloadRcsConfigCommand { get; private set; }
        public ICommand ReloadExcelConfigCommand { get; private set; }
        public ICommand GenerateSampleExcelConfigCommand { get; private set; }

        public ICommand RefreshDiagnosticsCommand { get; private set; }
        public ICommand RunIntegrityCheckCommand { get; private set; }
        public ICommand BackupDatabaseCommand { get; private set; }

        public ICommand ClearEventViewCommand { get; private set; }
        public ICommand OpenLogFolderCommand { get; private set; }
        public ICommand OpenConfigFolderCommand { get; private set; }

        public ICommand StartHandshakeCommand { get; private set; }
        public ICommand StartSystemCommand { get; private set; }
        public ICommand StopHandshakeCommand { get; private set; }
        public ICommand StepHandshakeOnceCommand { get; private set; }
        public ICommand StartCallbackListenerCommand { get; private set; }
        public ICommand StopCallbackListenerCommand { get; private set; }
        public ICommand ToggleCallbackCommand { get; private set; }
        public ICommand PingRcsCommand { get; private set; }
        public ICommand BindRackCommand { get; private set; }
        public ICommand UnbindRackCommand { get; private set; }

        public ICommand ManualStartPickCommand { get; private set; }
        public ICommand ManualStartDropCommand { get; private set; }
        public ICommand ManualTriggerCommand { get; private set; }
        public ICommand OperatorResetStationCommand { get; private set; }

        public ICommand SimRcsAssignAgvCommand { get; private set; }
        public ICommand SimRcsAgvArrivedCommand { get; private set; }
        public ICommand SimRcsPerformTransferCommand { get; private set; }
        public ICommand SimRcsAgvLeavesStationCommand { get; private set; }
        public ICommand SimRcsCompleteNoExitCommand { get; private set; }
        public ICommand SimRcsCompleteWithExitCommand { get; private set; }
        public ICommand SimRcsFailTaskCommand { get; private set; }
        public ICommand SimRcsCancelTaskCommand { get; private set; }
        public ICommand SimEmitDuplicateCallbackCommand { get; private set; }
        public ICommand SimEmitOutOfOrderCallbackCommand { get; private set; }
        public ICommand SimEmitUnmatchedCallbackCommand { get; private set; }
        public ICommand ApplySimRcsFaultsCommand { get; private set; }
        public ICommand ClearSimRcsFaultsCommand { get; private set; }

        public ICommand RealRcsQueryCommand { get; private set; }
        public ICommand RealCreateControlledTaskCommand { get; private set; }
        public ICommand RealContinueControlledTaskCommand { get; private set; }
        public ICommand RealCancelControlledTaskCommand { get; private set; }
        public ICommand RealClearActiveSessionCommand { get; private set; }

        private void InitializeCommands()
        {
            ConnectAllCommand = new RelayCommand(() => FireAndCatch(ConnectAllAsync()));
            DisconnectAllCommand = new RelayCommand(() => FireAndCatch(DisconnectAllAsync()));
            StartPollingAllCommand = new RelayCommand(() => StartPollingAll());
            StopPollingAllCommand = new RelayCommand(() => FireAndCatch(StopPollingAllAsync()));

            ConnectPlcCommand = new RelayCommand(p => FireAndCatch(ConnectPlcAsync(p as string)));
            DisconnectPlcCommand = new RelayCommand(p => FireAndCatch(DisconnectPlcAsync(p as string)));
            StartPlcPollingCommand = new RelayCommand(p => StartPlcPolling(p as string));
            StopPlcPollingCommand = new RelayCommand(p => FireAndCatch(StopPlcPollingAsync(p as string)));
            PollPlcOnceCommand = new RelayCommand(p => FireAndCatch(PollPlcOnceAsync(p as string)));

            SimInjectPickRequestCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(1, null, null, null, null)), () => IsSimulationMode);
            SimInjectDropRequestCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(2, null, null, null, null)), () => IsSimulationMode);
            SimInjectReadyPickCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(null, 1, null, null, null)), () => IsSimulationMode);
            SimInjectCompletedSuccessCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(null, null, 2, null, null)), () => IsSimulationMode);
            SimInjectCompletedFailCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(null, null, 1, null, null)), () => IsSimulationMode);
            SimClearStationCommand = new RelayCommand(() => FireAndCatch(InjectSelectedStationSignalsAsync(0, 0, 0, 0, 0)), () => IsSimulationMode);
            SimApplyFaultsCommand = new RelayCommand(() => ApplyFaultsToSelectedPlc(), () => IsSimulationMode);
            SimResetFaultsCommand = new RelayCommand(() => ResetFaultsOnSelectedPlc(), () => IsSimulationMode);

            ManualReadCommand = new RelayCommand(() => FireAndCatch(ExecuteManualReadAsync()));
            ManualWriteCommand = new RelayCommand(() => FireAndCatch(ExecuteManualWriteAsync()));

            SaveRcsConfigCommand = new RelayCommand(() => SaveRcsConfiguration());
            ReloadRcsConfigCommand = new RelayCommand(() => ReloadRcsConfiguration());
            ReloadExcelConfigCommand = new RelayCommand(() => ReloadExcelConfiguration());
            GenerateSampleExcelConfigCommand = new RelayCommand(() => GenerateSampleExcelConfiguration());

            RefreshDiagnosticsCommand = new RelayCommand(() => RefreshDiagnostics());
            RunIntegrityCheckCommand = new RelayCommand(() => RunSqliteIntegrityCheck());
            BackupDatabaseCommand = new RelayCommand(() => BackupSqliteDatabase());

            ClearEventViewCommand = new RelayCommand(() =>
            {
                EventLogs.Clear();
                RecentDashboardLogs.Clear();
            });
            OpenLogFolderCommand = new RelayCommand(() => OpenFolderInExplorer(LogDirectory));
            OpenConfigFolderCommand = new RelayCommand(() => OpenFolderInExplorer(Path.GetDirectoryName(ExcelConfigPath)));

            StartHandshakeCommand = new RelayCommand(() => StartHandshakeLoop());
            StartSystemCommand = new RelayCommand(() => StartSystem());
            StopHandshakeCommand = new RelayCommand(() => FireAndCatch(StopHandshakeLoopAsync()));
            StepHandshakeOnceCommand = new RelayCommand(() => FireAndCatch(StepHandshakeOnceAsync()));
            StartCallbackListenerCommand = new RelayCommand(() => StartCallbackListener());
            StopCallbackListenerCommand = new RelayCommand(() => StopCallbackListener());
            ToggleCallbackCommand = new RelayCommand(() => ToggleCallbackListener());
            PingRcsCommand = new RelayCommand(() => FireAndCatch(PingRcsAsync()));
            BindRackCommand = new RelayCommand(() => FireAndCatch(BindOrUnbindRackAsync("1")));
            UnbindRackCommand = new RelayCommand(() => FireAndCatch(BindOrUnbindRackAsync("0")));

            ManualStartPickCommand = new RelayCommand(() => FireAndCatch(ManualStartSelectedStationAsync(TransferOperationType.Pick)));
            ManualStartDropCommand = new RelayCommand(() => FireAndCatch(ManualStartSelectedStationAsync(TransferOperationType.Drop)));
            ManualTriggerCommand = new RelayCommand(() => FireAndCatch(ManualTriggerSelectedStationAsync()));
            OperatorResetStationCommand = new RelayCommand(() => FireAndCatch(OperatorResetSelectedStationAsync()));

            SimRcsAssignAgvCommand = new RelayCommand(() => SimRcsAssignAgv(), () => IsSimulationMode);
            SimRcsAgvArrivedCommand = new RelayCommand(() => SimRcsAgvArrived(), () => IsSimulationMode);
            SimRcsPerformTransferCommand = new RelayCommand(() => SimRcsPerformTransfer(), () => IsSimulationMode);
            SimRcsAgvLeavesStationCommand = new RelayCommand(() => SimRcsAgvLeavesStation(), () => IsSimulationMode);
            SimRcsCompleteNoExitCommand = new RelayCommand(() => SimRcsCompleteTask(includeExitEvidence: false), () => IsSimulationMode);
            SimRcsCompleteWithExitCommand = new RelayCommand(() => SimRcsCompleteTask(includeExitEvidence: true), () => IsSimulationMode);
            SimRcsFailTaskCommand = new RelayCommand(() => SimRcsFailTask(), () => IsSimulationMode);
            SimRcsCancelTaskCommand = new RelayCommand(() => FireAndCatch(SimRcsCancelTaskAsync()), () => IsSimulationMode);
            SimEmitDuplicateCallbackCommand = new RelayCommand(() => SimEmitDuplicateCallback(), () => IsSimulationMode);
            SimEmitOutOfOrderCallbackCommand = new RelayCommand(() => SimEmitOutOfOrderCallback(), () => IsSimulationMode);
            SimEmitUnmatchedCallbackCommand = new RelayCommand(() => SimEmitUnmatchedCallback(), () => IsSimulationMode);
            ApplySimRcsFaultsCommand = new RelayCommand(() => ApplySimRcsFaults(), () => IsSimulationMode);
            ClearSimRcsFaultsCommand = new RelayCommand(() => ClearSimRcsFaults(), () => IsSimulationMode);

            RealRcsQueryCommand = new RelayCommand(() => FireAndCatch(ExecuteRealRcsQueryAsync()), () => IsRealMode);
            RealCreateControlledTaskCommand = new RelayCommand(() => FireAndCatch(ExecuteRealCreateControlledTaskAsync()), () => IsRealMode);
            RealContinueControlledTaskCommand = new RelayCommand(() => FireAndCatch(ExecuteRealContinueControlledTaskAsync()), () => IsRealMode);
            RealCancelControlledTaskCommand = new RelayCommand(() => FireAndCatch(ExecuteRealCancelControlledTaskAsync()), () => IsRealMode);
            RealClearActiveSessionCommand = new RelayCommand(() => FireAndCatch(ClearActiveStationTestSessionAsync()));
            ConfirmManualPromptCommand = new RelayCommand(() => FireAndCatch(ConfirmManualTaskPromptAsync()));
            CancelManualPromptCommand = new RelayCommand(() => { IsManualTaskPromptVisible = false; });
        }

        private async void FireAndCatch(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                StatusMessage = "Operation error: " + ex.Message;
                _logger.Log(new LogEvent
                {
                    Level = EventLogLevel.Error,
                    OperationMode = _selectedOperationMode,
                    EventType = "UI_COMMAND_ERROR",
                    Description = ex.Message
                });
            }
        }

        public async Task SwitchOperationModeAsync(OperationMode targetMode)
        {
            if (_selectedOperationMode == targetMode && _monitorService != null)
            {
                return;
            }

            _isSwitchingMode = true;
            try
            {
                if (_handshakeCoordinator != null)
                {
                    await _handshakeCoordinator.StopAsync();
                }

                if (_monitorService != null)
                {
                    await _monitorService.StopPollingAllAsync();
                    foreach (var plcId in _activeClients.Keys.ToList())
                    {
                        await _monitorService.DisconnectPlcAsync(plcId);
                    }
                }

                _dispatchToUi(() =>
                {
                    RebuildMonitorService(targetMode);
                    _selectedOperationMode = targetMode;
                    _realRcsConnected = false;
                    _agvCountOnMap = 0;
                    OnPropertyChanged(nameof(SelectedOperationMode));
                    OnPropertyChanged(nameof(IsSimulationMode));
                    OnPropertyChanged(nameof(IsRealMode));
                    OnPropertyChanged(nameof(IsRealWriteLocked));
                    OnPropertyChanged(nameof(CanWriteManualWord));
                    OnPropertyChanged(nameof(ModeSafetyBanner));
                    OnPropertyChanged(nameof(TriggerModeNotice));
                    RaiseHeaderSummaryChanged();
                    StatusMessage = targetMode == OperationMode.Real
                        ? "Switched to REAL MODE (Disconnected; Real PLC Read/Write & Real RCS Dispatch ENABLED)."
                        : "Switched to SIMULATION MODE.";
                    CommandManager.InvalidateRequerySuggested();
                });

                _logger.Log(new LogEvent
                {
                    Level = EventLogLevel.Info,
                    OperationMode = targetMode,
                    EventType = "OPERATION_MODE_CHANGED",
                    Result = targetMode.ToString(),
                    Description = targetMode == OperationMode.Real
                        ? "Switched to Real Mode. Full production permissions unlocked (PLC Write, RCS Dispatch, M9200 Heartbeat ON)."
                        : "Switched to Simulation Mode."
                });
            }
            finally
            {
                _isSwitchingMode = false;
            }
        }

        private void RebuildMonitorService(OperationMode mode)
        {
            if (_handshakeCoordinator != null)
            {
                _handshakeCoordinator.StationHandshakeUpdated -= OnHandshakeStatusUpdated;
                _handshakeCoordinator.CreateTaskRejectedAlert -= OnCreateTaskRejectedAlert;
                _handshakeCoordinator.SafetyAlertRaised -= OnSafetyAlertRaised;
                _handshakeCoordinator.RequestLostDuringSessionAlert -= OnRequestLostDuringSessionAlert;
                _handshakeCoordinator.Dispose();
                _handshakeCoordinator = null;
            }

            if (_simRcsClient != null)
            {
                _simRcsClient.TaskUpdated -= OnSimTaskUpdated;
                _simRcsClient = null;
            }

            if (_rcsClient != null)
            {
                _rcsClient.Dispose();
                _rcsClient = null;
            }

            if (_callbackListener != null)
            {
                _callbackListener.StateChanged -= OnCallbackStateChanged;
                _callbackListener.Dispose();
                _callbackListener = null;
            }

            if (_monitorService != null)
            {
                _monitorService.PlcStatusUpdated -= OnMonitorPlcStatusUpdated;
                _monitorService.StationSnapshotUpdated -= OnMonitorStationSnapshotUpdated;
                _monitorService.IoValueChanged -= OnMonitorIoValueChanged;
                _monitorService.Dispose();
                _monitorService = null;
            }

            foreach (var client in _activeClients.Values)
            {
                client.Dispose();
            }

            _activeClients.Clear();
            _simClients.Clear();

            foreach (var plc in _ioConfig.Plcs)
            {
                if (mode == OperationMode.Simulation)
                {
                    var sim = new SimulatedPlcClient(plc.PlcId);
                    _simClients[plc.PlcId] = sim;
                    _activeClients[plc.PlcId] = sim;
                }
                else
                {
                    // Never auto-connect in Real Mode on startup/switch (Port 5000 unverified).
                    var adapter = new McPlcClientAdapter(plc);
                    _activeClients[plc.PlcId] = adapter;
                }
            }

            // Phase 5: Gate 5.5 passes () => _allowRealPlcWrite (always false by default on startup/switch)
            _monitorService = new StationMonitorService(_ioConfig, _activeClients, _logger, mode, () => _allowRealPlcWrite);
            _monitorService.PlcStatusUpdated += OnMonitorPlcStatusUpdated;
            _monitorService.StationSnapshotUpdated += OnMonitorStationSnapshotUpdated;
            _monitorService.IoValueChanged += OnMonitorIoValueChanged;

            _callbackListener = new RcsLanCallbackListener(_logger);
            _callbackListener.StateChanged += OnCallbackStateChanged;
            CallbackState = _callbackListener.State;
            CallbackListeningUrl = FormatExpectedCallbackUrl();

            if (mode == OperationMode.Simulation)
            {
                string cbPath = _rcsConfig.CallbackListener != null ? _rcsConfig.CallbackListener.CallbackPath : "/agvcallteam";
                _simRcsClient = new SimulatedRcsClient(_logger, rawJson =>
                {
                    if (_callbackListener != null)
                    {
                        _callbackListener.EnqueueSimulatedHttpPost(rawJson, "SIM_RCS", cbPath);
                    }
                });
                _simRcsClient.TaskUpdated += OnSimTaskUpdated;
                _rcsClient = _simRcsClient;
                _exitEvidenceProvider = _simRcsClient;
                RcsStatusDisplay = "[SIMULATED RCS] Ready";
            }
            else
            {
                // Full Production Mode: unlock all 6 Real Mode permissions by default.
                _allowRealPlcRead = true;
                _allowRealPlcWrite = true;
                _allowRealRcsQuery = true;
                _allowRealRcsCreateTask = true;
                _allowRealRcsContinueTask = true;
                _allowRealRcsCancelTask = true;
                OnPropertyChanged(nameof(AllowRealPlcRead));
                OnPropertyChanged(nameof(AllowRealPlcWrite));
                OnPropertyChanged(nameof(AllowRealRcsQuery));
                OnPropertyChanged(nameof(AllowRealRcsCreateTask));
                OnPropertyChanged(nameof(AllowRealRcsContinueTask));
                OnPropertyChanged(nameof(AllowRealRcsCancelTask));
                OnPropertyChanged(nameof(IsRealWriteLocked));
                OnPropertyChanged(nameof(CanWriteManualWord));

                _rcsClient = new Rcs2000ClientAdapter(
                    _rcsConfig.Connection,
                    RunPointFieldMapping.PositionCodePath,
                    () => _allowRealRcsCreateTask,
                    () => _allowRealRcsContinueTask,
                    () => _allowRealRcsCancelTask);
                _exitEvidenceProvider = null;
                RcsStatusDisplay = "[REAL RCS] Ready (Unlocked)";
            }

            _sessionManager = new TaskSessionManager(_sessionRepo, _logger, mode);
            _triggerManager = new TriggerManager(_sessionManager, _rcsClient, _logger, mode);
            _handshakeCoordinator = new HandshakeCoordinator(
                _ioConfig,
                _rcsConfig,
                _monitorService,
                _sessionManager,
                _triggerManager,
                _rcsClient,
                _exitEvidenceProvider,
                _callbackListener,
                _logger,
                mode,
                _selectedTriggerMode,
                allowRealExitWrite: true);
            _handshakeCoordinator.StationHandshakeUpdated += OnHandshakeStatusUpdated;
            _handshakeCoordinator.CreateTaskRejectedAlert += OnCreateTaskRejectedAlert;
            _handshakeCoordinator.SafetyAlertRaised += OnSafetyAlertRaised;
            _handshakeCoordinator.RequestLostDuringSessionAlert += OnRequestLostDuringSessionAlert;

            IsHandshakeRunning = false;
            SyncAllCollectionsFromService();
        }

        private void SyncAllCollectionsFromService()
        {
            if (_monitorService == null)
            {
                return;
            }

            PlcCards.Clear();
            foreach (var status in _monitorService.GetPlcStatuses())
            {
                var card = new PlcCardViewModel();
                card.ApplyFrom(status);
                PlcCards.Add(card);
            }

            SelectedPlcCard = PlcCards.FirstOrDefault();

            Stations.Clear();
            ActiveCycleBlocks.Clear();
            foreach (var st in _monitorService.GetStationSnapshots())
            {
                var row = new StationRowViewModel();
                row.ApplyFrom(st);
                if (_handshakeCoordinator != null)
                {
                    row.ApplyFrom(_handshakeCoordinator.GetStatus(st.PlcId, st.StationId));
                }
                Stations.Add(row);
                UpdateCycleBlockForStation(row);
            }

            SelectedStation = Stations.FirstOrDefault();
            RefreshUnfinishedSessionsList();
            RaiseHeaderSummaryChanged();

            SimRcsTasks.Clear();
            if (_simRcsClient != null)
            {
                foreach (var rec in _simRcsClient.GetAllTasksSnapshot())
                {
                    SimRcsTasks.Add(rec);
                }
                SelectedSimRcsTask = SimRcsTasks.FirstOrDefault();
            }

            IoPoints.Clear();
            foreach (var io in _monitorService.GetIoLiveValues())
            {
                var row = new IoPointRowViewModel();
                row.ApplyFrom(io);
                IoPoints.Add(row);
            }

            IoPointsView.Refresh();
        }

        private string FormatExpectedCallbackUrl()
        {
            if (_rcsConfig == null || _rcsConfig.CallbackListener == null)
            {
                return "-";
            }

            string ip = string.IsNullOrWhiteSpace(_rcsConfig.CallbackListener.BindLanIp)
                ? "<MACHINE_LAN_IP>"
                : _rcsConfig.CallbackListener.BindLanIp.Trim();
            string path = string.IsNullOrWhiteSpace(_rcsConfig.CallbackListener.CallbackPath)
                ? "/agvcallteam"
                : _rcsConfig.CallbackListener.CallbackPath.Trim();
            if (!path.StartsWith("/")) path = "/" + path;
            return string.Format("http://{0}:{1}{2}", ip, _rcsConfig.CallbackListener.Port, path);
        }

        private void OnCallbackStateChanged(CallbackListenerState state, string error)
        {
            _dispatchToUi(() =>
            {
                CallbackState = state;
                CallbackListeningUrl = !string.IsNullOrWhiteSpace(_callbackListener?.ListeningUrl)
                    ? _callbackListener.ListeningUrl
                    : FormatExpectedCallbackUrl();
                RaiseHeaderSummaryChanged();
                if (!string.IsNullOrEmpty(error))
                {
                    StatusMessage = error;
                }
            });
        }

        private void OnHandshakeStatusUpdated(StationHandshakeStatus status)
        {
            if (status == null) return;
            _dispatchToUi(() =>
            {
                var row = Stations.FirstOrDefault(s =>
                    string.Equals(s.PlcId, status.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.StationId, status.StationId, StringComparison.OrdinalIgnoreCase));
                if (row != null)
                {
                    row.ApplyFrom(status);
                    UpdateCycleBlockForStation(row);
                }

                RefreshUnfinishedSessionsList();
            });
        }

        private void RaiseHeaderSummaryChanged()
        {
            OnPropertyChanged(nameof(PlcConnectedSummary));
            OnPropertyChanged(nameof(IsAnyPlcConnected));
            OnPropertyChanged(nameof(IsAllPlcConnected));
            OnPropertyChanged(nameof(RcsHeaderSummary));
            OnPropertyChanged(nameof(IsRcsHeaderConnected));
            OnPropertyChanged(nameof(RcsEndpointUrl));
            OnPropertyChanged(nameof(AgvCountSummary));
            OnPropertyChanged(nameof(CallbackHeaderSummary));
            OnPropertyChanged(nameof(IsCallbackOn));
            OnPropertyChanged(nameof(IsAutoReady));
            OnPropertyChanged(nameof(AutoReadinessSummary));
            OnPropertyChanged(nameof(TriggerModeNotice));
        }

        private void UpdateCycleBlockForStation(StationRowViewModel row)
        {
            if (row == null) return;

            var existing = ActiveCycleBlocks.FirstOrDefault(b =>
                string.Equals(b.PlcId, row.PlcId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.StationId, row.StationId, StringComparison.OrdinalIgnoreCase));

            bool isAutoQueued = row.HandshakeState == HandshakeState.Idle &&
                                !row.HasPendingManualCreate &&
                                !string.IsNullOrWhiteSpace(row.LastDetail) &&
                                row.LastDetail.StartsWith("Auto: Đang chờ ", StringComparison.Ordinal);

            if (row.HandshakeState == HandshakeState.Idle && !row.HasPendingManualCreate && !isAutoQueued)
            {
                if (existing != null)
                {
                    ActiveCycleBlocks.Remove(existing);
                }
                return;
            }

            if (existing == null)
            {
                existing = new StationCycleBlockViewModel(
                    row.PlcId,
                    row.StationId,
                    OpenManualTaskPromptForStation,
                    TriggerStationFromBlock,
                    ResetStationFromBlock);
                existing.UpdateFrom(row);
                if (isAutoQueued)
                {
                    ActiveCycleBlocks.Add(existing);
                }
                else
                {
                    ActiveCycleBlocks.Insert(0, existing);
                }
            }
            else
            {
                existing.UpdateFrom(row);
                if (!existing.IsQueuedWaiting)
                {
                    int idx = ActiveCycleBlocks.IndexOf(existing);
                    if (idx > 0)
                    {
                        ActiveCycleBlocks.Move(idx, 0);
                    }
                }
            }
        }

        private void OpenManualTaskPromptForStation(string plcId, string stationId)
        {
            var row = Stations.FirstOrDefault(s =>
                string.Equals(s.PlcId, plcId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.StationId, stationId, StringComparison.OrdinalIgnoreCase));
            if (row == null) return;

            if (!row.HasPendingManualCreate)
            {
                if (row.HandshakeState == HandshakeState.RecoveryRequired && string.IsNullOrWhiteSpace(row.ActiveTaskSessionId))
                {
                    if (SelectedTriggerMode == TriggerMode.Auto)
                    {
                        var autoAns = MessageBox.Show(
                            string.Format("Trạm {0}/{1} đang ở trạng thái RecoveryRequired (PLC_MissionRequest={2}).\n\nBạn xác nhận đã kiểm tra an toàn và cho phép trạm vào hàng chờ ghép cặp Auto ngay (không cần reset PLC)?",
                                plcId, stationId, row.MissionRequest),
                            "Xác nhận An Toàn - Chạy Auto",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);
                        if (autoAns != MessageBoxResult.Yes) return;

                        FireAndCatch(ConfirmAutoRecoveryAsync(plcId, stationId));
                        return;
                    }

                    var ans = MessageBox.Show(
                        string.Format("Trạm {0}/{1} đang ở trạng thái RecoveryRequired (tín hiệu PLC đã bật sẵn trước khi kết nối).\n\nBạn có muốn xác nhận bỏ qua cảnh báo Recovery và mở form Tạo Task cho trạm này không?",
                            plcId, stationId),
                        "Xác nhận RecoveryRequired",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (ans != MessageBoxResult.Yes) return;

                    _handshakeCoordinator?.ClearRecoveryWhenNoActiveSession(plcId, stationId);
                }
                else
                {
                    StatusMessage = string.Format("Trạm {0}/{1} đang ở {2} (chỉ mở form Tạo Task khi chờ tạo mới hoặc đã Reset phiên cũ).",
                        plcId, stationId, row.HandshakeState);
                    return;
                }
            }

            _promptPlcId = plcId;
            _promptStationId = stationId;
            _promptOperationType = row.PendingManualOperation ?? (row.MissionRequest == 2 ? TransferOperationType.Drop : TransferOperationType.Pick);
            PromptTaskTemplate = string.IsNullOrWhiteSpace(SharedTaskTemplate) ? "Q1PICKcopy" : SharedTaskTemplate;
            string defaultPos = RcsTaskConfigHelper.ResolveMapPositionCode(_rcsConfig, plcId, stationId);
            PromptPositionCodePath = string.IsNullOrWhiteSpace(defaultPos) ? stationId : defaultPos;
            PromptAgvCode = _promptOperationType == TransferOperationType.Pick ? PickAgvCode : DropAgvCode;
            PromptRackCode = _promptOperationType == TransferOperationType.Pick ? PickRackCode : DropRackCode;
            OnPropertyChanged(nameof(PromptDropStationOptions));
            var dropCandidate = _promptOperationType == TransferOperationType.Pick
                ? Stations.FirstOrDefault(s => s.MissionRequest == 2 && !(string.Equals(s.PlcId, plcId, StringComparison.OrdinalIgnoreCase) && string.Equals(s.StationId, stationId, StringComparison.OrdinalIgnoreCase)))
                : null;
            PromptSelectedDropStationKey = dropCandidate != null ? (dropCandidate.PlcId + " / " + dropCandidate.StationId) : "(Không ghép)";
            OnPropertyChanged(nameof(PromptStationHeader));
            IsManualTaskPromptVisible = true;
        }

        private void ResetStationFromBlock(string plcId, string stationId)
        {
            if (_handshakeCoordinator == null) return;
            var ans = MessageBox.Show(
                string.Format("Xác nhận hiện trường đã an toàn cho trạm {0}/{1}?\n\nHệ thống sẽ hủy Task RCS (nếu còn đang chạy), ghi 0/0 xuống PLC và Reset trạm về Idle.", plcId, stationId),
                "Xác nhận Hủy & Reset (0/0)",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (ans != MessageBoxResult.Yes) return;

            FireAndCatch(ExecuteBlockResetAsync(plcId, stationId));
        }

        private async Task ExecuteBlockResetAsync(string plcId, string stationId)
        {
            if (_handshakeCoordinator == null) return;
            bool ok = await _handshakeCoordinator.OperatorResetStationAsync(plcId, stationId, forceCancelIfExecuting: true);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = ok
                    ? string.Format("Đã Hủy Task & Reset (0/0) trạm {0}/{1} về Idle.", plcId, stationId)
                    : string.Format("Reset trạm {0}/{1} thất bại (kiểm tra kết nối PLC hoặc lỗi PLC = 10).", plcId, stationId);
            });
        }

        private void OnSafetyAlertRaised(SafetyAlertEventArgs ev)
        {
            if (ev == null) return;
            _dispatchToUi(() =>
            {
                StatusMessage = ev.Message;
                MessageBox.Show(ev.Message, "CẢNH BÁO AN TOÀN — AGV TRONG TRẠM", MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }

        private void OnRequestLostDuringSessionAlert(RequestLostDuringSessionAlertEventArgs ev)
        {
            if (ev == null) return;
            _dispatchToUi(() =>
            {
                StatusMessage = ev.Message;
                string safetyNote = ev.IsAgvAtStation
                    ? "\n\nLƯU Ý AN TOÀN: AGV đang ở cửa trạm (" + ev.CurrentState + "), vui lòng kiểm tra hiện trường trước khi quyết định!"
                    : string.Empty;
                string prompt = string.Format(
                    "{0}{1}\n\n" +
                    "Trigger Auto đã được TẠM DỪNG.\n" +
                    "- Chọn YES: HỦY TASK trên RCS (CancelTask) và đưa session về Idle.\n" +
                    "- Chọn NO: TIẾP TỤC Trigger Auto cho session hiện tại.",
                    ev.Message,
                    safetyNote);

                var ans = MessageBox.Show(
                    prompt,
                    "Mất Yêu Cầu PLC Trong Session",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (ans == MessageBoxResult.Yes)
                {
                    FireAndCatch(_handshakeCoordinator.ResolveRequestLossCancelAsync(ev.PlcId, ev.StationId, ev.TaskSessionId));
                }
                else
                {
                    FireAndCatch(_handshakeCoordinator.ResolveRequestLossContinueAsync(ev.TaskSessionId));
                }
            });
        }

        private void OnCreateTaskRejectedAlert(CreateTaskRejectedAlertEventArgs ev)
        {
            if (ev == null) return;
            _dispatchToUi(() =>
            {
                var ans = MessageBox.Show(
                    string.Format("Tạo Task RCS cho {0}/{1} (Path={2}) bị từ chối:\n\n{3}\n\nBạn có muốn xóa lỗi (0/0) và mở form Tạo Task Thủ Công để chỉnh tham số rồi gửi lại không?",
                        ev.PlcId, ev.StationId, ev.PositionCodePath, ev.ErrorMessage),
                    "RCS Từ Chối Tạo Task",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (ans != MessageBoxResult.Yes) return;

                FireAndCatch(SwitchRejectedCreateToManualAsync(ev));
            });
        }

        private async Task SwitchRejectedCreateToManualAsync(CreateTaskRejectedAlertEventArgs ev)
        {
            if (_handshakeCoordinator == null) return;
            await _handshakeCoordinator.OperatorResetStationAsync(ev.PlcId, ev.StationId, forceCancelIfExecuting: true);
            _dispatchToUi(() =>
            {
                _promptPlcId = ev.PlcId;
                _promptStationId = ev.StationId;
                _promptOperationType = ev.OperationType;
                PromptTaskTemplate = string.IsNullOrWhiteSpace(ev.TaskTemplate) ? "Q1PICKcopy" : ev.TaskTemplate;
                PromptPositionCodePath = ev.PositionCodePath ?? string.Empty;
                PromptAgvCode = ev.AgvCode ?? string.Empty;
                PromptRackCode = ev.RackCode ?? string.Empty;
                OnPropertyChanged(nameof(PromptDropStationOptions));
                PromptSelectedDropStationKey = !string.IsNullOrWhiteSpace(ev.PairedDropPlcId) && !string.IsNullOrWhiteSpace(ev.PairedDropStationId)
                    ? (ev.PairedDropPlcId + " / " + ev.PairedDropStationId)
                    : "(Không ghép)";
                OnPropertyChanged(nameof(PromptStationHeader));
                IsManualTaskPromptVisible = true;
            });
        }

        private async Task ConfirmAutoRecoveryAsync(string plcId, string stationId)
        {
            if (_handshakeCoordinator == null) return;
            bool ok = await _handshakeCoordinator.ConfirmRecoverySafeAsync(plcId, stationId);
            _dispatchToUi(() =>
            {
                StatusMessage = ok
                    ? string.Format("Đã xác nhận an toàn Recovery cho {0}/{1} — sẵn sàng ghép cặp Auto.", plcId, stationId)
                    : string.Format("Không thể mở khóa Recovery cho {0}/{1} (kiểm tra lỗi PLC = 10 hoặc session đang chạy).", plcId, stationId);
            });
        }

        private async Task ConfirmManualTaskPromptAsync()
        {
            if (_handshakeCoordinator == null || string.IsNullOrWhiteSpace(_promptPlcId)) return;
            IsManualTaskPromptVisible = false;

            string pairedDropPlcId = null;
            string pairedDropStationId = null;
            if (_promptOperationType == TransferOperationType.Pick &&
                !string.IsNullOrWhiteSpace(PromptSelectedDropStationKey) &&
                PromptSelectedDropStationKey.Contains("/"))
            {
                var pairParts = PromptSelectedDropStationKey.Split(new[] { '/' }, 2);
                if (pairParts.Length == 2)
                {
                    pairedDropPlcId = pairParts[0].Trim();
                    pairedDropStationId = pairParts[1].Trim();
                }
            }

            bool ok = await _handshakeCoordinator.ManualStartDualPhaseAsync(
                _promptPlcId,
                _promptStationId,
                _promptOperationType,
                PromptTaskTemplate,
                PromptPositionCodePath,
                PromptAgvCode,
                PromptRackCode,
                pairedDropPlcId,
                pairedDropStationId);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = ok
                    ? string.Format("Dispatched {0} Task for {1}/{2} (Path={3}).", _promptOperationType, _promptPlcId, _promptStationId, PromptPositionCodePath)
                    : string.Format("Failed/blocked to dispatch Task for {0}/{1}.", _promptPlcId, _promptStationId);
            });
        }

        private void TriggerStationFromBlock(string plcId, string stationId)
        {
            if (_handshakeCoordinator == null) return;
            FireAndCatch(ExecuteBlockTriggerAsync(plcId, stationId));
        }

        private async Task ExecuteBlockTriggerAsync(string plcId, string stationId)
        {
            var res = await _handshakeCoordinator.ManualTriggerStationAsync(plcId, stationId);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = string.Format("Block Trigger {0}/{1} -> {2}: {3}", plcId, stationId, res.TriggerStatus, res.Message);
            });
        }

        private void OnSimTaskUpdated(SimulatedRcsTaskRecord rec)
        {
            if (rec == null || _simRcsClient == null) return;
            _dispatchToUi(() =>
            {
                string prevSelectedId = SelectedSimRcsTask != null ? SelectedSimRcsTask.RcsTaskId : null;
                SimRcsTasks.Clear();
                foreach (var t in _simRcsClient.GetAllTasksSnapshot())
                {
                    SimRcsTasks.Add(t);
                }

                SelectedSimRcsTask = !string.IsNullOrWhiteSpace(prevSelectedId)
                    ? (SimRcsTasks.FirstOrDefault(t => string.Equals(t.RcsTaskId, prevSelectedId, StringComparison.OrdinalIgnoreCase)) ?? SimRcsTasks.FirstOrDefault())
                    : SimRcsTasks.FirstOrDefault();
            });
        }

        private void RefreshUnfinishedSessionsList()
        {
            try
            {
                var list = _sessionRepo.GetUnfinishedSessions();
                UnfinishedSessions.Clear();
                foreach (var s in list)
                {
                    UnfinishedSessions.Add(s);
                }
                UnfinishedSessionCount = list.Count;
            }
            catch
            {
            }
        }

        public void StartHandshakeLoop()
        {
            if (_handshakeCoordinator == null) return;
            if (IsRealMode && (!AllowRealPlcWrite || !AllowRealRcsCreateTask || !AllowRealRcsContinueTask))
            {
                StatusMessage = "BLOCKED (Gate 5.6): Enable PLC Write, RCS Create Task, and RCS Continue Task permissions first.";
                return;
            }
            _handshakeCoordinator.TriggerMode = _selectedTriggerMode;
            _handshakeCoordinator.Start(200);
            IsHandshakeRunning = true;
            OnPropertyChanged(nameof(TriggerModeNotice));
            StatusMessage = "Handshake Coordinator started (" + _selectedTriggerMode + " Trigger).";
        }

        public async Task StopHandshakeLoopAsync()
        {
            if (_handshakeCoordinator != null)
            {
                await _handshakeCoordinator.StopAsync();
            }

            _dispatchToUi(() =>
            {
                IsHandshakeRunning = false;
                OnPropertyChanged(nameof(TriggerModeNotice));
                StatusMessage = "Handshake Coordinator stopped.";
            });
        }

        public async Task StepHandshakeOnceAsync()
        {
            if (_handshakeCoordinator == null) return;
            _handshakeCoordinator.TriggerMode = _selectedTriggerMode;
            await _handshakeCoordinator.StepAllStationsAsync();
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = "Executed single Handshake Coordinator scan cycle.";
            });
        }

        public void StartSystem()
        {
            ApplyEditorValuesIntoCurrentRcsConfig();
            StartPollingAll();
            StartHandshakeLoop();
            StatusMessage = "System started (PLC Polling 200ms + Handshake Loop).";
        }

        private void ApplyEditorValuesIntoCurrentRcsConfig()
        {
            if (_rcsConfig == null) return;
            var edited = BuildRcsConfigFromEditor();
            if (edited.Connection != null && _rcsConfig.Connection != null)
            {
                _rcsConfig.Connection.Host = edited.Connection.Host;
                _rcsConfig.Connection.Port = edited.Connection.Port;
                _rcsConfig.Connection.ClientCode = edited.Connection.ClientCode;
                _rcsConfig.Connection.TokenCode = edited.Connection.TokenCode;
                _rcsConfig.Connection.MapCode = edited.Connection.MapCode;
                _rcsConfig.Connection.MapShortName = edited.Connection.MapShortName;
                _rcsConfig.Connection.TimeoutMs = edited.Connection.TimeoutMs;
            }
            if (edited.CallbackListener != null)
            {
                _rcsConfig.CallbackListener = edited.CallbackListener;
            }
            _rcsConfig.SharedTaskTemplate = edited.SharedTaskTemplate;
            _rcsConfig.Pick = edited.Pick;
            _rcsConfig.Drop = edited.Drop;
            _rcsConfig.StationRunPoints = edited.StationRunPoints;
        }

        public void ToggleCallbackListener()
        {
            if (CallbackState == CallbackListenerState.Listening)
                StopCallbackListener();
            else
                StartCallbackListener();
        }

        public async Task PingRcsAsync()
        {
            if (_rcsClient == null) return;
            if (IsSimulationMode)
            {
                _realRcsConnected = true;
                RaiseHeaderSummaryChanged();
                StatusMessage = "RCS Ping (Simulation): OK.";
                return;
            }

            try
            {
                var status = await _rcsClient.QueryTaskStatusAsync("PING_TEST").ConfigureAwait(false);
                _realRcsConnected = status != null && status.Success;
                _dispatchToUi(() =>
                {
                    RaiseHeaderSummaryChanged();
                    StatusMessage = _realRcsConnected
                        ? "RCS Ping: Kết nối thành công."
                        : "RCS Ping: Không phản hồi (" + (status != null ? status.Message : "null") + ").";
                });
            }
            catch (Exception ex)
            {
                _realRcsConnected = false;
                _dispatchToUi(() =>
                {
                    RaiseHeaderSummaryChanged();
                    StatusMessage = "RCS Ping thất bại: " + ex.Message;
                });
            }
        }

        public async Task BindOrUnbindRackAsync(string indBind)
        {
            if (string.IsNullOrWhiteSpace(BindPodCode) || string.IsNullOrWhiteSpace(BindPositionCode))
            {
                BindRackOutput = "Vui lòng nhập đủ PodCode (Rack) và PositionCode.";
                return;
            }

            if (IsSimulationMode)
            {
                BindRackOutput = string.Format("[SIM] {0} Pod={1} <-> Pos={2} OK.",
                    indBind == "1" ? "Bind" : "Unbind", BindPodCode.Trim(), BindPositionCode.Trim());
                return;
            }

            try
            {
                var conn = _rcsConfig.Connection;
                var options = new Rcs2000.Client.Rcs2000Options
                {
                    Host = conn.Host,
                    Port = conn.Port,
                    ClientCode = conn.ClientCode,
                    TokenCode = conn.TokenCode,
                    TimeoutMs = conn.TimeoutMs > 0 ? conn.TimeoutMs : 10000
                };
                using (var client = new Rcs2000.Client.Rcs2000Client(options))
                {
                    var req = new Rcs2000.Client.Models.Requests.BindPodAndBerthRequest
                    {
                        reqCode = "BND_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                        podCode = BindPodCode.Trim(),
                        positionCode = BindPositionCode.Trim(),
                        indBind = indBind
                    };
                    var res = await client.BindPodAndBerthAsync(req).ConfigureAwait(false);
                    _dispatchToUi(() =>
                    {
                        BindRackOutput = string.Format("{0}: code={1}, msg={2}",
                            indBind == "1" ? "Bind" : "Unbind", res.code, res.message);
                        StatusMessage = "Bind/Unbind Rack: " + BindRackOutput;
                    });
                }
            }
            catch (Exception ex)
            {
                _dispatchToUi(() =>
                {
                    BindRackOutput = "Lỗi: " + ex.Message;
                    StatusMessage = "Bind/Unbind Rack lỗi: " + ex.Message;
                });
            }
        }

        public void StartCallbackListener()
        {
            if (_callbackListener == null || _rcsConfig == null) return;
            _callbackListener.Start(_rcsConfig.CallbackListener);
            CallbackState = _callbackListener.State;
            CallbackListeningUrl = !string.IsNullOrWhiteSpace(_callbackListener.ListeningUrl)
                ? _callbackListener.ListeningUrl
                : FormatExpectedCallbackUrl();
            StatusMessage = CallbackState == CallbackListenerState.Listening
                ? ("Callback listener active at " + CallbackListeningUrl)
                : ("Callback bind info: " + _callbackListener.LastError);
        }

        public void StopCallbackListener()
        {
            if (_callbackListener == null) return;
            _callbackListener.Stop();
            CallbackState = _callbackListener.State;
            StatusMessage = "Callback listener stopped.";
        }

        private async Task ManualStartSelectedStationAsync(TransferOperationType opType)
        {
            if (_handshakeCoordinator == null || SelectedStation == null) return;
            bool started = await _handshakeCoordinator.ManualStartOperationAsync(SelectedStation.PlcId, SelectedStation.StationId, opType);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = started
                    ? string.Format("Started {0} session on {1}/{2}.", opType, SelectedStation.PlcId, SelectedStation.StationId)
                    : string.Format("Cannot start {0} on {1}/{2} (check PLC Connected / Idle / Reset state).", opType, SelectedStation.PlcId, SelectedStation.StationId);
            });
        }

        private async Task ManualTriggerSelectedStationAsync()
        {
            if (_handshakeCoordinator == null || SelectedStation == null) return;
            var res = await _handshakeCoordinator.ManualTriggerStationAsync(SelectedStation.PlcId, SelectedStation.StationId);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = "Manual Trigger -> " + res.TriggerStatus + ": " + res.Message;
            });
        }

        private async Task OperatorResetSelectedStationAsync()
        {
            if (_handshakeCoordinator == null || SelectedStation == null) return;
            bool ok = await _handshakeCoordinator.OperatorResetStationAsync(SelectedStation.PlcId, SelectedStation.StationId);
            _dispatchToUi(() =>
            {
                RefreshUnfinishedSessionsList();
                StatusMessage = ok
                    ? ("Operator Reset succeeded on " + SelectedStation.DisplayKey)
                    : ("Operator Reset rejected on " + SelectedStation.DisplayKey + " (check log).");
            });
        }

        private string ResolveTargetRcsTaskId()
        {
            if (SelectedSimRcsTask != null && !string.IsNullOrWhiteSpace(SelectedSimRcsTask.RcsTaskId))
            {
                return SelectedSimRcsTask.RcsTaskId;
            }
            if (SelectedStation != null && !string.IsNullOrWhiteSpace(SelectedStation.ActiveRcsTaskId))
            {
                return SelectedStation.ActiveRcsTaskId;
            }
            return null;
        }

        private void SimRcsAssignAgv()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulateAgvAssigned(id, "22444");
            StatusMessage = "Simulated AGV Assigned (22444) for " + id;
        }

        private void SimRcsAgvArrived()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulateAgvArrived(id);
            StatusMessage = "Simulated AGV Arrived + Move/WaitTrigger callbacks for " + id;
        }

        private void SimRcsPerformTransfer()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulatePerformingTransfer(id, TransferOperationType.Pick);
            StatusMessage = "Simulated AGV Performing Pick/Drop (tranfer callback) for " + id;
        }

        private void SimRcsAgvLeavesStation()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulateAgvLeavesStation(id, alsoCompleteTask: false);
            StatusMessage = "Simulated AGV Physical Exit-Station Clearance for " + id;
        }

        private void SimRcsCompleteTask(bool includeExitEvidence)
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulateTaskCompleted(id, includeExitEvidence);
            StatusMessage = string.Format("Simulated TaskCompleted (TaskStatus=9, IncludeExitEvidence={0}) for {1}", includeExitEvidence, id);
        }

        private void SimRcsFailTask()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.SimulateTaskFailed(id, "Simulated operator-injected AGV fault");
            StatusMessage = "Simulated Task Failed for " + id;
        }

        private async Task SimRcsCancelTaskAsync()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            await _simRcsClient.CancelTaskAsync(id);
            _dispatchToUi(() => StatusMessage = "Simulated Task Canceled for " + id);
        }

        private void SimEmitDuplicateCallback()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.EmitCustomCallback(id, "Move", "POS_DUP", "FIXED_DUP_REQ");
            _simRcsClient.EmitCustomCallback(id, "Move", "POS_DUP", "FIXED_DUP_REQ");
            StatusMessage = "Emitted duplicate callback pair for " + id;
        }

        private void SimEmitOutOfOrderCallback()
        {
            string id = ResolveTargetRcsTaskId();
            if (!IsSimulationMode || _simRcsClient == null || string.IsNullOrWhiteSpace(id)) return;
            _simRcsClient.EmitCustomCallback(id, "Move", "POS_LATE", "LATE_MOVE_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            StatusMessage = "Emitted out-of-order late Move callback for " + id;
        }

        private void SimEmitUnmatchedCallback()
        {
            if (!IsSimulationMode || _simRcsClient == null) return;
            _simRcsClient.EmitCustomCallback("UNKNOWN_TASK_XYZ_999", "Move", "POS_UNK", "UNK_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            StatusMessage = "Emitted Unmatched Callback (UNKNOWN_TASK_XYZ_999).";
        }

        private void ApplySimRcsFaults()
        {
            if (!IsSimulationMode || _simRcsClient == null) return;
            _simRcsClient.SimulateApiDisconnected = SimRcsDisconnected;
            _simRcsClient.SimulateCreateTaskTimeout = SimRcsCreateTimeout;
            _simRcsClient.GhostAcceptCreateOnTimeout = SimRcsGhostCreate;
            _simRcsClient.RejectNextCreateTask = SimRcsRejectNextCreate;
            _simRcsClient.SimulateContinueTaskTimeout = SimRcsContinueTimeout;
            _simRcsClient.GhostAcceptContinueOnTimeout = SimRcsGhostContinue;
            _simRcsClient.RejectNextContinueTask = SimRcsRejectNextContinue;
            StatusMessage = "Applied Simulated RCS fault toggles.";
        }

        private void ClearSimRcsFaults()
        {
            SimRcsDisconnected = false;
            SimRcsCreateTimeout = false;
            SimRcsGhostCreate = false;
            SimRcsRejectNextCreate = false;
            SimRcsContinueTimeout = false;
            SimRcsGhostContinue = false;
            SimRcsRejectNextContinue = false;
            ApplySimRcsFaults();
            StatusMessage = "Cleared Simulated RCS fault toggles.";
        }

        private async Task ExecuteRealRcsQueryAsync()
        {
            if (!IsRealMode) return;
            if (!AllowRealRcsQuery)
            {
                RealRcsQueryOutput = "BLOCKED: Enable 'RCS Query' permission first.";
                return;
            }

            string mapName = !string.IsNullOrWhiteSpace(RcsMapShortName)
                ? RcsMapShortName.Trim()
                : (RcsMapCode ?? string.Empty).Trim();

            var liveConn = new RcsConnectionConfig
            {
                Host = (RcsHost ?? string.Empty).Trim(),
                Port = RcsPort,
                ClientCode = (RcsClientCode ?? string.Empty).Trim(),
                TokenCode = (RcsTokenCode ?? string.Empty).Trim(),
                MapCode = (RcsMapCode ?? string.Empty).Trim(),
                MapShortName = (RcsMapShortName ?? string.Empty).Trim(),
                TimeoutMs = RcsTimeoutMs > 0 ? RcsTimeoutMs : 10000
            };

            var liveClient = new Rcs2000ClientAdapter(liveConn, _rcsConfig.RunPointMapping, false);
            bool healthy = await liveClient.CheckHealthAsync().ConfigureAwait(false);
            var agvs = await liveClient.QueryAgvStatusAsync(mapName).ConfigureAwait(false);
            string taskInfo = string.Empty;
            if (!string.IsNullOrWhiteSpace(RealLastRcsTaskId))
            {
                var t = await liveClient.QueryTaskStatusAsync(RealLastRcsTaskId).ConfigureAwait(false);
                taskInfo = t.Success ? string.Format(" | Task {0}: Status={1}, AGV={2}", t.TaskCode, t.TaskStatus, t.AgvCode ?? "-") : (" | Task query: " + t.Message);
            }

            string agvSummary = agvs.Count == 0
                ? "0 AGVs"
                : string.Join("; ", agvs.Select(a => string.Format("{0}(Status={1},Pos={2},{3})", a.RobotCode, a.Status, a.PosX, a.PosY)));

            _dispatchToUi(() =>
            {
                _realRcsConnected = healthy;
                _agvCountOnMap = agvs.Count;
                RaiseHeaderSummaryChanged();
                RealRcsQueryOutput = string.Format("Ping={0} | Map={1} | AGVs({2}): {3}{4}", healthy, mapName, agvs.Count, agvSummary, taskInfo);
                StatusMessage = "Real RCS Query completed.";
            });
        }

        private async Task ClearActiveStationTestSessionAsync()
        {
            if (_handshakeCoordinator == null) return;
            string plcId = SelectedStation != null ? SelectedStation.PlcId : "EF-G";
            string stationId = SelectedStation != null ? SelectedStation.StationId : "E1";

            var res = await _handshakeCoordinator.ClearTerminalActiveSessionAsync(plcId, stationId).ConfigureAwait(false);
            _dispatchToUi(() =>
            {
                if (res.Item1)
                {
                    RefreshUnfinishedSessionsList();
                }
                StatusMessage = res.Item2;
            });
        }

        private async Task ExecuteRealCreateControlledTaskAsync()
        {
            if (!IsRealMode || _rcsClient == null || _sessionManager == null) return;
            if (!AllowRealRcsCreateTask)
            {
                StatusMessage = "BLOCKED: Enable 'RCS Create Task' permission first.";
                return;
            }
            if (string.IsNullOrWhiteSpace(RealTestRunPoint))
            {
                StatusMessage = "Enter a valid RunPoint (PositionCodePath) before creating a Real Task.";
                return;
            }

            string tpl = string.IsNullOrWhiteSpace(RealTestTaskTemplate) ? "Q1PICKcopy" : RealTestTaskTemplate.Trim();
            string rp = RealTestRunPoint.Trim();
            string agv = string.IsNullOrWhiteSpace(RealTestAgvCode) ? null : RealTestAgvCode.Trim();
            string rack = string.IsNullOrWhiteSpace(RealTestRackCode) ? null : RealTestRackCode.Trim();

            var confirm = MessageBox.Show(
                string.Format("XÁC NHẬN GỬI 1 TASK THẬT LÊN RCS-2000?\n\nTemplate: {0}\nRunPoint (PositionCodePath): {1}\nAGV Code: {2}\nRack Code: {3}\n\nLưu ý: AGV thật có thể di chuyển!",
                    tpl, rp, agv ?? "(Auto)", rack ?? "(None)"),
                "Gate 5.4 - Controlled Real RCS Task",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            string reqCode = "G54_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var res = await _rcsClient.CreateTaskAsync(new RcsCreateTaskCommand
            {
                ReqCode = reqCode,
                TaskTemplate = tpl,
                RunPoint = rp,
                AgvCode = agv,
                RackCode = rack
            }).ConfigureAwait(false);

            if (res.IsAccepted)
            {
                _dispatchToUi(() =>
                {
                    RealLastRcsTaskId = res.RcsTaskId;
                    StatusMessage = "Real Task Created (Gate 5.4): " + res.RcsTaskId;
                });
            }
            else if (res.IsOutcomeUnknown)
            {
                _dispatchToUi(() =>
                {
                    StatusMessage = "CreateTaskOutcomeUnknown (NO auto-retry): " + res.Message;
                });
            }
            else
            {
                _dispatchToUi(() =>
                {
                    StatusMessage = "Real Task Rejected (" + res.Code + "): " + res.Message;
                });
            }
        }

        private async Task ExecuteRealContinueControlledTaskAsync()
        {
            if (!IsRealMode || _rcsClient == null) return;
            if (!AllowRealRcsContinueTask)
            {
                StatusMessage = "BLOCKED: Enable 'RCS Continue Task' permission first.";
                return;
            }
            if (string.IsNullOrWhiteSpace(RealLastRcsTaskId))
            {
                StatusMessage = "Enter or create an RCS Task ID first.";
                return;
            }

            var confirm = MessageBox.Show(
                "XÁC NHẬN GỬI LỆNH ContinueTask CHO TASK THẬT:\n\nRcsTaskId: " + RealLastRcsTaskId,
                "Gate 5.4 - Controlled ContinueTask",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            var res = await _rcsClient.ContinueTaskAsync(RealLastRcsTaskId.Trim()).ConfigureAwait(false);
            _dispatchToUi(() =>
            {
                StatusMessage = res.Success
                    ? ("Real ContinueTask OK for " + RealLastRcsTaskId)
                    : (res.IsOutcomeUnknown ? ("TriggerOutcomeUnknown (NO auto-retry): " + res.Message) : ("ContinueTask Failed: " + res.Message));
            });
        }

        private async Task ExecuteRealCancelControlledTaskAsync()
        {
            if (!IsRealMode || _rcsClient == null) return;
            if (!AllowRealRcsCancelTask)
            {
                StatusMessage = "BLOCKED: Enable 'RCS Cancel Task' permission first.";
                return;
            }
            if (string.IsNullOrWhiteSpace(RealLastRcsTaskId))
            {
                StatusMessage = "Enter an RCS Task ID first.";
                return;
            }

            var confirm = MessageBox.Show(
                "XÁC NHẬN HỦY TASK THẬT TRÊN RCS:\n\nRcsTaskId: " + RealLastRcsTaskId,
                "Gate 5.4 - Controlled CancelTask",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            var res = await _rcsClient.CancelTaskAsync(RealLastRcsTaskId.Trim(), "0").ConfigureAwait(false);
            _dispatchToUi(() =>
            {
                StatusMessage = res.Success ? ("Canceled Real Task: " + RealLastRcsTaskId) : ("Cancel Failed: " + res.Message);
            });
        }

        private void OnMonitorPlcStatusUpdated(PlcRuntimeStatus status)
        {
            if (status == null)
            {
                return;
            }

            if (status.ConnectionState == PlcConnectionState.Connected)
            {
                bool shouldClearOnStartup;
                lock (_startupClearedPlcs)
                {
                    shouldClearOnStartup = _startupClearedPlcs.Add(status.PlcId);
                }
                if (shouldClearOnStartup)
                {
                    FireAndCatch(ResetPlcStartupOutputsAsync(status.PlcId));
                }
            }

            _dispatchToUi(() =>
            {
                var card = PlcCards.FirstOrDefault(c => string.Equals(c.PlcId, status.PlcId, StringComparison.OrdinalIgnoreCase));
                if (card != null)
                {
                    card.ApplyFrom(status);
                }

                RaiseHeaderSummaryChanged();
            });
        }

        private void OnMonitorStationSnapshotUpdated(StationIoSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                var row = Stations.FirstOrDefault(s =>
                    string.Equals(s.PlcId, snapshot.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.StationId, snapshot.StationId, StringComparison.OrdinalIgnoreCase));
                if (row != null)
                {
                    row.ApplyFrom(snapshot);
                }
            });
        }

        private void OnMonitorIoValueChanged(IoChangeEvent ev)
        {
            if (ev == null) return;
            _dispatchToUi(() =>
            {
                var pt = IoPoints.FirstOrDefault(p =>
                    string.Equals(p.PlcId, ev.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.StationId, ev.StationId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.SignalName, ev.SignalName, StringComparison.OrdinalIgnoreCase));
                if (pt != null)
                {
                    pt.CurrentValue = ev.NewValue;
                    pt.DecodedMeaning = ev.Description;
                    pt.LastChangedLocal = ev.TimestampLocal;
                }
                else
                {
                    RefreshIoPointsFromService();
                }
            });
        }

        private void RefreshIoPointsFromService()
        {
            if (_monitorService == null)
            {
                return;
            }

            var live = _monitorService.GetIoLiveValues();
            for (int i = 0; i < live.Count && i < IoPoints.Count; i++)
            {
                IoPoints[i].ApplyFrom(live[i]);
            }
        }

        private void OnLoggerEventLogged(LogEvent ev)
        {
            if (ev == null)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                EventLogs.Insert(0, ev);
                while (EventLogs.Count > MaxUiLogEntries)
                {
                    EventLogs.RemoveAt(EventLogs.Count - 1);
                }

                RecentDashboardLogs.Insert(0, ev);
                while (RecentDashboardLogs.Count > MaxDashboardLogEntries)
                {
                    RecentDashboardLogs.RemoveAt(RecentDashboardLogs.Count - 1);
                }
            });
        }

        public async Task ConnectAllAsync()
        {
            if (_monitorService == null) return;
            foreach (var plcId in _activeClients.Keys.ToList())
            {
                await _monitorService.ConnectPlcAsync(plcId).ConfigureAwait(false);
            }

            _dispatchToUi(() => StatusMessage = "Connect All completed.");
        }

        public async Task DisconnectAllAsync()
        {
            if (_monitorService == null) return;
            await _monitorService.StopPollingAllAsync().ConfigureAwait(false);
            foreach (var plcId in _activeClients.Keys.ToList())
            {
                await _monitorService.DisconnectPlcAsync(plcId).ConfigureAwait(false);
            }

            _dispatchToUi(() => StatusMessage = "All PLCs stopped & disconnected.");
        }

        public void StartPollingAll()
        {
            if (_monitorService == null) return;
            _monitorService.StartPollingAll(autoConnect: true);
            StatusMessage = "Started polling all PLCs (200 ms).";
        }

        public async Task StopPollingAllAsync()
        {
            if (_monitorService == null) return;
            await _monitorService.StopPollingAllAsync().ConfigureAwait(false);
            _dispatchToUi(() => StatusMessage = "Stopped polling all PLCs.");
        }

        public async Task ConnectPlcAsync(string plcId)
        {
            if (_monitorService == null || string.IsNullOrWhiteSpace(plcId)) return;
            await _monitorService.ConnectPlcAsync(plcId).ConfigureAwait(false);
            _dispatchToUi(() => StatusMessage = "Connect requested for " + plcId + ".");
        }

        public async Task DisconnectPlcAsync(string plcId)
        {
            if (_monitorService == null || string.IsNullOrWhiteSpace(plcId)) return;
            await _monitorService.StopPollingPlcAsync(plcId).ConfigureAwait(false);
            await _monitorService.DisconnectPlcAsync(plcId).ConfigureAwait(false);
            _dispatchToUi(() => StatusMessage = "Disconnected " + plcId + ".");
        }

        public void StartPlcPolling(string plcId)
        {
            if (_monitorService == null || string.IsNullOrWhiteSpace(plcId)) return;
            _monitorService.StartPollingPlc(plcId, autoConnect: true);
            StatusMessage = "Polling started for " + plcId + ".";
        }

        public async Task StopPlcPollingAsync(string plcId)
        {
            if (_monitorService == null || string.IsNullOrWhiteSpace(plcId)) return;
            await _monitorService.StopPollingPlcAsync(plcId).ConfigureAwait(false);
            _dispatchToUi(() => StatusMessage = "Polling stopped for " + plcId + ".");
        }

        public async Task PollPlcOnceAsync(string plcId)
        {
            if (_monitorService == null || string.IsNullOrWhiteSpace(plcId)) return;
            await _monitorService.PollPlcOnceAsync(plcId, autoReconnect: false).ConfigureAwait(false);
            _dispatchToUi(() => StatusMessage = "Single poll executed for " + plcId + ".");
        }

        private async Task InjectSelectedStationSignalsAsync(int? missionRequest, int? readyTransfer, int? missionCompleted, int? agvTransfer, int? missionFeedback)
        {
            if (!IsSimulationMode || SelectedStation == null)
            {
                return;
            }

            SimulatedPlcClient sim;
            if (!_simClients.TryGetValue(SelectedStation.PlcId, out sim))
            {
                return;
            }

            var mappings = _ioConfig.IoMappings
                .Where(m => string.Equals(m.PlcId, SelectedStation.PlcId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(m.StationId, SelectedStation.StationId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            SetSignalIfSpecified(sim, mappings, "PLC_MissionRequest", missionRequest);
            SetSignalIfSpecified(sim, mappings, "PLC_ReadyTransfer", readyTransfer);
            SetSignalIfSpecified(sim, mappings, "PLC_MissionCompleted", missionCompleted);
            SetSignalIfSpecified(sim, mappings, "AGV_Transfer", agvTransfer);
            SetSignalIfSpecified(sim, mappings, "Mission_Feedback", missionFeedback);

            if (sim.ConnectionState == PlcConnectionState.Connected && _monitorService != null)
            {
                await _monitorService.PollPlcOnceAsync(SelectedStation.PlcId, autoReconnect: false).ConfigureAwait(false);
            }

            _dispatchToUi(() => StatusMessage = string.Format("Simulated IO injected for {0}/{1}.", SelectedStation.PlcId, SelectedStation.StationId));
        }

        private static void SetSignalIfSpecified(SimulatedPlcClient sim, List<IoSignalDefinition> mappings, string signalName, int? value)
        {
            if (!value.HasValue)
            {
                return;
            }

            var def = mappings.FirstOrDefault(m => string.Equals(m.SignalName, signalName, StringComparison.OrdinalIgnoreCase));
            if (def != null)
            {
                sim.SetSimulatedWord(def.NumericAddress, value.Value);
            }
        }

        private void ApplyFaultsToSelectedPlc()
        {
            if (!IsSimulationMode || SelectedPlcCard == null)
            {
                return;
            }

            SimulatedPlcClient sim;
            if (!_simClients.TryGetValue(SelectedPlcCard.PlcId, out sim))
            {
                return;
            }

            ushort endCode = 0;
            string rawHex = (SelectedPlcCard.SimForceEndCodeHex ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(rawHex))
            {
                string cleaned = rawHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawHex.Substring(2) : rawHex;
                ushort parsed;
                if (!ushort.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed))
                {
                    StatusMessage = "Invalid Force EndCode hex (use e.g. C05B or 0xC05B).";
                    return;
                }

                endCode = parsed;
            }

            sim.SimulateConnectionFailure = SelectedPlcCard.SimConnFailure;
            sim.SimulateTimeoutOnIo = SelectedPlcCard.SimTimeoutIo;
            sim.SimulateAmbiguousWrite = SelectedPlcCard.SimAmbiguousWrite;
            sim.ForceEndCode = endCode;
            sim.SimulatedLatencyMs = Math.Max(0, SelectedPlcCard.SimLatencyMs);

            StatusMessage = string.Format("Applied simulation fault settings to {0}.", SelectedPlcCard.PlcId);
            _logger.Log(new LogEvent
            {
                Level = EventLogLevel.Warning,
                OperationMode = OperationMode.Simulation,
                EventType = "SIM_FAULT_INJECTED",
                PlcId = SelectedPlcCard.PlcId,
                Description = string.Format("ConnFail={0}, Timeout={1}, AmbiguousWrite={2}, EndCode={3}, Latency={4}ms",
                    sim.SimulateConnectionFailure, sim.SimulateTimeoutOnIo, sim.SimulateAmbiguousWrite,
                    endCode != 0 ? ("0x" + endCode.ToString("X4")) : "None", sim.SimulatedLatencyMs)
            });
        }

        private void ResetFaultsOnSelectedPlc()
        {
            if (!IsSimulationMode || SelectedPlcCard == null)
            {
                return;
            }

            SelectedPlcCard.SimConnFailure = false;
            SelectedPlcCard.SimTimeoutIo = false;
            SelectedPlcCard.SimAmbiguousWrite = false;
            SelectedPlcCard.SimForceEndCodeHex = string.Empty;
            SelectedPlcCard.SimLatencyMs = 0;

            SimulatedPlcClient sim;
            if (_simClients.TryGetValue(SelectedPlcCard.PlcId, out sim))
            {
                sim.SimulateConnectionFailure = false;
                sim.SimulateTimeoutOnIo = false;
                sim.SimulateAmbiguousWrite = false;
                sim.ForceEndCode = 0;
                sim.SimulatedLatencyMs = 0;
            }

            StatusMessage = "Cleared simulation faults for " + SelectedPlcCard.PlcId + ".";
        }

        public async Task ExecuteManualReadAsync()
        {
            if (_monitorService == null) return;
            ushort count = (ushort)Math.Max(1, Math.Min(64, ManualReadCount));
            var result = await _monitorService.ManualReadWordsAsync(ManualPlcId, ManualDeviceType, ManualStartAddress, count).ConfigureAwait(false);

            string output;
            if (result.Success && result.Values != null)
            {
                var items = result.Values.Select((v, idx) =>
                    string.Format("{0}{1}={2}", ManualDeviceType, ManualStartAddress + idx, v));
                output = "OK: " + string.Join(", ", items);
            }
            else
            {
                output = string.Format("FAILED (EndCode=0x{0:X4}): {1}", result.EndCode, result.ErrorMessage);
            }

            _dispatchToUi(() =>
            {
                ManualReadOutput = output;
                StatusMessage = "Manual Read " + (result.Success ? "succeeded." : "failed.");
            });
        }

        public async Task ExecuteManualWriteAsync()
        {
            if (_monitorService == null) return;

            if (IsRealMode)
            {
                if (!AllowRealPlcWrite)
                {
                    ManualWriteOutput = "BLOCKED: Enable '2. PLC Write (Gate 5.5)' permission first.";
                    return;
                }

                // Gate 5.5: Strict whitelist of Software->PLC registers ONLY (D1600/01, D1610/11, D1620/21, D1630/31)
                var allowedAddrs = new HashSet<int> { 1600, 1601, 1610, 1611, 1620, 1621, 1630, 1631 };
                if (!allowedAddrs.Contains(ManualWriteAddress))
                {
                    ManualWriteOutput = "BLOCKED (Gate 5.5): Only Software->PLC registers (D1600/01, D1610/11, D1620/21, D1630/31) are writable. Cannot write D" + ManualWriteAddress + ".";
                    return;
                }

                bool isAgvTransfer = (ManualWriteAddress % 10) == 0;
                int[] validVals = isAgvTransfer ? new[] { 0, 1, 3, 4, 6 } : new[] { 0, 1, 2, 3, 10 };
                if (!validVals.Contains(ManualWriteValue))
                {
                    ManualWriteOutput = string.Format("BLOCKED (Gate 5.5): Invalid value {0} for D{1}. Allowed: {2}.",
                        ManualWriteValue, ManualWriteAddress, string.Join(",", validVals));
                    return;
                }

                var plcStatus = _monitorService.GetPlcStatuses().FirstOrDefault(p => string.Equals(p.PlcId, ManualPlcId, StringComparison.OrdinalIgnoreCase));
                if (plcStatus == null || plcStatus.ConnectionState != PlcConnectionState.Connected)
                {
                    ManualWriteOutput = "BLOCKED: Target PLC '" + ManualPlcId + "' must be Connected.";
                    return;
                }

                string extraWarn = isAgvTransfer && ManualWriteValue != 0
                    ? "\n\nCẢNH BÁO: Giá trị AGV_Transfer=" + ManualWriteValue + " có thể tác động cơ cấu cửa/kẹp của trạm!"
                    : string.Empty;

                var confirm = MessageBox.Show(
                    string.Format("XÁC NHẬN GHI PLC THẬT (GATE 5.5)?\n\nPLC: {0}\nThanh ghi: D{1}\nGiá trị INT16: {2}{3}",
                        ManualPlcId, ManualWriteAddress, ManualWriteValue, extraWarn),
                    "Gate 5.5 - Controlled Real PLC Write",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }

            var result = await _monitorService.ManualWriteWordAsync(ManualPlcId, ManualWriteAddress, ManualWriteValue).ConfigureAwait(false);
            string verifyText = string.Empty;
            if (result.Success && IsRealMode)
            {
                var readBack = await _monitorService.ManualReadWordsAsync(ManualPlcId, "D", ManualWriteAddress, 1).ConfigureAwait(false);
                if (readBack.Success && readBack.Values != null && readBack.Values.Length == 1)
                {
                    verifyText = string.Format(" | Read-back D{0}={1} ({2})",
                        ManualWriteAddress, readBack.Values[0], readBack.Values[0] == ManualWriteValue ? "MATCH" : "MISMATCH");
                }
            }

            string output = result.Success
                ? string.Format("OK: Wrote D{0} = {1} on {2}{3}", ManualWriteAddress, ManualWriteValue, ManualPlcId, verifyText)
                : string.Format("BLOCKED/FAILED (Ambiguous={0}, EndCode=0x{1:X4}): {2}", result.IsAmbiguous, result.EndCode, result.ErrorMessage);

            _dispatchToUi(() =>
            {
                ManualWriteOutput = output;
                StatusMessage = result.Success ? "Manual Write completed." : "Manual Write blocked or failed.";
            });
        }

        private void LoadAllConfiguration(bool initialBoot)
        {
            _ioConfig = _excelProvider.LoadPlcIoConfig(ExcelConfigPath);
            _rcsConfig = _rcsConfigProvider.Load(RcsConfigPath, _ioConfig.Stations);
            PopulateRcsEditorFields(_rcsConfig);
            OnConfigCountsChanged();

            if (!initialBoot)
            {
                ConfigStatusMessage = string.Format("Reloaded {0} PLCs, {1} Stations, {2} IO mappings.",
                    LoadedPlcCount, LoadedStationCount, LoadedIoMappingCount);
            }
        }

        private void PopulateRcsEditorFields(RcsTaskConfig cfg)
        {
            if (cfg == null) return;

            RcsHost = cfg.Connection.Host;
            RcsPort = cfg.Connection.Port;
            RcsClientCode = cfg.Connection.ClientCode;
            RcsTokenCode = cfg.Connection.TokenCode;
            RcsTimeoutMs = cfg.Connection.TimeoutMs;
            RcsMapCode = cfg.Connection.MapCode;
            RcsMapShortName = cfg.Connection.MapShortName;

            CallbackBindLanIp = cfg.CallbackListener.BindLanIp;
            CallbackPort = cfg.CallbackListener.Port;
            CallbackPath = cfg.CallbackListener.CallbackPath;
            CallbackEnabled = cfg.CallbackListener.Enabled;

            SharedTaskTemplate = cfg.SharedTaskTemplate;
            PickTaskNo = cfg.Pick.TaskNo;
            PickAgvCode = cfg.Pick.AgvCode;
            PickRackCode = cfg.Pick.RackCode;
            DropTaskNo = cfg.Drop.TaskNo;
            DropAgvCode = cfg.Drop.AgvCode;
            DropRackCode = cfg.Drop.RackCode;

            StationRunPoints.Clear();
            foreach (var rp in cfg.StationRunPoints)
            {
                StationRunPoints.Add(new StationRunPointConfig
                {
                    PlcId = rp.PlcId,
                    StationId = rp.StationId,
                    MapPositionCode = !string.IsNullOrWhiteSpace(rp.MapPositionCode) ? rp.MapPositionCode : rp.PickRunPoint,
                    PickRunPoint = rp.PickRunPoint,
                    DropRunPoint = rp.DropRunPoint
                });
            }
        }

        private RcsTaskConfig BuildRcsConfigFromEditor()
        {
            var cfg = new RcsTaskConfig
            {
                Connection = new RcsConnectionConfig
                {
                    Host = RcsHost,
                    Port = RcsPort,
                    ClientCode = RcsClientCode,
                    TokenCode = RcsTokenCode,
                    TimeoutMs = RcsTimeoutMs,
                    MapCode = RcsMapCode,
                    MapShortName = RcsMapShortName
                },
                CallbackListener = new CallbackListenerConfig
                {
                    BindLanIp = CallbackBindLanIp,
                    Port = CallbackPort,
                    CallbackPath = CallbackPath,
                    Enabled = CallbackEnabled
                },
                SharedTaskTemplate = SharedTaskTemplate,
                Pick = new RcsOperationTemplateConfig
                {
                    TaskNo = PickTaskNo,
                    AgvCode = PickAgvCode,
                    RackCode = PickRackCode
                },
                Drop = new RcsOperationTemplateConfig
                {
                    TaskNo = DropTaskNo,
                    AgvCode = DropAgvCode,
                    RackCode = DropRackCode
                },
                StationRunPoints = StationRunPoints.Select(s =>
                {
                    string mapPos = !string.IsNullOrWhiteSpace(s.MapPositionCode)
                        ? s.MapPositionCode.Trim()
                        : (!string.IsNullOrWhiteSpace(s.PickRunPoint) ? s.PickRunPoint.Trim() : s.StationId);
                    return new StationRunPointConfig
                    {
                        PlcId = s.PlcId,
                        StationId = s.StationId,
                        MapPositionCode = mapPos,
                        PickRunPoint = !string.IsNullOrWhiteSpace(s.PickRunPoint) ? s.PickRunPoint : mapPos,
                        DropRunPoint = !string.IsNullOrWhiteSpace(s.DropRunPoint) ? s.DropRunPoint : mapPos
                    };
                }).ToList(),
                AgvIdMapping = _rcsConfig != null && _rcsConfig.AgvIdMapping != null
                    ? new Dictionary<string, int>(_rcsConfig.AgvIdMapping)
                    : new Dictionary<string, int>(),
                Timeouts = _rcsConfig != null && _rcsConfig.Timeouts != null
                    ? _rcsConfig.Timeouts
                    : new RcsTimeoutsConfig()
            };

            return cfg;
        }

        public void SaveRcsConfiguration()
        {
            try
            {
                var updated = BuildRcsConfigFromEditor();
                var errors = RcsTaskConfigHelper.Validate(updated, _ioConfig.Stations);
                if (errors.Count > 0)
                {
                    ConfigStatusMessage = "RCS validation failed: " + string.Join("; ", errors);
                    StatusMessage = "Failed to save RcsTaskConfig.json (validation error).";
                    return;
                }

                _rcsConfigProvider.Save(RcsConfigPath, updated);
                ApplyEditorValuesIntoCurrentRcsConfig();
                ConfigStatusMessage = "Saved RcsTaskConfig.json successfully at " + DateTime.Now.ToString("HH:mm:ss");
                StatusMessage = ConfigStatusMessage;
                _logger.Log(new LogEvent
                {
                    Level = EventLogLevel.Info,
                    OperationMode = _selectedOperationMode,
                    EventType = "RCS_CONFIG_SAVED",
                    Result = "OK",
                    Description = "Saved RcsTaskConfig.json with " + updated.StationRunPoints.Count + " station RunPoints."
                });
            }
            catch (Exception ex)
            {
                ConfigStatusMessage = "Save error: " + ex.Message;
                StatusMessage = ConfigStatusMessage;
            }
        }

        public void ReloadRcsConfiguration()
        {
            try
            {
                _rcsConfig = _rcsConfigProvider.Load(RcsConfigPath, _ioConfig.Stations);
                PopulateRcsEditorFields(_rcsConfig);
                ConfigStatusMessage = "Reloaded RcsTaskConfig.json successfully.";
                StatusMessage = ConfigStatusMessage;
            }
            catch (Exception ex)
            {
                ConfigStatusMessage = "RCS reload error: " + ex.Message;
                StatusMessage = ConfigStatusMessage;
            }
        }

        public void ReloadExcelConfiguration()
        {
            FireAndCatch(ReloadExcelConfigurationAsync());
        }

        public async Task ReloadExcelConfigurationAsync()
        {
            try
            {
                var loaded = _excelProvider.LoadPlcIoConfig(ExcelConfigPath);
                var rcsValidated = _rcsConfigProvider.Load(RcsConfigPath, loaded.Stations);

                if (_monitorService != null)
                {
                    await _monitorService.StopPollingAllAsync().ConfigureAwait(false);
                }

                _dispatchToUi(() =>
                {
                    _ioConfig = loaded;
                    _rcsConfig = rcsValidated;
                    PopulateRcsEditorFields(_rcsConfig);
                    OnConfigCountsChanged();
                    RebuildMonitorService(_selectedOperationMode);
                    ConfigStatusMessage = string.Format("Hot-reloaded PlcIoConfig.xlsx cleanly ({0} IO points).", loaded.IoMappings.Count);
                    StatusMessage = ConfigStatusMessage;
                });

                _logger.Log(new LogEvent
                {
                    Level = EventLogLevel.Info,
                    OperationMode = _selectedOperationMode,
                    EventType = "EXCEL_CONFIG_RELOADED",
                    Result = "OK",
                    Description = string.Format("Reloaded {0} PLCs, {1} stations, {2} IO points.",
                        loaded.Plcs.Count, loaded.Stations.Count, loaded.IoMappings.Count)
                });
            }
            catch (Exception ex)
            {
                _dispatchToUi(() =>
                {
                    ConfigStatusMessage = "Excel validation/reload failed (kept previous running config): " + ex.Message;
                    StatusMessage = "Excel reload rejected due to validation error.";
                });

                _logger.Log(new LogEvent
                {
                    Level = EventLogLevel.Error,
                    OperationMode = _selectedOperationMode,
                    EventType = "EXCEL_CONFIG_RELOAD_FAILED",
                    Result = "REJECTED",
                    Description = ex.Message
                });
            }
        }

        public void GenerateSampleExcelConfiguration()
        {
            try
            {
                if (File.Exists(ExcelConfigPath))
                {
                    string backupPath = ExcelConfigPath + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    File.Copy(ExcelConfigPath, backupPath, true);
                    File.Delete(ExcelConfigPath);
                    _excelProvider.EnsureSamplePlcIoConfig(ExcelConfigPath);
                    ConfigStatusMessage = "Generated fresh sample PlcIoConfig.xlsx (previous backed up to " + Path.GetFileName(backupPath) + ").";
                }
                else
                {
                    _excelProvider.EnsureSamplePlcIoConfig(ExcelConfigPath);
                    ConfigStatusMessage = "Generated sample PlcIoConfig.xlsx.";
                }

                StatusMessage = ConfigStatusMessage;
            }
            catch (Exception ex)
            {
                ConfigStatusMessage = "Sample generation error: " + ex.Message;
            }
        }

        private void OnConfigCountsChanged()
        {
            OnPropertyChanged(nameof(LoadedPlcCount));
            OnPropertyChanged(nameof(LoadedStationCount));
            OnPropertyChanged(nameof(LoadedIoMappingCount));
            OnPropertyChanged(nameof(LoadedValueDefCount));
            OnPropertyChanged(nameof(FilterPlcOptions));
            OnPropertyChanged(nameof(FilterStationOptions));
            OnPropertyChanged(nameof(ManualPlcOptions));
        }

        public void RefreshDiagnostics()
        {
            try
            {
                SqliteJournalMode = _sessionRepo.GetJournalMode();
                SqliteIntegrityStatus = _sessionRepo.CheckIntegrity();
                var unfinished = _sessionRepo.GetUnfinishedSessions();
                var recent = _sessionRepo.GetRecentSessions(200);

                UnfinishedSessions.Clear();
                foreach (var s in unfinished)
                {
                    UnfinishedSessions.Add(s);
                }

                UnfinishedSessionCount = unfinished.Count;
                TotalRecentSessionCount = recent.Count;
                DiagnosticsStatusMessage = "Diagnostics refreshed at " + DateTime.Now.ToString("HH:mm:ss");
            }
            catch (Exception ex)
            {
                DiagnosticsStatusMessage = "Diagnostics error: " + ex.Message;
            }
        }

        public void RunSqliteIntegrityCheck()
        {
            try
            {
                SqliteIntegrityStatus = _sessionRepo.CheckIntegrity();
                DiagnosticsStatusMessage = "PRAGMA integrity_check -> " + SqliteIntegrityStatus;
            }
            catch (Exception ex)
            {
                SqliteIntegrityStatus = "ERROR: " + ex.Message;
            }
        }

        public void BackupSqliteDatabase()
        {
            try
            {
                string backupDir = Path.Combine(Path.GetDirectoryName(DatabasePath), "Backups");
                Directory.CreateDirectory(backupDir);
                string backupFile = Path.Combine(backupDir, "agv_interface_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".db");
                _sessionRepo.BackupDatabase(backupFile);
                LastBackupPath = backupFile;
                DiagnosticsStatusMessage = "Database backed up to " + Path.GetFileName(backupFile);
            }
            catch (Exception ex)
            {
                DiagnosticsStatusMessage = "Backup failed: " + ex.Message;
            }
        }

        private void OpenFolderInExplorer(string folderPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
                {
                    Process.Start("explorer.exe", folderPath);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = "Cannot open folder: " + ex.Message;
            }
        }

        private bool FilterIoPoint(object obj)
        {
            var row = obj as IoPointRowViewModel;
            if (row == null) return false;

            if (!string.Equals(IoFilterPlcId, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.PlcId, IoFilterPlcId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(IoFilterStationId, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.StationId, IoFilterStationId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(IoFilterDirection, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.Direction.ToString(), IoFilterDirection, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(IoSearchText))
            {
                string q = IoSearchText.Trim();
                bool match =
                    (row.SignalName ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (row.Address ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (row.StationId ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (row.DecodedMeaning ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!match) return false;
            }

            return true;
        }

        private bool FilterEventLog(object obj)
        {
            var ev = obj as LogEvent;
            if (ev == null) return false;

            if (!string.Equals(LogFilterLevel, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ev.Level.ToString(), LogFilterLevel, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(LogFilterPlcId, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ev.PlcId, LogFilterPlcId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(LogSearchText))
            {
                string q = LogSearchText.Trim();
                bool match =
                    (ev.EventType ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (ev.StationId ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (ev.SignalName ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (ev.Description ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!match) return false;
            }

            return true;
        }

        private async Task ResetPlcStartupOutputsAsync(string plcId)
        {
            if (_monitorService == null || _ioConfig == null || _ioConfig.Stations == null || _ioConfig.IoMappings == null) return;
            // Allow first poll (200ms) to capture live PLC registers before deciding which stations are safe to auto-clear 10 -> 0.
            await Task.Delay(350).ConfigureAwait(false);
            var unfinished = _sessionRepo != null ? _sessionRepo.GetUnfinishedSessions() : new List<TaskSession>();
            var snapshots = _monitorService.GetStationSnapshots();

            int clearedCount = 0;
            foreach (var st in _ioConfig.Stations.Where(s => s.Enable && string.Equals(s.PlcId, plcId, StringComparison.OrdinalIgnoreCase)))
            {
                bool hasSession = unfinished.Any(s =>
                    (string.Equals(s.PlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(s.StationId, st.StationId, StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(s.PairedDropPlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(s.PairedDropStationId, st.StationId, StringComparison.OrdinalIgnoreCase)));
                if (hasSession) continue;

                var snap = snapshots.FirstOrDefault(x =>
                    string.Equals(x.PlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.StationId, st.StationId, StringComparison.OrdinalIgnoreCase));
                // Only auto-clear 10 -> 0 when no transfer/completion signals remain active on PLC.
                if (snap != null && (snap.ReadyTransfer != 0 || snap.MissionCompleted != 0 || snap.AgvTransfer != 0))
                {
                    continue;
                }

                var signals = _ioConfig.IoMappings.Where(sig =>
                    string.Equals(sig.PlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(sig.StationId, st.StationId, StringComparison.OrdinalIgnoreCase)).ToList();
                var agvSig = signals.FirstOrDefault(s => string.Equals(s.SignalName, "AGV_Transfer", StringComparison.OrdinalIgnoreCase));
                var fbSig = signals.FirstOrDefault(s => string.Equals(s.SignalName, "Mission_Feedback", StringComparison.OrdinalIgnoreCase));

                if (agvSig != null && agvSig.NumericAddress > 0)
                    await _monitorService.WriteHandshakeWordAsync(st.PlcId, st.StationId, "AGV_Transfer", agvSig.NumericAddress, 0, CancellationToken.None).ConfigureAwait(false);
                if (fbSig != null && fbSig.NumericAddress > 0)
                    await _monitorService.WriteHandshakeWordAsync(st.PlcId, st.StationId, "Mission_Feedback", fbSig.NumericAddress, 0, CancellationToken.None).ConfigureAwait(false);
                if (snap != null && snap.RequiresRecovery && snap.MissionRequest != 10)
                {
                    if (_handshakeCoordinator != null)
                    {
                        await _handshakeCoordinator.ConfirmRecoverySafeAsync(st.PlcId, st.StationId).ConfigureAwait(false);
                    }
                    else
                    {
                        _monitorService.ClearStationRecoveryFlag(st.PlcId, st.StationId);
                    }
                }
                clearedCount++;
            }

            _logger.Log(new LogEvent
            {
                TimestampLocal = DateTime.Now,
                Level = EventLogLevel.Info,
                OperationMode = SelectedOperationMode,
                EventType = "APP_STARTUP_PLC_RESET",
                PlcId = plcId,
                Result = "0_0",
                Description = "App startup/connect: safely cleared " + clearedCount + " clean stations to 0/0 (preserved any in-flight/faulted stations)."
            });
        }

        private async Task WriteShutdownFaultToAllConnectedPlcsAsync(CancellationToken ct)
        {
            if (_ioConfig == null || _ioConfig.Plcs == null || _monitorService == null) return;
            foreach (var plc in _ioConfig.Plcs.Where(p => p.Enable))
            {
                await WriteAllStationOutputsForPlcAsync(plc.PlcId, 0, 10, ct).ConfigureAwait(false);
                _logger.Log(new LogEvent
                {
                    TimestampLocal = DateTime.Now,
                    Level = EventLogLevel.Warning,
                    OperationMode = SelectedOperationMode,
                    EventType = "APP_SHUTDOWN_PLC_FAULT_RESET",
                    PlcId = plc.PlcId,
                    Result = "0_10",
                    Description = "App closing: reset AGV_Transfer=0 and set Mission_Feedback=10 for all enabled stations."
                });
            }
        }

        private async Task WriteAllStationOutputsForPlcAsync(string plcId, int agvTransferVal, int missionFeedbackVal, CancellationToken ct)
        {
            if (_monitorService == null || _ioConfig == null || _ioConfig.Stations == null || _ioConfig.IoMappings == null) return;
            var plcStatus = _monitorService.GetPlcStatuses().FirstOrDefault(p => string.Equals(p.PlcId, plcId, StringComparison.OrdinalIgnoreCase));
            if (plcStatus == null || plcStatus.ConnectionState != PlcConnectionState.Connected) return;

            foreach (var st in _ioConfig.Stations.Where(s => s.Enable && string.Equals(s.PlcId, plcId, StringComparison.OrdinalIgnoreCase)))
            {
                var signals = _ioConfig.IoMappings.Where(sig =>
                    string.Equals(sig.PlcId, st.PlcId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(sig.StationId, st.StationId, StringComparison.OrdinalIgnoreCase)).ToList();
                var agvSig = signals.FirstOrDefault(s => string.Equals(s.SignalName, "AGV_Transfer", StringComparison.OrdinalIgnoreCase));
                var fbSig = signals.FirstOrDefault(s => string.Equals(s.SignalName, "Mission_Feedback", StringComparison.OrdinalIgnoreCase));

                if (agvSig != null && agvSig.NumericAddress > 0)
                {
                    await _monitorService.WriteHandshakeWordAsync(st.PlcId, st.StationId, "AGV_Transfer", agvSig.NumericAddress, agvTransferVal, ct).ConfigureAwait(false);
                }
                if (fbSig != null && fbSig.NumericAddress > 0)
                {
                    await _monitorService.WriteHandshakeWordAsync(st.PlcId, st.StationId, "Mission_Feedback", fbSig.NumericAddress, missionFeedbackVal, ct).ConfigureAwait(false);
                }
            }
        }

        public bool HasActiveWorkOnClose
        {
            get
            {
                return IsHandshakeRunning ||
                       (UnfinishedSessions != null && UnfinishedSessions.Count > 0);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _logger.EventLogged -= OnLoggerEventLogged;

            if (_handshakeCoordinator != null)
            {
                _handshakeCoordinator.StationHandshakeUpdated -= OnHandshakeStatusUpdated;
                _handshakeCoordinator.CreateTaskRejectedAlert -= OnCreateTaskRejectedAlert;
                _handshakeCoordinator.SafetyAlertRaised -= OnSafetyAlertRaised;
                _handshakeCoordinator.RequestLostDuringSessionAlert -= OnRequestLostDuringSessionAlert;
                _handshakeCoordinator.Dispose();
                _handshakeCoordinator = null;
            }

            if (_monitorService != null)
            {
                try
                {
                    Task.Run(() => _monitorService.StopPollingAllAsync()).Wait(1200);
                }
                catch { }
            }

            try
            {
                using (var cts = new CancellationTokenSource(2000))
                {
                    Task.Run(() => WriteShutdownFaultToAllConnectedPlcsAsync(cts.Token)).Wait(2200);
                }
            }
            catch
            {
                // Best-effort PLC shutdown write; never block window close.
            }

            if (_simRcsClient != null)
            {
                _simRcsClient.TaskUpdated -= OnSimTaskUpdated;
                _simRcsClient = null;
            }

            if (_rcsClient != null)
            {
                _rcsClient.Dispose();
                _rcsClient = null;
            }

            if (_callbackListener != null)
            {
                _callbackListener.StateChanged -= OnCallbackStateChanged;
                _callbackListener.Dispose();
                _callbackListener = null;
            }

            if (_monitorService != null)
            {
                _monitorService.PlcStatusUpdated -= OnMonitorPlcStatusUpdated;
                _monitorService.StationSnapshotUpdated -= OnMonitorStationSnapshotUpdated;
                _monitorService.IoValueChanged -= OnMonitorIoValueChanged;
                _monitorService.Dispose();
                _monitorService = null;
            }

            foreach (var client in _activeClients.Values)
            {
                client.Dispose();
            }

            _activeClients.Clear();
            _simClients.Clear();
            _sessionRepo.Dispose();
            _logger.Dispose();
        }
    }
}
