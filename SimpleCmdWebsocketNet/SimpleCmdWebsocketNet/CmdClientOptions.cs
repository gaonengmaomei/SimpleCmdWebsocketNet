using System;
using System.Net.WebSockets;

namespace SimpleCmdWebsocketNet
{
    /// <summary>
    /// <see cref="CmdClient"/> 配置选项。
    /// </summary>
    public class CmdClientOptions
    {
        private string _origin;

        /// <summary>
        /// 目标 WebSocket 服务地址（必须以 <c>ws://</c> 或 <c>wss://</c> 开头）。
        /// </summary>
        public string Url { get; set; }

        /// <summary>
        /// 是否为加密连接（<c>wss://</c>）。
        /// </summary>
        public bool IsSecure => !string.IsNullOrEmpty(Url) && Url.StartsWith("wss:", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 在使用 <c>wss://</c> 时，是否尝试为旧版 .NET Framework 开启 TLS 1.2 安全协议。默认为 <see langword="true"/>。
        /// </summary>
        public bool EnableTls12 { get; set; } = true;

        /// <summary>
        /// 连接握手时是否自动附加 <c>Origin</c> 请求头。默认为 <see langword="true"/>。
        /// </summary>
        public bool AddOrigin { get; set; } = true;

        /// <summary>
        /// 握手时发送的 <c>Origin</c> 请求头值。
        /// 未手动指定且 <see cref="AddOrigin"/> 为 <see langword="true"/> 时，将根据 <see cref="Url"/> 自动推导（保留非默认端口）。
        /// </summary>
        public string Origin
        {
            get
            {
                if (!AddOrigin)
                    return string.Empty;

                if (_origin != null)
                    return _origin;

                if (string.IsNullOrWhiteSpace(Url) || !Uri.TryCreate(Url, UriKind.Absolute, out var uri))
                    return string.Empty;

                var scheme = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
                return uri.IsDefaultPort ? $"{scheme}://{uri.Host}" : $"{scheme}://{uri.Host}:{uri.Port}";
            }
            set => _origin = value;
        }

        /// <summary>
        /// 是否启用连接超时控制。默认为 <see langword="true"/>。
        /// </summary>
        public bool EnableConnectTimeout { get; set; } = true;

        /// <summary>
        /// 连接超时时间（秒）。默认为 10 秒。
        /// </summary>
        public int ConnectTimeoutSeconds { get; set; } = 10;

        /// <summary>
        /// 单次底层接收缓冲区大小（字节）。默认为 8192（8 KB）。
        /// </summary>
        public int ReceiveBufferSize { get; set; } = 8 * 1024;

        /// <summary>
        /// 允许接收的单条完整消息最大字节数。默认为 4 MB；设置为小于等于 0 表示不限制。
        /// </summary>
        public int MaxMessageSize { get; set; } = 4 * 1024 * 1024;

        /// <summary>
        /// 内部消息通道的最大缓冲条数。默认为 1024；设置为小于等于 0 表示使用无界通道。
        /// </summary>
        public int ChannelCapacity { get; set; } = 1024;

        /// <summary>
        /// 是否严格按到达顺序串行执行通过 <see cref="CmdClient.Handle{T}(string, Action{T})"/> 注册的指令处理器。
        /// 默认为 <see langword="true"/>；若设为 <see langword="false"/>，每个处理器将在线程池中并发调度。
        /// </summary>
        /// <remarks>
        /// 当该选项为 <see langword="true"/> 时，请勿在同步处理器内部使用 <c>.Wait()</c> 或 <c>.Result</c> 阻塞等待 <see cref="CmdClient.SendAndWaitAsync{T}"/>，以免阻塞消费循环导致死锁。
        /// </remarks>
        public bool PreserveMessageOrder { get; set; } = true;

        /// <summary>
        /// 消息解析委托，将收到的原始字节数组解析为 <see cref="MessageParseResult"/>。
        /// 若同时设置了 <see cref="MessageParserWithType"/>，则优先使用 <see cref="MessageParserWithType"/>。
        /// </summary>
        public Func<byte[], MessageParseResult> MessageParser { get; set; }

        /// <summary>
        /// 带帧类型的消息解析委托，可区分 <see cref="WebSocketMessageType.Text"/> 与 <see cref="WebSocketMessageType.Binary"/>。
        /// 若已设置，优先于 <see cref="MessageParser"/> 使用。
        /// </summary>
        public Func<byte[], WebSocketMessageType, MessageParseResult> MessageParserWithType { get; set; }
    }
}
