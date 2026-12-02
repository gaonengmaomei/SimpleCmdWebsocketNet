using System;
using System.Net.WebSockets;
using System.Threading.Tasks;
using Xunit;

namespace SimpleCmdWebsocketNet.Tests
{
    public class CmdClientOptionsTests
    {
        [Fact]
        public void Origin_ShouldPreserveNonDefaultPort_AndRespectCustomValue()
        {
            var wsWithPort = new CmdClientOptions { Url = "ws://example.com:8080/chat" };
            Assert.Equal("http://example.com:8080", wsWithPort.Origin);
            Assert.False(wsWithPort.IsSecure);

            var wssWithPort = new CmdClientOptions { Url = "wss://example.com:8443/chat" };
            Assert.Equal("https://example.com:8443", wssWithPort.Origin);
            Assert.True(wssWithPort.IsSecure);

            var wssDefaultPort = new CmdClientOptions { Url = "wss://example.com:443/chat" };
            Assert.Equal("https://example.com", wssDefaultPort.Origin);

            wssWithPort.Origin = "https://custom.origin.test";
            Assert.Equal("https://custom.origin.test", wssWithPort.Origin);

            wssWithPort.AddOrigin = false;
            Assert.Equal(string.Empty, wssWithPort.Origin);
        }

        [Fact]
        public void Origin_ShouldNotThrow_WhenUrlIsInvalidOrEmpty()
        {
            var opts = new CmdClientOptions { Url = "not-a-valid-url" };
            Assert.Equal(string.Empty, opts.Origin);

            var empty = new CmdClientOptions();
            Assert.Equal(string.Empty, empty.Origin);
        }

        [Fact]
        public async Task ConnectAsync_ShouldValidateArguments()
        {
            using var client = new CmdClient();

            await Assert.ThrowsAsync<ArgumentNullException>(() => client.ConnectAsync(null));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                client.ConnectAsync(new CmdClientOptions
                {
                    Url = "http://127.0.0.1:8080",
                    MessageParser = _ => null
                }));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                client.ConnectAsync(new CmdClientOptions
                {
                    Url = "ws://127.0.0.1:8080"
                }));

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                client.ConnectAsync(new CmdClientOptions
                {
                    Url = "ws://127.0.0.1:8080",
                    EnableConnectTimeout = true,
                    ConnectTimeoutSeconds = 0,
                    MessageParser = _ => null
                }));

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                client.ConnectAsync(new CmdClientOptions
                {
                    Url = "ws://127.0.0.1:8080",
                    ReceiveBufferSize = 0,
                    MessageParser = _ => null
                }));
        }

        [Fact]
        public async Task SendAsync_BeforeConnect_ShouldThrowInvalidOperationException()
        {
            using var client = new CmdClient();
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new byte[] { 1, 2, 3 }));
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.SendAsync(null));
        }

        [Fact]
        public async Task Operations_AfterDispose_ShouldThrowObjectDisposedException()
        {
            var client = new CmdClient();
            client.Dispose();
            client.Dispose(); // 幂等

            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                client.ConnectAsync(new CmdClientOptions
                {
                    Url = "ws://127.0.0.1:1",
                    MessageParser = _ => null
                }));

            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                client.SendAsync(new byte[] { 1 }));

            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                client.WaitHandleAsync<string>("cmd"));
        }

        [Fact]
        public void Constructor_WithNullWebSocket_ShouldThrow()
        {
            Assert.Throws<ArgumentNullException>(() => new CmdClient(null));
            Assert.Throws<ArgumentNullException>(() => CmdClient.Create(null));
        }
    }
}
