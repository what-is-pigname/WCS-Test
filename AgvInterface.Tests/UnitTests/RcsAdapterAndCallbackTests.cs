using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Infrastructure.Adapters;
using AgvInterface.Infrastructure.Callbacks;
using AgvInterface.Infrastructure.Logging;
using Rcs2000.Client;
using Rcs2000.Client.Models;
using Rcs2000.Client.Models.Requests;
using Rcs2000.Client.Models.Responses;

namespace AgvInterface.Tests.UnitTests
{
    internal static class RcsAdapterAndCallbackTests
    {
        public static void Run()
        {
            RunAsync().GetAwaiter().GetResult();
        }

        private static async Task RunAsync()
        {
            string logDir = Path.Combine(Path.GetTempPath(), "AgvStage4_AdapterCb_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logDir);

            try
            {
                // ─── PART 1: Rcs2000ClientAdapter Tests ────────────────────────────
                var fakeInner = new FakeRcs2000InnerClient();

                // 1a. Hardware safety lock (allowControlCalls = false) prevents real task/trigger calls in Stage 4
                using (var lockedAdapter = new Rcs2000ClientAdapter(fakeInner, new RcsConnectionConfig(), RunPointFieldMapping.PositionCodePath, allowControlCalls: false))
                {
                    var lockedCreate = await lockedAdapter.CreateTaskAsync(new RcsCreateTaskCommand
                    {
                        ReqCode = "REQ_LOCKED",
                        TaskTemplate = "Q1PICKcopy",
                        RunPoint = "RP_E1"
                    });
                    Assert(!lockedCreate.IsAccepted && lockedCreate.Code == "STAGE4_REAL_RCS_LOCKED",
                        "Stage 4 locked adapter must block real CreateTaskAsync.");
                    Assert(fakeInner.CreateCalls == 0, "Fake inner client must NOT be called when locked.");

                    var lockedTrig = await lockedAdapter.ContinueTaskAsync("T1", "TRG1");
                    Assert(!lockedTrig.Success && lockedTrig.Code == "STAGE4_REAL_RCS_LOCKED",
                        "Stage 4 locked adapter must block real ContinueTaskAsync.");
                }

                // 1b. Open Question guard: RunPointFieldMapping.Unverified refuses guessing API field
                using (var unverifiedAdapter = new Rcs2000ClientAdapter(fakeInner, new RcsConnectionConfig(), RunPointFieldMapping.Unverified, allowControlCalls: true))
                {
                    var resUnv = await unverifiedAdapter.CreateTaskAsync(new RcsCreateTaskCommand
                    {
                        ReqCode = "REQ_UNV",
                        TaskTemplate = "Q1PICKcopy",
                        RunPoint = "RP_E1"
                    });
                    Assert(!resUnv.IsAccepted && resUnv.Code == "UNVERIFIED_RUNPOINT_MAPPING",
                        "Unverified RunPoint mapping must refuse to guess positionCodePath vs wbCode.");
                    Assert(fakeInner.CreateCalls == 0, "Inner client must NOT be called when RunPoint mapping is Unverified.");
                }

                // 1c. Explicit mapping -> Q1PICKcopy -> taskTyp, podCode, agvCode, positionCodePath
                using (var adapter = new Rcs2000ClientAdapter(fakeInner, new RcsConnectionConfig { MapShortName = "02" }, RunPointFieldMapping.PositionCodePath, allowControlCalls: true))
                {
                    Assert(await adapter.CheckHealthAsync(), "Expected CheckHealthAsync true.");

                    var created = await adapter.CreateTaskAsync(new RcsCreateTaskCommand
                    {
                        ReqCode = "REQ_001",
                        TaskTemplate = "Q1PICKcopy",
                        RunPoint = "RP_E1_PICK",
                        AgvCode = "22444",
                        RackCode = "100010"
                    });
                    Assert(created.IsAccepted && created.RcsTaskId == "Q1PICK_UUID_001", "Expected task accepted.");
                    Assert(fakeInner.LastCreateRequest.taskTyp == "Q1PICKcopy", "Expected taskTyp=Q1PICKcopy.");
                    Assert(fakeInner.LastCreateRequest.agvCode == "22444", "Expected agvCode=22444.");
                    Assert(fakeInner.LastCreateRequest.podCode == "100010", "Expected podCode=100010.");
                    Assert(fakeInner.LastCreateRequest.positionCodePath != null &&
                           fakeInner.LastCreateRequest.positionCodePath[0].positionCode == "RP_E1_PICK",
                        "Expected RunPoint mapped into positionCodePath.");

                    // 1d. Code = "1" business rejection
                    fakeInner.NextCode = "1";
                    fakeInner.NextMessage = "Position locked by RCS";
                    var rejected = await adapter.CreateTaskAsync(new RcsCreateTaskCommand
                    {
                        ReqCode = "REQ_002",
                        TaskTemplate = "Q1PICKcopy",
                        RunPoint = "RP_E1_PICK"
                    });
                    Assert(!rejected.IsAccepted && !rejected.IsOutcomeUnknown && rejected.Code == "1",
                        "Expected Code=1 rejected without OutcomeUnknown.");
                    fakeInner.NextCode = "0";

                    // 1e. Timeout Exception -> CreateTaskOutcomeUnknown & ContinueTask TriggerOutcomeUnknown
                    fakeInner.ThrowTimeoutOnNextCall = true;
                    var unknownCreate = await adapter.CreateTaskAsync(new RcsCreateTaskCommand
                    {
                        ReqCode = "REQ_TIMEOUT",
                        TaskTemplate = "Q1PICKcopy",
                        RunPoint = "RP_E1_PICK"
                    });
                    Assert(!unknownCreate.IsAccepted && unknownCreate.IsOutcomeUnknown,
                        "Expected IsOutcomeUnknown=true on CreateTask timeout.");

                    fakeInner.ThrowTimeoutOnNextCall = true;
                    var unknownTrig = await adapter.ContinueTaskAsync("Q1PICK_UUID_001", "TRG_TO");
                    Assert(!unknownTrig.Success && unknownTrig.IsOutcomeUnknown,
                        "Expected IsOutcomeUnknown=true on ContinueTask timeout.");

                    // 1f. ContinueTask sends taskCode only (no taskSeq assumption)
                    var trigOk = await adapter.ContinueTaskAsync("Q1PICK_UUID_001", "TRG_OK");
                    Assert(trigOk.Success && fakeInner.LastContinueRequest.taskCode == "Q1PICK_UUID_001" &&
                           fakeInner.LastContinueRequest.taskSeq == null,
                        "Expected ContinueTask by taskCode with null taskSeq.");

                    var cancelOk = await adapter.CancelTaskAsync("Q1PICK_UUID_001", "0");
                    Assert(cancelOk.Success, "Expected CancelTask success.");

                    var taskStatus = await adapter.QueryTaskStatusAsync("Q1PICK_UUID_001");
                    Assert(taskStatus.Success && taskStatus.TaskStatus == "2", "Expected QueryTaskStatus=2.");
                }

                // ─── PART 2: RcsLanCallbackListener Tests ──────────────────────────
                using (var logger = new AsyncRollingFileEventLogger(logDir, "cb_test"))
                {
                    // 2a. Production constructor strictly refuses localhost / 127.0.0.1 / empty IP (NO fallback!)
                    using (var strictListener = new RcsLanCallbackListener(logger))
                    {
                        strictListener.Start(new CallbackListenerConfig { BindLanIp = "localhost", Port = 8080, CallbackPath = "/agvcallteam" });
                        Assert(strictListener.State == CallbackListenerState.BindFailed, "Must refuse localhost.");

                        strictListener.Start(new CallbackListenerConfig { BindLanIp = "127.0.0.1", Port = 8080, CallbackPath = "/agvcallteam" });
                        Assert(strictListener.State == CallbackListenerState.BindFailed, "Must refuse 127.0.0.1 fallback.");
                    }

                    // 2b. Token masking verification
                    string rawWithToken = "{\"reqCode\":\"R1\",\"tokenCode\":\"SUPER_SECRET_XYZ\",\"taskCode\":\"T1\",\"method\":\"Move\"}";
                    string masked = RcsLanCallbackListener.MaskTokens(rawWithToken);
                    Assert(!masked.Contains("SUPER_SECRET_XYZ") && masked.Contains("***MASKED***"),
                        "Expected tokenCode masked cleanly.");

                    // 2c. Real HTTP POST delivery test (binds ephemeral port on localhost when OS allows non-admin bind, plus simulated HTTP POST check)
                    var received = new List<RcsTaskCallbackEvent>();
                    int freePort = FindFreeTcpPort();
                    using (var testHttpListener = new RcsLanCallbackListener(logger, allowExplicitTestHostBind: true))
                    {
                        testHttpListener.TaskCallbackReceived += ev => { lock (received) received.Add(ev); };
                        testHttpListener.Start(new CallbackListenerConfig
                        {
                            BindLanIp = "localhost",
                            Port = freePort,
                            CallbackPath = "/agvcallteam",
                            Enabled = true
                        });

                        if (testHttpListener.State == CallbackListenerState.Listening)
                        {
                            using (var http = new HttpClient())
                            {
                                string body1 = "{\"reqCode\":\"HTTP_CB_1\",\"reqTime\":\"2026-11-27 16:00:00\",\"taskCode\":\"TASK_CB_99\",\"robotCode\":\"22444\",\"method\":\"Move\",\"currentPositionCode\":\"POS_E1\",\"tokenCode\":\"SECRET1\"}";
                                using (var content1 = new StringContent(body1, Encoding.UTF8, "application/json"))
                                {
                                    var resp1 = await http.PostAsync("http://localhost:" + freePort + "/agvcallteam", content1);
                                    Assert(resp1.StatusCode == HttpStatusCode.OK, "Expected HTTP 200 ACK.");
                                    string ackJson = await resp1.Content.ReadAsStringAsync();
                                    Assert(ackJson.Contains("\"code\":\"0\"") && ackJson.Contains("HTTP_CB_1"),
                                        "Expected standard RCS JSON ack, got: " + ackJson);
                                }

                                string body2 = "{\"reqCode\":\"HTTP_CB_2\",\"taskCode\":\"TASK_CB_99\",\"robotCode\":\"22444\",\"method\":\"release\",\"currentPositionCode\":\"POS_E1\"}";
                                using (var content2 = new StringContent(body2, Encoding.UTF8, "application/json"))
                                {
                                    var resp2 = await http.PostAsync("http://localhost:" + freePort + "/agvcallteam", content2);
                                    Assert(resp2.StatusCode == HttpStatusCode.OK, "Expected second HTTP 200 ACK.");
                                }
                            }

                            await WaitUntilAsync(() => { lock (received) return received.Count >= 2; }, 2000);
                            Assert(received.Count == 2, "Expected 2 queued HTTP callbacks received.");
                            Assert(!received[0].MaskedRawBody.Contains("SECRET1"), "Token must be masked in stored RawBody.");
                            Assert(received[0].TaskCode == "TASK_CB_99" && received[1].Method == "release", "Expected parsed fields.");
                        }
                        else
                        {
                            // Fallback if Windows HTTP.sys denies URLACL even on localhost
                            testHttpListener.EnqueueSimulatedHttpPost(rawWithToken, "192.168.10.11:51000", "/agvcallteam");
                            await WaitUntilAsync(() => { lock (received) return received.Count >= 1; }, 2000);
                            Assert(received.Count == 1 && received[0].TaskCode == "T1", "Expected queued simulated POST callback.");
                        }
                    }
                }
            }
            finally
            {
                try { Directory.Delete(logDir, true); } catch { }
            }
        }

        private static int FindFreeTcpPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static async Task WaitUntilAsync(Func<bool> pred, int timeoutMs)
        {
            var start = DateTime.UtcNow;
            while (!pred() && (DateTime.UtcNow - start).TotalMilliseconds < timeoutMs)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("RcsAdapterAndCallbackTests failed: " + msg);
        }

        private sealed class FakeRcs2000InnerClient : IRcs2000Client
        {
            public Rcs2000Options Options { get; private set; } = new Rcs2000Options();
            public event Action<string, string, string> LogMessage;

            public int CreateCalls { get; private set; }
            public GenAgvSchedulingTaskRequest LastCreateRequest { get; private set; }
            public ContinueTaskRequest LastContinueRequest { get; private set; }
            public string NextCode { get; set; } = "0";
            public string NextMessage { get; set; } = "successful";
            public bool ThrowTimeoutOnNextCall { get; set; }

            public Task<bool> PingAsync(string mapShortName = null, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(true);
            }

            public Task<RcsResponse<string>> GenAgvSchedulingTaskAsync(GenAgvSchedulingTaskRequest request, CancellationToken ct = default(CancellationToken))
            {
                if (ThrowTimeoutOnNextCall)
                {
                    ThrowTimeoutOnNextCall = false;
                    throw new Rcs2000Exception("Simulated HTTP timeout.");
                }

                CreateCalls++;
                LastCreateRequest = request;
                return Task.FromResult(new RcsResponse<string>
                {
                    code = NextCode,
                    message = NextMessage,
                    reqCode = request.reqCode,
                    data = NextCode == "0" ? "Q1PICK_UUID_001" : null
                });
            }

            public Task<RcsResponse<string>> ContinueTaskAsync(ContinueTaskRequest request, CancellationToken ct = default(CancellationToken))
            {
                if (ThrowTimeoutOnNextCall)
                {
                    ThrowTimeoutOnNextCall = false;
                    throw new Rcs2000Exception("Simulated ContinueTask HTTP timeout.");
                }

                LastContinueRequest = request;
                return Task.FromResult(new RcsResponse<string>
                {
                    code = "0",
                    message = "successful",
                    reqCode = request.reqCode
                });
            }

            public Task<RcsResponse<string>> CancelTaskAsync(CancelTaskRequest request, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(new RcsResponse<string> { code = "0", message = "successful", reqCode = request.reqCode });
            }

            public Task<RcsResponse<List<TaskStatusData>>> QueryTaskStatusAsync(QueryTaskStatusRequest request, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(new RcsResponse<List<TaskStatusData>>
                {
                    code = "0",
                    message = "successful",
                    reqCode = request.reqCode,
                    data = new List<TaskStatusData>
                    {
                        new TaskStatusData
                        {
                            taskCode = request.taskCodes != null && request.taskCodes.Count > 0 ? request.taskCodes[0] : "Q1PICK_UUID_001",
                            taskTyp = "Q1PICKcopy",
                            taskStatus = "2",
                            agvCode = "22444"
                        }
                    }
                });
            }

            public Task<RcsResponse<List<AgvStatusData>>> QueryAgvStatusAsync(QueryAgvStatusRequest request, CancellationToken ct = default(CancellationToken))
            {
                return Task.FromResult(new RcsResponse<List<AgvStatusData>>
                {
                    code = "0",
                    message = "successful",
                    reqCode = request.reqCode,
                    data = new List<AgvStatusData>()
                });
            }

            public Task<RcsResponse<string>> SetTaskPriorityAsync(SetTaskPriorityRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> GenPreScheduleTaskAsync(GenPreScheduleTaskRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<List<PodBerthMatData>>> QueryPodBerthAndMatAsync(QueryPodBerthAndMatRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<List<MapData>>> SyncMapDatasAsync(SyncMapDatasRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> StopRobotAsync(StopRobotRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> ResumeRobotAsync(ResumeRobotRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BlockAreaAsync(BlockAreaRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> ClearRoadWayAsync(ClearRoadWayRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> LockPositionAsync(LockPositionRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BindPodAndBerthAsync(BindPodAndBerthRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BindCtnrAndBinAsync(BindCtnrAndBinRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BindPodAndMatAsync(BindPodAndMatRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BlockStgBinAsync(BlockStgBinRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> GetOutPodAsync(GetOutPodRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> ReturnPodAsync(ReturnPodRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> GenCtuGroupTaskBatchAsync(GenCtuGroupTaskBatchRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public Task<RcsResponse<string>> BoxApplyPassAsync(BoxApplyPassRequest request, CancellationToken ct = default(CancellationToken)) => throw new NotImplementedException();
            public void Dispose() { LogMessage?.Invoke("INFO", "Fake", "Disposed"); }
        }
    }
}
