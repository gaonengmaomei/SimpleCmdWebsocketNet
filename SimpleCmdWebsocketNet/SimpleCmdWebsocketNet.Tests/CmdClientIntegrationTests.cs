using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleCmdWebsocketNet.Tests
{
    public class CmdClientIntegrationTests
    {
        /// <summary>
        /// 测试协议格式： "cmd|reqId|payload"（reqId 可为空）
        /// </summary>
        private static MessageParseResult ParsePipeMessage(byte[] data)
        {
            var text = Encoding.UTF8.GetString(data);
            var parts = text.Split('|');
            if (parts.Length < 3)
                return null;

            return new MessageParseResult
            {
                Name = parts[0],
                RequestId = string.IsNullOrEmpty(parts[1]) ? null : parts[1],
                Data = parts[2]
            };
        }

        private static byte[] EncodePipeMessage(string cmd, string reqId, string payload)
        {
            return Encoding.UTF8.GetBytes($"{cmd}|{reqId ?? string.Empty}|{payload}");
        }

        [Fact]
        public async Task SendAndWaitAsync_BinaryAndTextFrames_ShouldRoundTripAndVerifyOriginHeader()
        {
            var capturedOriginTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            WebSocketMessageType lastServerReceivedType = WebSocketMessageType.Close;

            await using var server = new TestWebSocketServer(async (ws, _, headers, ct) =>
            {
                headers.TryGetValue("Origin", out var origin);
                capturedOriginTcs.TrySetResult(origin);

                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var msg = await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                    if (msg == null) break;

                    lastServerReceivedType = msg.Value.Type;
                    await ws.SendAsync(new ArraySegment<byte>(msg.Value.Data), msg.Value.Type, true, ct);
                }
            });

            var observedTypes = new ConcurrentQueue<WebSocketMessageType>();
            var disconnectedTcs = new TaskCompletionSource<CmdClientClosedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = new CmdClient();
            client.OnDisconnected += args => disconnectedTcs.TrySetResult(args);

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParserWithType = (bytes, type) =>
                {
                    observedTypes.Enqueue(type);
                    return ParsePipeMessage(bytes);
                }
            });

            Assert.True(client.IsConnected);
            var capturedOrigin = await capturedOriginTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal($"http://127.0.0.1:{server.Port}", capturedOrigin);

            // Binary 帧
            var binRes = await client.SendAndWaitAsync<string>("echo", EncodePipeMessage("echo", null, "hello-bin"));
            Assert.Equal("hello-bin", binRes);
            Assert.Equal(WebSocketMessageType.Binary, lastServerReceivedType);

            // Text 帧
            var textRes = await client.SendTextAndWaitAsync<string>("echo", "echo||hello-text");
            Assert.Equal("hello-text", textRes);
            Assert.Equal(WebSocketMessageType.Text, lastServerReceivedType);

            Assert.Equal(new[] { WebSocketMessageType.Binary, WebSocketMessageType.Text }, observedTypes.ToArray());

            await client.CloseAsync();
            Assert.False(client.IsConnected);

            var closeArgs = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(closeArgs.IsClientInitiated);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, closeArgs.CloseStatus);
        }

        [Fact]
        public async Task HandleAsync_And_PendingPriorityOverHandle_ShouldWorkCorrectly()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                // 连续推送两条同指令消息：第一条应被 WaitHandleAsync 拦截，第二条进入 HandleAsync
                await ws.SendAsync(new ArraySegment<byte>(EncodePipeMessage("event", null, "first-intercepted")), WebSocketMessageType.Binary, true, ct);
                await ws.SendAsync(new ArraySegment<byte>(EncodePipeMessage("event", null, "second-handled")), WebSocketMessageType.Binary, true, ct);
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            var handledTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new CmdClient();

            client.HandleAsync<string>("event", async payload =>
            {
                await Task.Delay(10);
                handledTcs.TrySetResult(payload);
            });

            var waitFirst = client.WaitHandleAsync<string>("event", timeoutMs: 3000);

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            Assert.Equal("first-intercepted", await waitFirst);
            Assert.Equal("second-handled", await handledTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(client.Unhandle("event"));
            Assert.False(client.Unhandle("event"));
        }

        [Fact]
        public async Task SendAndWaitAsync_DuplicateRequestId_ShouldThrowInvalidOperationException()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                await Task.Delay(2000, ct);
            });

            using var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var first = client.SendTextAndWaitAsync<string>("dup", "dup|same-id|1", timeoutMs: 3000, requestId: "same-id");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.SendTextAndWaitAsync<string>("dup", "dup|same-id|2", timeoutMs: 3000, requestId: "same-id"));

            client.UnWaitHandle("dup", requestId: "same-id");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }

        [Fact]
        public async Task ConnectAsync_TwiceOrAfterFailure_ShouldThrowInvalidOperationException()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            var options = new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            };

            await client.ConnectAsync(options);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(options));

            await client.CloseAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(options));
        }

        [Fact]
        public async Task SendAndWaitAsync_ConcurrentSameCommand_WithoutRequestId_ShouldMatchFifoWithoutRemovingEachOther()
        {
            var received = new ConcurrentQueue<byte[]>();
            var twoReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                // 先收齐两条请求，再依次回复
                for (int i = 0; i < 2; i++)
                {
                    var msg = await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                    if (msg == null) return;
                    received.Enqueue(msg.Value.Data);
                }

                twoReceived.TrySetResult(true);

                // 等待第一条超时前先回两条（顺序返回）
                while (received.TryDequeue(out var item))
                {
                    await ws.SendAsync(new ArraySegment<byte>(item), WebSocketMessageType.Binary, true, ct);
                }

                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var t1 = client.SendAndWaitAsync<string>("get", EncodePipeMessage("get", null, "first"), timeoutMs: 3000);
            var t2 = client.SendAndWaitAsync<string>("get", EncodePipeMessage("get", null, "second"), timeoutMs: 3000);

            await twoReceived.Task;
            var results = await Task.WhenAll(t1, t2);

            Assert.Equal("first", results[0]);
            Assert.Equal("second", results[1]);
        }

        [Fact]
        public async Task SendAndWaitAsync_ConcurrentSameCommand_WithRequestId_ShouldMatchOutOfOrder()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                var first = await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                var second = await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                if (first == null || second == null) return;

                // 故意倒序回复：先回 second，再回 first
                await ws.SendAsync(new ArraySegment<byte>(second.Value.Data), WebSocketMessageType.Text, true, ct);
                await ws.SendAsync(new ArraySegment<byte>(first.Value.Data), WebSocketMessageType.Text, true, ct);

                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var t1 = client.SendTextAndWaitAsync<string>("query", "query|req-1|answer-1", requestId: "req-1");
            var t2 = client.SendTextAndWaitAsync<string>("query", "query|req-2|answer-2", requestId: "req-2");

            var results = await Task.WhenAll(t1, t2);
            Assert.Equal("answer-1", results[0]);
            Assert.Equal("answer-2", results[1]);
        }

        [Fact]
        public async Task SendAndWaitAsync_FirstTimeout_ShouldNotRemoveSecondWaiter()
        {
            var serverReadyToReplySecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);

                await serverReadyToReplySecond.Task;
                var reply = EncodePipeMessage("slow", null, "for-second");
                await ws.SendAsync(new ArraySegment<byte>(reply), WebSocketMessageType.Binary, true, ct);

                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var t1 = client.SendAndWaitAsync<string>("slow", EncodePipeMessage("slow", null, "1"), timeoutMs: 120);
            var t2 = client.SendAndWaitAsync<string>("slow", EncodePipeMessage("slow", null, "2"), timeoutMs: 3000);

            await Assert.ThrowsAsync<TimeoutException>(() => t1);

            // 第一个超时退出 finally 后，不应把第二个等待项误删
            serverReadyToReplySecond.TrySetResult(true);
            var r2 = await t2;
            Assert.Equal("for-second", r2);
        }

        [Fact]
        public async Task Handle_ShouldPreserveOrder_AndSurviveHandlerOrErrorCallbackExceptions()
        {
            const int count = 20;

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                for (int i = 0; i < count; i++)
                {
                    var payload = EncodePipeMessage("push", null, i.ToString());
                    await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, ct);
                }

                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            var received = new List<int>();
            var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int errorCount = 0;

            using var client = new CmdClient();
            client.OnError += _ =>
            {
                Interlocked.Increment(ref errorCount);
                throw new Exception("订阅者自身抛出的异常也不应导致消费循环崩溃");
            };

            client.Handle<string>("push", msg =>
            {
                int v = int.Parse(msg);
                received.Add(v);
                if (v == 5)
                    throw new InvalidOperationException("模拟业务处理器异常");

                if (received.Count == count)
                    allDone.TrySetResult(true);
            });

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                PreserveMessageOrder = true,
                MessageParser = ParsePipeMessage
            });

            var completed = await Task.WhenAny(allDone.Task, Task.Delay(5000));
            Assert.Same(allDone.Task, completed);

            Assert.Equal(count, received.Count);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(i, received[i]);
            }
            Assert.Equal(1, errorCount);
        }

        [Fact]
        public async Task Handle_TypeMismatch_ShouldReportToOnError()
        {
            var errorTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                var payload = EncodePipeMessage("num", null, "not-an-int");
                await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, ct);
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            client.OnError += ex => errorTcs.TrySetResult(ex);
            client.Handle<int>("num", _ => { });

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var ex = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsType<InvalidCastException>(ex.InnerException);
        }

        [Fact]
        public async Task WaitHandleAsync_And_UnWaitHandle_ShouldWorkWithTimeoutAndCancellation()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            using var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            // 超时
            await Assert.ThrowsAsync<TimeoutException>(() =>
                client.WaitHandleAsync<string>("never", timeoutMs: 100));

            // UnWaitHandle 手动取消
            var waitTask = client.WaitHandleAsync<string>("manual");
            Assert.True(client.UnWaitHandle("manual"));
            Assert.False(client.UnWaitHandle("manual"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
        }

        [Fact]
        public async Task FragmentedMessage_And_OversizedMessageRecovery_ShouldWorkCorrectly()
        {
            var bigPayload = new string('A', 150 * 1024);
            var oversizePayload = new string('B', 250 * 1024);

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                // 1) 发送 150KB 分片消息（在 200KB 限制内）
                await SendFragmentedAsync(ws, EncodePipeMessage("big", null, bigPayload), chunkSize: 1024, ct);

                // 2) 发送 250KB 超长分片消息（超过 200KB 限制，应被丢弃并报 OnError）
                await SendFragmentedAsync(ws, EncodePipeMessage("huge", null, oversizePayload), chunkSize: 4096, ct);

                // 3) 紧接着发送正常消息，确认帧边界未错位
                await ws.SendAsync(new ArraySegment<byte>(EncodePipeMessage("after", null, "ok")), WebSocketMessageType.Binary, true, ct);

                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
            });

            var oversizeError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new CmdClient();
            client.OnError += ex => oversizeError.TrySetResult(ex);

            var waitBig = client.WaitHandleAsync<string>("big", timeoutMs: 5000);
            var waitAfter = client.WaitHandleAsync<string>("after", timeoutMs: 5000);

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                ReceiveBufferSize = 1024,
                MaxMessageSize = 200 * 1024,
                MessageParser = ParsePipeMessage
            });

            Assert.Equal(bigPayload, await waitBig);
            var err = await oversizeError.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsType<InvalidOperationException>(err);
            Assert.Equal("ok", await waitAfter);
        }

        [Fact]
        public async Task ServerClose_ShouldDeliverLastMessage_FailRemainingWaiters_AndFireOnDisconnected()
        {
            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                var req = await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                if (req == null) return;

                // 立即返回一条回包并紧接着关闭连接
                await ws.SendAsync(new ArraySegment<byte>(EncodePipeMessage("last", null, "final-data")), WebSocketMessageType.Binary, true, ct);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server bye", ct);
            });

            var disconnectedTcs = new TaskCompletionSource<CmdClientClosedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            int disconnectCount = 0;

            using var client = new CmdClient();
            client.OnDisconnected += args =>
            {
                Interlocked.Increment(ref disconnectCount);
                disconnectedTcs.TrySetResult(args);
            };

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var pendingNeverReplied = client.WaitHandleAsync<string>("never-replied");
            var lastResult = await client.SendAndWaitAsync<string>("last", EncodePipeMessage("last", null, "ping"));
            Assert.Equal("final-data", lastResult);

            // 未收到回包的等待项应当立刻失败，而不是永久挂起
            await Assert.ThrowsAsync<InvalidOperationException>(() => pendingNeverReplied.WaitAsync(TimeSpan.FromSeconds(3)));

            var closeArgs = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(closeArgs.IsClientInitiated);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, closeArgs.CloseStatus);
            Assert.Equal("Server bye", closeArgs.CloseStatusDescription);
            Assert.Equal(1, disconnectCount);
        }

        [Fact]
        public async Task Dispose_WhileSendAndWaitInFlight_ShouldThrowObjectDisposedException_NotTimeoutException()
        {
            var receivedOnServer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var server = new TestWebSocketServer(async (ws, _, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                receivedOnServer.TrySetResult(true);
                await Task.Delay(5000, ct);
            });

            var client = new CmdClient();
            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var inflight = client.SendAndWaitAsync<string>("hang", EncodePipeMessage("hang", null, "x"), timeoutMs: 10_000);
            await receivedOnServer.Task.WaitAsync(TimeSpan.FromSeconds(3));

            client.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => inflight.WaitAsync(TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public async Task AbruptServerDisconnect_ShouldNotifyFatalErrorAndDisconnected_AndFailWaiters()
        {
            await using var server = new TestWebSocketServer(async (ws, tcpClient, _, ct) =>
            {
                await TestWebSocketServer.ReceiveFullMessageAsync(ws, ct);
                // 暴力断开底层 TCP，不发送 Close 帧
                tcpClient.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                tcpClient.Close();
            });

            var disconnectedTcs = new TaskCompletionSource<CmdClientClosedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = new CmdClient();
            client.OnDisconnected += args => disconnectedTcs.TrySetResult(args);

            await client.ConnectAsync(new CmdClientOptions
            {
                Url = server.Url,
                MessageParser = ParsePipeMessage
            });

            var inflight = client.SendAndWaitAsync<string>("drop", EncodePipeMessage("drop", null, "x"), timeoutMs: 10_000);

            await Assert.ThrowsAnyAsync<Exception>(() => inflight.WaitAsync(TimeSpan.FromSeconds(5)));

            var closeArgs = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closeArgs.IsClientInitiated);
        }

        private static async Task SendFragmentedAsync(WebSocket ws, byte[] data, int chunkSize, CancellationToken ct)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int size = Math.Min(chunkSize, data.Length - offset);
                bool endOfMessage = (offset + size) >= data.Length;
                await ws.SendAsync(new ArraySegment<byte>(data, offset, size), WebSocketMessageType.Binary, endOfMessage, ct);
                offset += size;
            }
        }
    }
}
