using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleCmdWebsocketNet.Tests
{
    /// <summary>
    /// 轻量级本地 RFC 6455 WebSocket 测试服务器，绑定回环随机端口，便于精确控制分片、关闭与异常断线。
    /// </summary>
    internal sealed class TestWebSocketServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Func<WebSocket, TcpClient, Dictionary<string, string>, CancellationToken, Task> _handler;
        private readonly Task _acceptLoop;

        public TestWebSocketServer(Func<WebSocket, TcpClient, Dictionary<string, string>, CancellationToken, Task> handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"ws://127.0.0.1:{Port}/ws";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string Url { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient tcpClient;
                try
                {
                    tcpClient = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(tcpClient));
            }
        }

        private async Task HandleClientAsync(TcpClient tcpClient)
        {
            using (tcpClient)
            {
                NetworkStream stream = tcpClient.GetStream();
                var headers = await ReadHttpRequestHeadersAsync(stream, _cts.Token).ConfigureAwait(false);
                if (headers == null || !headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
                    return;

                var acceptKey = ComputeWebSocketAcceptKey(wsKey);
                var response =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Upgrade: websocket\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

                var responseBytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(responseBytes, 0, responseBytes.Length, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

                using (var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, TimeSpan.FromSeconds(30)))
                {
                    try
                    {
                        await _handler(ws, tcpClient, headers, _cts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 测试结束或客户端断开时忽略服务端连接循环异常
                    }
                }
            }
        }

        public static async Task<(byte[] Data, WebSocketMessageType Type)?> ReceiveFullMessageAsync(
            WebSocket ws,
            CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;

                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                    return (ms.ToArray(), result.MessageType);
            }
        }

        private static async Task<Dictionary<string, string>> ReadHttpRequestHeadersAsync(
            NetworkStream stream,
            CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();

            while (ms.Length < 16384)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                if (read <= 0)
                    return null;

                ms.Write(buffer, 0, read);
                var text = Encoding.ASCII.GetString(ms.ToArray());
                int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                {
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var lines = text.Substring(0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            var name = lines[i].Substring(0, colon).Trim();
                            var value = lines[i].Substring(colon + 1).Trim();
                            headers[name] = value;
                        }
                    }
                    return headers;
                }
            }

            return null;
        }

        private static string ComputeWebSocketAcceptKey(string secWebSocketKey)
        {
            const string magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            var combined = Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + magic);
            var hash = SHA1.HashData(combined);
            return Convert.ToBase64String(hash);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }
}
