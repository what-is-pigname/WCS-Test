using System;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;
using MitsubishiMc.Client;

namespace AgvInterface.Infrastructure.Adapters
{
    /// <summary>
    /// Adapter wrapping MitsubishiMc.Client.McClient without modifying the original Demo assembly.
    /// Exposes 4 distinct PLC connection states and safe signed INT16 conversion.
    /// </summary>
    public class McPlcClientAdapter : IPlcClient
    {
        private readonly McClient _client;
        private readonly string _plcId;
        private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
        private string _lastErrorMessage;
        private bool _disposed;

        public string PlcId => _plcId;
        public PlcConnectionState ConnectionState => _connectionState;
        public bool IsTcpConnected => _client.IsConnected;
        public bool IsCommunicationHealthy => _client.IsHealthy && _connectionState == PlcConnectionState.Connected;
        public DateTime? LastSuccessfulIoUtc => _client.LastSuccessfulCommunicationUtc;
        public string LastErrorMessage => _lastErrorMessage;

        public event Action<string, PlcConnectionState, string> ConnectionStateChanged;

        public McPlcClientAdapter(PlcConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _plcId = config.PlcId;

            var settings = new McProtocolSettings
            {
                IpAddress = config.IpAddress,
                Port = config.Port,
                TimeoutMs = config.ConnectionTimeoutMs,
                NetworkNo = config.NetworkNo,
                PcNo = config.PcNo
            };

            _client = new McClient(settings);
        }

        public async Task ConnectAsync(CancellationToken ct = default(CancellationToken))
        {
            if (_disposed) throw new ObjectDisposedException(nameof(McPlcClientAdapter));
            if (_client.IsConnected && _connectionState == PlcConnectionState.Connected) return;

            SetState(PlcConnectionState.Reconnecting, null);
            try
            {
                await _client.ConnectAsync(ct).ConfigureAwait(false);
                SetState(PlcConnectionState.Connected, null);
            }
            catch (Exception ex)
            {
                SetState(PlcConnectionState.Disconnected, ex.Message);
                throw;
            }
        }

        public async Task DisconnectAsync()
        {
            if (_disposed) return;
            await Task.Run(() => _client.Disconnect()).ConfigureAwait(false);
            SetState(PlcConnectionState.Disconnected, null);
        }

        public async Task<PlcWordReadResult> ReadWordsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
        {
            McDeviceType dev;
            if (!TryParseDevice(deviceType, out dev))
                return new PlcWordReadResult { Success = false, ErrorMessage = "Unsupported device type: " + deviceType };

            var res = await _client.ReadWordsAsync(dev, startAddress, count, ct).ConfigureAwait(false);
            if (!res.Success)
            {
                SetState(PlcConnectionState.CommunicationError, res.ErrorMessage);
                return new PlcWordReadResult
                {
                    Success = false,
                    EndCode = res.EndCode,
                    ErrorMessage = res.ErrorMessage
                };
            }

            SetState(PlcConnectionState.Connected, null);
            int[] values = new int[res.WordValues.Length];
            for (int i = 0; i < res.WordValues.Length; i++)
            {
                values[i] = unchecked((short)res.WordValues[i]);
            }

            return new PlcWordReadResult
            {
                Success = true,
                EndCode = res.EndCode,
                Values = values
            };
        }

        public async Task<PlcBitReadResult> ReadBitsAsync(string deviceType, int startAddress, ushort count, CancellationToken ct = default(CancellationToken))
        {
            McDeviceType dev;
            if (!TryParseDevice(deviceType, out dev))
                return new PlcBitReadResult { Success = false, ErrorMessage = "Unsupported device type: " + deviceType };

            var res = await _client.ReadBitsAsync(dev, startAddress, count, ct).ConfigureAwait(false);
            if (!res.Success)
            {
                SetState(PlcConnectionState.CommunicationError, res.ErrorMessage);
                return new PlcBitReadResult
                {
                    Success = false,
                    EndCode = res.EndCode,
                    ErrorMessage = res.ErrorMessage
                };
            }

            SetState(PlcConnectionState.Connected, null);
            return new PlcBitReadResult
            {
                Success = true,
                EndCode = res.EndCode,
                Values = res.BitValues
            };
        }

        public Task<PlcWriteResult> WriteWordAsync(string deviceType, int address, int value, CancellationToken ct = default(CancellationToken))
        {
            return WriteWordsAsync(deviceType, address, new[] { value }, ct);
        }

        public async Task<PlcWriteResult> WriteWordsAsync(string deviceType, int startAddress, int[] values, CancellationToken ct = default(CancellationToken))
        {
            McDeviceType dev;
            if (!TryParseDevice(deviceType, out dev))
                return new PlcWriteResult { Success = false, ErrorMessage = "Unsupported device type: " + deviceType };
            if (values == null || values.Length == 0)
                return new PlcWriteResult { Success = false, ErrorMessage = "Write values cannot be empty." };

            McWriteResult res;
            if (dev == McDeviceType.M || dev == McDeviceType.Y)
            {
                bool[] bits = new bool[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    bits[i] = values[i] != 0;
                }
                res = await _client.WriteBitsAsync(dev, startAddress, bits, ct).ConfigureAwait(false);
            }
            else
            {
                ushort[] raw = new ushort[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    raw[i] = unchecked((ushort)(short)values[i]);
                }
                res = await _client.WriteWordsAsync(dev, startAddress, raw, ct).ConfigureAwait(false);
            }
            if (!res.Success)
            {
                SetState(PlcConnectionState.CommunicationError, res.ErrorMessage);
                return new PlcWriteResult
                {
                    Success = false,
                    EndCode = res.EndCode,
                    IsAmbiguous = res.IsAmbiguous,
                    ErrorMessage = res.ErrorMessage
                };
            }

            SetState(PlcConnectionState.Connected, null);
            return new PlcWriteResult
            {
                Success = true,
                EndCode = res.EndCode
            };
        }

        private void SetState(PlcConnectionState state, string error)
        {
            bool changed = _connectionState != state || !string.Equals(_lastErrorMessage, error, StringComparison.Ordinal);
            _connectionState = state;
            _lastErrorMessage = error;
            if (changed)
            {
                ConnectionStateChanged?.Invoke(_plcId, state, error);
            }
        }

        private static bool TryParseDevice(string deviceType, out McDeviceType device)
        {
            device = McDeviceType.D;
            if (string.IsNullOrWhiteSpace(deviceType)) return false;
            return Enum.TryParse(deviceType.Trim(), true, out device);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _client.Dispose();
        }
    }
}
