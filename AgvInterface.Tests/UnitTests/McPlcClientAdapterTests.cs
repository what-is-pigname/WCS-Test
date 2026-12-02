using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Infrastructure.Adapters;

namespace AgvInterface.Tests.UnitTests
{
    internal static class McPlcClientAdapterTests
    {
        public static void Run()
        {
            RunAsync().GetAwaiter().GetResult();
        }

        private static async Task RunAsync()
        {
            using (var server = new LoopbackMc3EServer())
            {
                int port = server.Start();

                // Populate signed & unsigned D registers matching real PLC station layout
                server.SetWord(1500, unchecked((ushort)(short)1));
                server.SetWord(1501, unchecked((ushort)(short)-123)); // signed INT16 negative check
                server.SetWord(1532, unchecked((ushort)(short)2));
                server.SetWord(1600, unchecked((ushort)(short)4));
                server.SetWord(1631, unchecked((ushort)(short)-32768));

                var config = new PlcConfig
                {
                    PlcId = "EF-G",
                    PlcName = "Test Loopback EF-G",
                    Protocol = "MC_3E_BINARY",
                    IpAddress = "127.0.0.1",
                    Port = port,
                    NetworkNo = 0,
                    PcNo = 0xFF,
                    ConnectionTimeoutMs = 400,
                    PollingIntervalMs = 200,
                    ReconnectDelayMs = 200,
                    Enable = true
                };

                using (var adapter = new McPlcClientAdapter(config))
                {
                    Assert(adapter.ConnectionState == PlcConnectionState.Disconnected, "Initial state must be Disconnected.");

                    await adapter.ConnectAsync();
                    Assert(adapter.ConnectionState == PlcConnectionState.Connected, "Expected Connected after ConnectAsync.");
                    Assert(adapter.IsTcpConnected, "Expected IsTcpConnected=true.");
                    Assert(adapter.IsCommunicationHealthy, "Expected IsCommunicationHealthy=true.");

                    // 1. Block read D1500..D1532 (33 words) including signed INT16 negative
                    var read1500 = await adapter.ReadWordsAsync("D", 1500, 33);
                    Assert(read1500.Success, "Read D1500..1532 failed: " + read1500.ErrorMessage);
                    Assert(read1500.Values.Length == 33, "Expected 33 words.");
                    Assert(read1500.Values[0] == 1, "Expected D1500 == 1.");
                    Assert(read1500.Values[1] == -123, "Expected D1501 == -123 signed INT16, got " + read1500.Values[1]);
                    Assert(read1500.Values[32] == 2, "Expected D1532 == 2.");

                    // 2. Block read D1600..D1631 (32 words) including -32768
                    var read1600 = await adapter.ReadWordsAsync("D", 1600, 32);
                    Assert(read1600.Success, "Read D1600..1631 failed: " + read1600.ErrorMessage);
                    Assert(read1600.Values[0] == 4, "Expected D1600 == 4.");
                    Assert(read1600.Values[31] == -32768, "Expected D1631 == -32768, got " + read1600.Values[31]);

                    // 3. Write signed INT16 & positive word
                    var writeOk = await adapter.WriteWordAsync("D", 1610, -45);
                    Assert(writeOk.Success, "Write D1610 failed: " + writeOk.ErrorMessage);
                    Assert((short)server.GetWord(1610) == -45, "Expected server D1610 == -45.");

                    // 4. PLC EndCode 0xC05B error handling
                    server.ForceEndCode = 0xC05B;
                    var endCodeRes = await adapter.ReadWordsAsync("D", 1500, 10);
                    Assert(!endCodeRes.Success && endCodeRes.EndCode == 0xC05B, "Expected EndCode 0xC05B failure.");
                    server.ForceEndCode = 0;

                    // 5. Timeout / broken communication transitions to CommunicationError & Write IsAmbiguous
                    server.SimulateDelayMs = 800; // > 400ms timeout
                    var timeoutRead = await adapter.ReadWordsAsync("D", 1500, 5);
                    Assert(!timeoutRead.Success, "Expected timeout read failure.");
                    Assert(adapter.ConnectionState == PlcConnectionState.CommunicationError,
                        "Expected CommunicationError on timeout, got " + adapter.ConnectionState);

                    // Reconnect cleanly, then test write timeout AFTER TCP send -> IsAmbiguous == true
                    server.SimulateDelayMs = 0;
                    await adapter.DisconnectAsync();
                    await adapter.ConnectAsync();
                    server.SimulateDelayMs = 800;

                    var timeoutWrite = await adapter.WriteWordAsync("D", 1600, 1);
                    Assert(!timeoutWrite.Success && timeoutWrite.IsAmbiguous,
                        "Expected write failure after TCP send to be marked IsAmbiguous on timeout.");

                    server.SimulateDelayMs = 0;
                    await adapter.DisconnectAsync();
                    Assert(adapter.ConnectionState == PlcConnectionState.Disconnected, "Expected Disconnected after DisconnectAsync.");
                }
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("McPlcClientAdapterTests failed: " + msg);
        }

        private sealed class LoopbackMc3EServer : IDisposable
        {
            private readonly ushort[] _d = new ushort[65536];
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private Task _acceptTask;

            public ushort ForceEndCode { get; set; }
            public int SimulateDelayMs { get; set; }

            public LoopbackMc3EServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
            }

            public int Start()
            {
                _listener.Start();
                int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
                return port;
            }

            public void SetWord(int address, ushort value) { _d[address] = value; }
            public ushort GetWord(int address) { return _d[address]; }

            private async Task AcceptLoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    var _ = Task.Run(() => HandleClientAsync(client, ct));
                }
            }

            private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    while (!ct.IsCancellationRequested)
                    {
                        byte[] header = await ReadExactAsync(stream, 9, ct).ConfigureAwait(false);
                        if (header == null) break;

                        int reqLen = header[7] | (header[8] << 8);
                        byte[] body = await ReadExactAsync(stream, reqLen, ct).ConfigureAwait(false);
                        if (body == null) break;

                        if (SimulateDelayMs > 0)
                        {
                            await Task.Delay(SimulateDelayMs, ct).ConfigureAwait(false);
                        }

                        ushort command = (ushort)(body[2] | (body[3] << 8));
                        int headAddr = body[6] | (body[7] << 8) | (body[8] << 16);
                        int points = body[10] | (body[11] << 8);

                        byte[] resp;
                        if (ForceEndCode != 0)
                        {
                            resp = BuildResponse(header, ForceEndCode, new byte[0]);
                        }
                        else if (command == 0x0401)
                        {
                            byte[] data = new byte[points * 2];
                            for (int i = 0; i < points; i++)
                            {
                                ushort w = _d[headAddr + i];
                                data[i * 2] = (byte)(w & 0xFF);
                                data[i * 2 + 1] = (byte)((w >> 8) & 0xFF);
                            }
                            resp = BuildResponse(header, 0, data);
                        }
                        else if (command == 0x1401)
                        {
                            for (int i = 0; i < points; i++)
                            {
                                ushort w = (ushort)(body[12 + i * 2] | (body[12 + i * 2 + 1] << 8));
                                _d[headAddr + i] = w;
                            }
                            resp = BuildResponse(header, 0, new byte[0]);
                        }
                        else
                        {
                            resp = BuildResponse(header, 0xC059, new byte[0]);
                        }

                        await stream.WriteAsync(resp, 0, resp.Length, ct).ConfigureAwait(false);
                    }
                }
            }

            private static byte[] BuildResponse(byte[] reqHeader, ushort endCode, byte[] data)
            {
                int respLen = 2 + data.Length;
                byte[] buf = new byte[9 + respLen];
                buf[0] = 0xD0;
                buf[1] = 0x00;
                buf[2] = reqHeader[2];
                buf[3] = reqHeader[3];
                buf[4] = reqHeader[4];
                buf[5] = reqHeader[5];
                buf[6] = reqHeader[6];
                buf[7] = (byte)(respLen & 0xFF);
                buf[8] = (byte)((respLen >> 8) & 0xFF);
                buf[9] = (byte)(endCode & 0xFF);
                buf[10] = (byte)((endCode >> 8) & 0xFF);
                if (data.Length > 0)
                {
                    Buffer.BlockCopy(data, 0, buf, 11, data.Length);
                }
                return buf;
            }

            private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken ct)
            {
                byte[] buf = new byte[count];
                int offset = 0;
                while (offset < count)
                {
                    int read = await stream.ReadAsync(buf, offset, count - offset, ct).ConfigureAwait(false);
                    if (read == 0) return null;
                    offset += read;
                }
                return buf;
            }

            public void Dispose()
            {
                _cts.Cancel();
                try { _listener.Stop(); } catch { }
                try { _acceptTask?.Wait(500); } catch { }
                _cts.Dispose();
            }
        }
    }
}
