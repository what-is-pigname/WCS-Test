using System;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Simulation
{
    /// <summary>
    /// Isolated in-memory PLC simulator for one physical PLC (EF-G or A2).
    /// Supports fault injection (disconnect, delay/timeout, EndCode, ambiguous write)
    /// and direct register manipulation from the WPF Simulation UI or automated tests.
    /// </summary>
    public class SimulatedPlcClient : IPlcClient
    {
        private readonly object _memLock = new object();
        private readonly int[] _d = new int[65536];
        private readonly int[] _w = new int[65536];
        private readonly bool[] _m = new bool[65536];
        private bool _isConnected;
        private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
        private DateTime? _lastSuccessUtc;
        private string _lastError;
        private bool _disposed;

        public string PlcId { get; }
        public PlcConnectionState ConnectionState => _connectionState;
        public bool IsTcpConnected => _isConnected && !_disposed;
        public bool IsCommunicationHealthy => IsTcpConnected && _connectionState == PlcConnectionState.Connected;
        public DateTime? LastSuccessfulIoUtc => _lastSuccessUtc;
        public string LastErrorMessage => _lastError;

        // Fault Injection properties for Simulation & Tests
        public bool SimulateConnectionFailure { get; set; }
        public bool SimulateTimeoutOnIo { get; set; }
        public bool SimulateAmbiguousWrite { get; set; }
        public ushort ForceEndCode { get; set; }
        public int SimulatedLatencyMs { get; set; }

        public event Action<string, PlcConnectionState, string> ConnectionStateChanged;

        public SimulatedPlcClient(string plcId)
        {
            PlcId = plcId ?? throw new ArgumentNullException(nameof(plcId));
        }

        public async Task ConnectAsync(CancellationToken ct = default(CancellationToken))
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SimulatedPlcClient));
            SetState(PlcConnectionState.Reconnecting, null);

            if (SimulatedLatencyMs > 0)
                await Task.Delay(SimulatedLatencyMs, ct).ConfigureAwait(false);

            if (SimulateConnectionFailure)
            {
                _isConnected = false;
                string err = "Simulated connection failure to PLC " + PlcId + ".";
                SetState(PlcConnectionState.Disconnected, err);
                throw new InvalidOperationException(err);
            }

            _isConnected = true;
            SetState(PlcConnectionState.Connected, null);
        }

        public Task DisconnectAsync()
        {
            _isConnected = false;
            SetState(PlcConnectionState.Disconnected, null);
            return Task.FromResult(0);
        }

        public async Task<PlcWordReadResult> ReadWordsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
        {
            if (!IsTcpConnected)
            {
                SetState(PlcConnectionState.Disconnected, "Simulated PLC " + PlcId + " is not connected.");
                return new PlcWordReadResult { Success = false, ErrorMessage = _lastError };
            }

            if (SimulatedLatencyMs > 0)
                await Task.Delay(SimulatedLatencyMs, ct).ConfigureAwait(false);

            if (SimulateTimeoutOnIo)
            {
                _isConnected = false;
                SetState(PlcConnectionState.CommunicationError, "Simulated read timeout on PLC " + PlcId + ".");
                return new PlcWordReadResult { Success = false, ErrorMessage = _lastError };
            }

            if (ForceEndCode != 0)
            {
                SetState(PlcConnectionState.CommunicationError, "Simulated EndCode 0x" + ForceEndCode.ToString("X4"));
                return new PlcWordReadResult { Success = false, EndCode = ForceEndCode, ErrorMessage = _lastError };
            }

            int[] bank = ResolveWordBank(deviceType);
            if (bank == null || startAddress < 0 || startAddress + count > bank.Length)
            {
                SetState(PlcConnectionState.CommunicationError, "Address out of range: " + deviceType + startAddress);
                return new PlcWordReadResult { Success = false, EndCode = 0xC05B, ErrorMessage = _lastError };
            }

            int[] values = new int[count];
            lock (_memLock)
            {
                Array.Copy(bank, startAddress, values, 0, count);
            }

            _lastSuccessUtc = DateTime.UtcNow;
            SetState(PlcConnectionState.Connected, null);
            return new PlcWordReadResult { Success = true, Values = values };
        }

        public async Task<PlcBitReadResult> ReadBitsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
        {
            if (!IsTcpConnected)
                return new PlcBitReadResult { Success = false, ErrorMessage = "Simulated PLC " + PlcId + " is not connected." };

            if (SimulatedLatencyMs > 0)
                await Task.Delay(SimulatedLatencyMs, ct).ConfigureAwait(false);

            if (!string.Equals(deviceType, "M", StringComparison.OrdinalIgnoreCase) || startAddress < 0 || startAddress + count > _m.Length)
                return new PlcBitReadResult { Success = false, EndCode = 0xC05B, ErrorMessage = "Invalid bit range." };

            bool[] bits = new bool[count];
            lock (_memLock)
            {
                Array.Copy(_m, startAddress, bits, 0, count);
            }
            _lastSuccessUtc = DateTime.UtcNow;
            SetState(PlcConnectionState.Connected, null);
            return new PlcBitReadResult { Success = true, Values = bits };
        }

        public Task<PlcWriteResult> WriteWordAsync(string deviceType, int address, int value, CancellationToken ct = default(CancellationToken))
        {
            return WriteWordsAsync(deviceType, address, new[] { value }, ct);
        }

        public async Task<PlcWriteResult> WriteWordsAsync(string deviceType, int startAddress, int[] values, CancellationToken ct = default(CancellationToken))
        {
            if (!IsTcpConnected)
                return new PlcWriteResult { Success = false, ErrorMessage = "Simulated PLC " + PlcId + " is not connected." };

            if (string.Equals(deviceType, "X", StringComparison.OrdinalIgnoreCase))
                return new PlcWriteResult { Success = false, ErrorMessage = "Hardware input X cannot be written." };

            if (SimulatedLatencyMs > 0)
                await Task.Delay(SimulatedLatencyMs, ct).ConfigureAwait(false);

            int[] bank = ResolveWordBank(deviceType);
            if (bank == null || values == null || startAddress < 0 || startAddress + values.Length > bank.Length)
                return new PlcWriteResult { Success = false, EndCode = 0xC05B, ErrorMessage = "Invalid write address." };

            if (SimulateAmbiguousWrite)
            {
                // Simulates PLC executing the write before response drops
                lock (_memLock)
                {
                    Array.Copy(values, 0, bank, startAddress, values.Length);
                }
                _isConnected = false;
                SetState(PlcConnectionState.CommunicationError, "Simulated ambiguous write timeout.");
                return new PlcWriteResult { Success = false, IsAmbiguous = true, ErrorMessage = _lastError };
            }

            if (ForceEndCode != 0)
            {
                SetState(PlcConnectionState.CommunicationError, "Simulated EndCode 0x" + ForceEndCode.ToString("X4"));
                return new PlcWriteResult { Success = false, EndCode = ForceEndCode, ErrorMessage = _lastError };
            }

            lock (_memLock)
            {
                Array.Copy(values, 0, bank, startAddress, values.Length);
            }

            _lastSuccessUtc = DateTime.UtcNow;
            SetState(PlcConnectionState.Connected, null);
            return new PlcWriteResult { Success = true };
        }

        // Direct simulation helpers for UI & Tests (bypass communication latency/locks)
        public void SetSimulatedWord(int address, int value)
        {
            lock (_memLock)
            {
                if (address >= 0 && address < _d.Length)
                    _d[address] = value;
            }
        }

        public int GetSimulatedWord(int address)
        {
            lock (_memLock)
            {
                return (address >= 0 && address < _d.Length) ? _d[address] : 0;
            }
        }

        private int[] ResolveWordBank(string deviceType)
        {
            if (string.Equals(deviceType, "D", StringComparison.OrdinalIgnoreCase)) return _d;
            if (string.Equals(deviceType, "W", StringComparison.OrdinalIgnoreCase)) return _w;
            return null;
        }

        private void SetState(PlcConnectionState state, string error)
        {
            bool changed = _connectionState != state || !string.Equals(_lastError, error, StringComparison.Ordinal);
            _connectionState = state;
            _lastError = error;
            if (changed)
                ConnectionStateChanged?.Invoke(PlcId, state, error);
        }

        public void Dispose()
        {
            _disposed = true;
            _isConnected = false;
        }
    }
}
