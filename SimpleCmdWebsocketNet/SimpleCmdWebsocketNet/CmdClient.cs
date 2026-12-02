using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SimpleCmdWebsocketNet
{
    /// <summary>
    /// 基于 <see cref="ClientWebSocket"/> 的轻量级异步指令集 WebSocket 客户端。
    /// 支持两种核心交互模式：通过 <see cref="Handle{T}(string, Action{T})"/> 主动监听服务端推送，
    /// 以及通过 <see cref="SendAndWaitAsync{T}"/> / <see cref="WaitHandleAsync{T}"/> 异步等待指令回包。
    /// </summary>
    /// <remarks>
    /// 每个 <see cref="CmdClient"/> 实例对应单次连接生命周期，断开或释放后不可复用，需要重新创建实例。
    /// </remarks>
    public class CmdClient : IDisposable
    {
        private const int StateInitial = 0;
        private const int StateConnecting = 1;
        private const int StateConnected = 2;
        private const int StateClosed = 3;
        private const int StateDisposed = 4;

        private const int MaxReusableMemoryStreamCapacity = 64 * 1024;
        private const int RemoteCloseAckTimeoutMs = 2000;

        private readonly ClientWebSocket _ws;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _connectLock = new SemaphoreSlim(1, 1);

        private readonly object _pendingLock = new object();
        private readonly Dictionary<string, LinkedList<PendingTcsContext>> _pendingByName =
            new Dictionary<string, LinkedList<PendingTcsContext>>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingTcsContext> _pendingByRequestId =
            new Dictionary<string, PendingTcsContext>(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, Func<object, Task>> _commandMap =
            new ConcurrentDictionary<string, Func<object, Task>>(StringComparer.Ordinal);

        private int _lifecycleState = StateInitial;
        private int _ctsRefCount = 1;
        private int _disconnectNotified = 0;

        private bool _pendingClosed = false;
        private Exception _pendingCloseException;
        private CmdClientClosedEventArgs _closeArgs;

        private Channel<IncomingMessage> _messageChannel;
        private Func<byte[], WebSocketMessageType, MessageParseResult> _messageParser;
        private int _receiveBufferSize = 8 * 1024;
        private int _maxMessageSize = 4 * 1024 * 1024;
        private bool _preserveMessageOrder = true;

        private Task _receiveTask;
        private Task _consumeTask;

        /// <summary>
        /// 处理非致命错误时触发（如消息解析失败、指令处理器异常、超长消息等）。
        /// </summary>
        public event Action<Exception> OnError;

        /// <summary>
        /// 发生连接或底层收发致命错误时触发。
        /// </summary>
        public event Action<Exception> OnFatalError;

        /// <summary>
        /// WebSocket 连接关闭或异常断开后触发（每个实例最多触发一次）。
        /// </summary>
        public event Action<CmdClientClosedEventArgs> OnDisconnected;

        /// <summary>
        /// 当前底层 <see cref="ClientWebSocket"/> 的连接状态。
        /// </summary>
        public WebSocketState State => _ws.State;

        /// <summary>
        /// 指示当前客户端是否处于已连接且可收发消息的状态。
        /// </summary>
        public bool IsConnected =>
            Volatile.Read(ref _lifecycleState) == StateConnected && _ws.State == WebSocketState.Open;

        /// <summary>
        /// 使用默认新建的 <see cref="ClientWebSocket"/> 初始化 <see cref="CmdClient"/> 实例。
        /// </summary>
        public CmdClient()
            : this(new ClientWebSocket())
        {
        }

        /// <summary>
        /// 使用外部提供的 <see cref="ClientWebSocket"/> 初始化 <see cref="CmdClient"/> 实例。
        /// 该 <see cref="ClientWebSocket"/> 的生命周期将由当前 <see cref="CmdClient"/> 接管并在释放时关闭。
        /// </summary>
        /// <param name="ws">处于 <see cref="WebSocketState.None"/> 状态的 <see cref="ClientWebSocket"/> 实例。</param>
        /// <exception cref="ArgumentNullException"><paramref name="ws"/> 为 <see langword="null"/>。</exception>
        public CmdClient(ClientWebSocket ws)
        {
            _ws = ws ?? throw new ArgumentNullException(nameof(ws));
        }

        /// <summary>
        /// 使用外部提供的 <see cref="ClientWebSocket"/> 创建 <see cref="CmdClient"/> 实例。
        /// </summary>
        /// <param name="ws">处于 <see cref="WebSocketState.None"/> 状态的 <see cref="ClientWebSocket"/> 实例。</param>
        /// <returns>新创建的 <see cref="CmdClient"/> 实例。</returns>
        public static CmdClient Create(ClientWebSocket ws)
        {
            return new CmdClient(ws);
        }

        /// <summary>
        /// 建立 WebSocket 连接并启动后台接收与消息消费循环。
        /// </summary>
        /// <param name="options">客户端连接与解析配置。</param>
        /// <param name="cancellationToken">用于取消连接过程的令牌。</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> 为 <see langword="null"/>。</exception>
        /// <exception cref="ArgumentException">配置中的 URL 或消息解析器无效。</exception>
        /// <exception cref="ArgumentOutOfRangeException">超时或缓冲区参数小于等于 0。</exception>
        /// <exception cref="ObjectDisposedException">当前实例已释放。</exception>
        /// <exception cref="InvalidOperationException">当前实例已连接、正在连接、已关闭，或底层 WebSocket 状态不是 <see cref="WebSocketState.None"/>。</exception>
        public async Task ConnectAsync(CmdClientOptions options, CancellationToken cancellationToken = default)
        {
            ValidateOptions(options, out var uri);
            ThrowIfDisposed();

            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();

                int currentState = Volatile.Read(ref _lifecycleState);
                if (currentState != StateInitial)
                {
                    throw new InvalidOperationException(
                        currentState == StateConnected
                            ? "当前 CmdClient 已处于连接状态，不能重复调用 ConnectAsync。"
                            : "当前 CmdClient 已关闭或连接失败，请创建新的 CmdClient 实例。");
                }

                if (_ws.State != WebSocketState.None)
                {
                    throw new InvalidOperationException($"WebSocket 当前状态异常 ({_ws.State})，必须为 None。");
                }

                Volatile.Write(ref _lifecycleState, StateConnecting);

                _messageParser = options.MessageParserWithType
                    ?? ((data, _) => options.MessageParser(data));
                _receiveBufferSize = options.ReceiveBufferSize;
                _maxMessageSize = options.MaxMessageSize;
                _preserveMessageOrder = options.PreserveMessageOrder;

                _messageChannel = options.ChannelCapacity > 0
                    ? Channel.CreateBounded<IncomingMessage>(new BoundedChannelOptions(options.ChannelCapacity)
                    {
                        SingleWriter = true,
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.Wait
                    })
                    : Channel.CreateUnbounded<IncomingMessage>(new UnboundedChannelOptions
                    {
                        SingleWriter = true,
                        SingleReader = true
                    });

                if (options.AddOrigin)
                {
                    var origin = options.Origin;
                    if (!string.IsNullOrEmpty(origin))
                    {
                        _ws.Options.SetRequestHeader("Origin", origin);
                    }
                }

                if (options.IsSecure && options.EnableTls12)
                {
                    try
                    {
                        if (!ServicePointManager.SecurityProtocol.HasFlag(SecurityProtocolType.Tls12))
                        {
                            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        }
                    }
                    catch
                    {
                        // 某些受限或新版运行时可能不支持修改 ServicePointManager，忽略即可
                    }
                }

                if (!TryAddCtsRef())
                    throw new ObjectDisposedException(nameof(CmdClient));

                try
                {
                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token))
                    {
                        if (options.EnableConnectTimeout)
                        {
                            connectCts.CancelAfter(TimeSpan.FromSeconds(options.ConnectTimeoutSeconds));
                        }

                        try
                        {
                            await _ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException ex) when (
                            options.EnableConnectTimeout &&
                            !cancellationToken.IsCancellationRequested &&
                            !_cts.IsCancellationRequested)
                        {
                            var timeoutEx = new TimeoutException($"连接 {uri} 超时 ({options.ConnectTimeoutSeconds}s)。", ex);
                            TransitionToClosedOnConnectFailure(timeoutEx);
                            SafeInvoke(OnFatalError, timeoutEx);
                            throw timeoutEx;
                        }
                        catch (Exception ex)
                        {
                            TransitionToClosedOnConnectFailure(ex);
                            if (!(ex is OperationCanceledException))
                            {
                                SafeInvoke(OnFatalError, ex);
                            }
                            throw;
                        }
                    }
                }
                finally
                {
                    ReleaseCtsRef();
                }

                if (Interlocked.CompareExchange(ref _lifecycleState, StateConnected, StateConnecting) != StateConnecting)
                {
                    // 在连接完成的瞬间外部调用了 Dispose
                    throw new ObjectDisposedException(nameof(CmdClient));
                }

                // 为接收循环和消费循环各增加一次 CTS 引用计数，确保循环结束前 _cts 不会被销毁
                if (!TryAddCtsRef())
                    throw new ObjectDisposedException(nameof(CmdClient));

                if (!TryAddCtsRef())
                {
                    ReleaseCtsRef();
                    throw new ObjectDisposedException(nameof(CmdClient));
                }

                _receiveTask = Task.Run(ReceiveLoopAsync);
                _consumeTask = Task.Run(ConsumeLoopAsync);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        /// <summary>
        /// 向服务端发送一帧数据（线程安全，内部保证串行发送）。
        /// </summary>
        /// <param name="data">待发送的字节数组。</param>
        /// <param name="messageType">WebSocket 帧类型，默认为 <see cref="WebSocketMessageType.Binary"/>。</param>
        /// <param name="cancellationToken">用于取消发送的令牌。</param>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> 为 <see langword="null"/>。</exception>
        /// <exception cref="ObjectDisposedException">当前实例已释放。</exception>
        /// <exception cref="InvalidOperationException">客户端尚未连接或连接已关闭。</exception>
        public async Task SendAsync(
            byte[] data,
            WebSocketMessageType messageType = WebSocketMessageType.Binary,
            CancellationToken cancellationToken = default)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            ThrowIfDisposed();

            if (!IsConnected)
                throw new InvalidOperationException("WebSocket 尚未连接或已关闭。");

            if (!TryAddCtsRef())
                throw new ObjectDisposedException(nameof(CmdClient));

            try
            {
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken))
                {
                    await _sendLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();

                        if (_ws.State != WebSocketState.Open)
                            throw new InvalidOperationException($"WebSocket 当前状态 ({_ws.State}) 无法发送数据。");

                        await _ws.SendAsync(new ArraySegment<byte>(data), messageType, true, linkedCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            throw;

                        if (Volatile.Read(ref _lifecycleState) == StateDisposed)
                            throw new ObjectDisposedException(nameof(CmdClient), "连接已释放。");

                        throw new InvalidOperationException("发送期间 WebSocket 连接已关闭。");
                    }
                    catch (ObjectDisposedException)
                    {
                        throw new ObjectDisposedException(nameof(CmdClient), "连接已释放。");
                    }
                    catch (Exception ex)
                    {
                        SafeInvoke(OnFatalError, ex);
                        throw;
                    }
                    finally
                    {
                        _sendLock.Release();
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (Volatile.Read(ref _lifecycleState) == StateDisposed)
                    throw new ObjectDisposedException(nameof(CmdClient), "连接已释放。");

                throw new InvalidOperationException("发送期间 WebSocket 连接已关闭。");
            }
            finally
            {
                ReleaseCtsRef();
            }
        }

        /// <summary>
        /// 向服务端发送 UTF-8 编码的文本帧（<see cref="WebSocketMessageType.Text"/>）。
        /// </summary>
        /// <param name="text">待发送的文本内容。</param>
        /// <param name="cancellationToken">用于取消发送的令牌。</param>
        /// <exception cref="ArgumentNullException"><paramref name="text"/> 为 <see langword="null"/>。</exception>
        public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
        {
            if (text == null)
                throw new ArgumentNullException(nameof(text));

            return SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, cancellationToken);
        }

        /// <summary>
        /// 发送指令数据并异步等待服务端返回匹配结果。
        /// </summary>
        /// <typeparam name="T">期望的响应数据类型。</typeparam>
        /// <param name="cmdName">用于匹配响应的指令名称。</param>
        /// <param name="data">待发送的原始字节数据。</param>
        /// <param name="timeoutMs">总超时时间（毫秒，包含发送与等待响应），默认 10000 毫秒；传入 <see cref="Timeout.Infinite"/> (-1) 表示不限超时。</param>
        /// <param name="messageType">WebSocket 帧类型，默认为 <see cref="WebSocketMessageType.Binary"/>。</param>
        /// <param name="requestId">可选的请求唯一关联标识（支持同名指令并发乱序匹配）；为空时按 <paramref name="cmdName"/> 以 FIFO 顺序匹配。</param>
        /// <param name="cancellationToken">外部取消令牌。</param>
        /// <returns>匹配到的响应数据。</returns>
        /// <exception cref="ArgumentException"><paramref name="cmdName"/> 为空。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> 为 <see langword="null"/>。</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeoutMs"/> 无效。</exception>
        /// <exception cref="TimeoutException">发送或等待响应超过指定时间。</exception>
        /// <exception cref="InvalidCastException">响应数据无法转换为目标类型 <typeparamref name="T"/>。</exception>
        public async Task<T> SendAndWaitAsync<T>(
            string cmdName,
            byte[] data,
            int timeoutMs = 10_000,
            WebSocketMessageType messageType = WebSocketMessageType.Binary,
            string requestId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(cmdName))
                throw new ArgumentException("指令名称不能为空。", nameof(cmdName));

            if (data == null)
                throw new ArgumentNullException(nameof(data));

            ValidateTimeout(timeoutMs);
            ThrowIfDisposed();

            if (!IsConnected)
                throw new InvalidOperationException("WebSocket 尚未连接或已关闭。");

            var ctx = RegisterPendingWaiter(cmdName, requestId);

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (timeoutMs != Timeout.Infinite)
                {
                    timeoutCts.CancelAfter(timeoutMs);
                }

                using (timeoutCts.Token.Register(() => ctx.Tcs.TrySetCanceled(timeoutCts.Token)))
                {
                    try
                    {
                        await SendAsync(data, messageType, timeoutCts.Token).ConfigureAwait(false);
                        var result = await ctx.Tcs.Task.ConfigureAwait(false);
                        return CastResult<T>(cmdName, result);
                    }
                    catch (OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (Volatile.Read(ref _lifecycleState) == StateDisposed)
                            throw new ObjectDisposedException(nameof(CmdClient), "连接已释放。");

                        if (Volatile.Read(ref _lifecycleState) == StateClosed)
                            throw new InvalidOperationException($"等待指令 '{cmdName}' 响应期间连接已关闭。");

                        if (timeoutMs != Timeout.Infinite && timeoutCts.IsCancellationRequested)
                            throw new TimeoutException($"指令 '{cmdName}' 响应超时 ({timeoutMs}ms)。");

                        throw;
                    }
                    finally
                    {
                        RemovePendingWaiter(ctx);
                    }
                }
            }
        }

        /// <summary>
        /// 发送 UTF-8 文本帧并异步等待服务端返回匹配结果。
        /// </summary>
        /// <typeparam name="T">期望的响应数据类型。</typeparam>
        /// <param name="cmdName">用于匹配响应的指令名称。</param>
        /// <param name="text">待发送的文本内容。</param>
        /// <param name="timeoutMs">总超时时间（毫秒），默认 10000 毫秒；传入 <see cref="Timeout.Infinite"/> (-1) 表示不限超时。</param>
        /// <param name="requestId">可选的请求唯一关联标识。</param>
        /// <param name="cancellationToken">外部取消令牌。</param>
        /// <returns>匹配到的响应数据。</returns>
        public Task<T> SendTextAndWaitAsync<T>(
            string cmdName,
            string text,
            int timeoutMs = 10_000,
            string requestId = null,
            CancellationToken cancellationToken = default)
        {
            if (text == null)
                throw new ArgumentNullException(nameof(text));

            return SendAndWaitAsync<T>(
                cmdName,
                Encoding.UTF8.GetBytes(text),
                timeoutMs,
                WebSocketMessageType.Text,
                requestId,
                cancellationToken);
        }

        /// <summary>
        /// 被动等待服务端主动推送的一条指定指令消息（一次性拦截，优先于 <see cref="Handle{T}(string, Action{T})"/>）。
        /// </summary>
        /// <typeparam name="T">期望的数据类型。</typeparam>
        /// <param name="cmdName">要等待的指令名称。</param>
        /// <param name="timeoutMs">超时时间（毫秒），默认为 <see cref="Timeout.Infinite"/> (-1) 表示无限等待。</param>
        /// <param name="requestId">可选的请求关联标识。</param>
        /// <param name="cancellationToken">外部取消令牌。</param>
        /// <returns>收到的指令数据。</returns>
        /// <exception cref="ArgumentException"><paramref name="cmdName"/> 为空。</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeoutMs"/> 无效。</exception>
        /// <exception cref="TimeoutException">超过指定等待时间仍未收到消息。</exception>
        public async Task<T> WaitHandleAsync<T>(
            string cmdName,
            int timeoutMs = Timeout.Infinite,
            string requestId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(cmdName))
                throw new ArgumentException("指令名称不能为空。", nameof(cmdName));

            ValidateTimeout(timeoutMs);
            ThrowIfDisposed();

            var ctx = RegisterPendingWaiter(cmdName, requestId);

            if (timeoutMs == Timeout.Infinite && !cancellationToken.CanBeCanceled)
            {
                try
                {
                    var result = await ctx.Tcs.Task.ConfigureAwait(false);
                    return CastResult<T>(cmdName, result);
                }
                finally
                {
                    RemovePendingWaiter(ctx);
                }
            }

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (timeoutMs != Timeout.Infinite)
                {
                    timeoutCts.CancelAfter(timeoutMs);
                }

                using (timeoutCts.Token.Register(() => ctx.Tcs.TrySetCanceled(timeoutCts.Token)))
                {
                    try
                    {
                        var result = await ctx.Tcs.Task.ConfigureAwait(false);
                        return CastResult<T>(cmdName, result);
                    }
                    catch (OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (timeoutMs != Timeout.Infinite && timeoutCts.IsCancellationRequested)
                            throw new TimeoutException($"等待指令 '{cmdName}' 超时 ({timeoutMs}ms)。");

                        throw;
                    }
                    finally
                    {
                        RemovePendingWaiter(ctx);
                    }
                }
            }
        }

        /// <summary>
        /// 取消正在等待指定指令或请求标识的 <see cref="WaitHandleAsync{T}"/> / <see cref="SendAndWaitAsync{T}"/> 任务。
        /// </summary>
        /// <param name="cmdName">指令名称（当 <paramref name="requestId"/> 为空时按指令名称取消全部等待项）。</param>
        /// <param name="requestId">可选的请求关联标识；若指定，则仅取消该标识对应的等待项。</param>
        /// <returns>若成功取消至少一个等待项则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
        public bool UnWaitHandle(string cmdName, string requestId = null)
        {
            List<PendingTcsContext> toCancel = null;

            lock (_pendingLock)
            {
                if (!string.IsNullOrEmpty(requestId))
                {
                    if (_pendingByRequestId.TryGetValue(requestId, out var ctx))
                    {
                        _pendingByRequestId.Remove(requestId);
                        toCancel = new List<PendingTcsContext>(1) { ctx };
                    }
                }
                else if (!string.IsNullOrEmpty(cmdName))
                {
                    if (_pendingByName.TryGetValue(cmdName, out var list))
                    {
                        _pendingByName.Remove(cmdName);
                        toCancel = new List<PendingTcsContext>(list.Count);
                        foreach (var item in list)
                        {
                            item.NameNode = null;
                            toCancel.Add(item);
                        }
                    }
                }
            }

            if (toCancel == null || toCancel.Count == 0)
                return false;

            foreach (var item in toCancel)
            {
                item.Tcs.TrySetCanceled();
            }

            return true;
        }

        /// <summary>
        /// 注册指定指令的同步监听回调（重复注册同一指令名将覆盖旧处理器）。
        /// 若收到消息时已有等待该指令的 <see cref="SendAndWaitAsync{T}"/> 或 <see cref="WaitHandleAsync{T}"/>，
        /// 则等待方优先消费该消息，不会同时触发此回调。
        /// </summary>
        /// <typeparam name="T">期望的指令数据类型。</typeparam>
        /// <param name="cmdName">指令名称。</param>
        /// <param name="handler">收到指令时执行的回调委托。</param>
        /// <exception cref="ArgumentException"><paramref name="cmdName"/> 为空。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <see langword="null"/>。</exception>
        public void Handle<T>(string cmdName, Action<T> handler)
        {
            if (string.IsNullOrEmpty(cmdName))
                throw new ArgumentException("指令名称不能为空。", nameof(cmdName));

            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            _commandMap[cmdName] = data =>
            {
                var typed = CastResult<T>(cmdName, data);
                handler(typed);
                return Task.CompletedTask;
            };
        }

        /// <summary>
        /// 注册指定指令的异步监听回调（重复注册同一指令名将覆盖旧处理器）。
        /// </summary>
        /// <typeparam name="T">期望的指令数据类型。</typeparam>
        /// <param name="cmdName">指令名称。</param>
        /// <param name="handler">收到指令时执行的异步回调委托。</param>
        /// <exception cref="ArgumentException"><paramref name="cmdName"/> 为空。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <see langword="null"/>。</exception>
        public void HandleAsync<T>(string cmdName, Func<T, Task> handler)
        {
            if (string.IsNullOrEmpty(cmdName))
                throw new ArgumentException("指令名称不能为空。", nameof(cmdName));

            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            _commandMap[cmdName] = data =>
            {
                var typed = CastResult<T>(cmdName, data);
                return handler(typed) ?? Task.CompletedTask;
            };
        }

        /// <summary>
        /// 注销指定指令的监听回调。
        /// </summary>
        /// <param name="cmdName">指令名称。</param>
        /// <returns>若原本存在该指令处理器并已成功移除，则返回 <see langword="true"/>。</returns>
        public bool Unhandle(string cmdName)
        {
            if (string.IsNullOrEmpty(cmdName))
                return false;

            return _commandMap.TryRemove(cmdName, out _);
        }

        /// <summary>
        /// 优雅关闭 WebSocket 连接（发送 Close 握手帧并等待后台接收与消费循环退出）。
        /// </summary>
        /// <param name="closeStatus">关闭状态码，默认为 <see cref="WebSocketCloseStatus.NormalClosure"/>。</param>
        /// <param name="statusDescription">关闭描述信息。</param>
        /// <param name="closeTimeoutMs">等待服务端完成关闭握手的最大超时时间（毫秒），默认 5000 毫秒。</param>
        /// <param name="cancellationToken">外部取消令牌。</param>
        public async Task CloseAsync(
            WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure,
            string statusDescription = "Client closing",
            int closeTimeoutMs = 5_000,
            CancellationToken cancellationToken = default)
        {
            ValidateTimeout(closeTimeoutMs);

            int state = Volatile.Read(ref _lifecycleState);
            if (state == StateDisposed)
                return;

            if (state == StateInitial)
            {
                if (Interlocked.CompareExchange(ref _lifecycleState, StateClosed, StateInitial) == StateInitial)
                {
                    var closeArgs = new CmdClientClosedEventArgs(closeStatus, statusDescription, null, true);
                    Interlocked.CompareExchange(ref _closeArgs, closeArgs, null);
                    FailAllPendingWaiters(new InvalidOperationException("WebSocket 连接已关闭。"));
                    NotifyDisconnectedOnce(closeArgs);
                }
                return;
            }

            var clientCloseArgs = new CmdClientClosedEventArgs(closeStatus, statusDescription, null, true);
            Interlocked.CompareExchange(ref _closeArgs, clientCloseArgs, null);

            if (TryAddCtsRef())
            {
                try
                {
                    using (var closeCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken))
                    {
                        if (closeTimeoutMs != Timeout.Infinite)
                        {
                            closeCts.CancelAfter(closeTimeoutMs);
                        }

                        if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
                        {
                            bool lockAcquired = false;
                            try
                            {
                                await _sendLock.WaitAsync(closeCts.Token).ConfigureAwait(false);
                                lockAcquired = true;

                                if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
                                {
                                    await _ws.CloseOutputAsync(closeStatus, statusDescription, closeCts.Token)
                                        .ConfigureAwait(false);
                                }
                            }
                            catch
                            {
                                // 关闭握手失败时降级为强制取消，由下方统一收尾
                            }
                            finally
                            {
                                if (lockAcquired)
                                    _sendLock.Release();
                            }
                        }

                        var receiveTask = _receiveTask ?? Task.CompletedTask;
                        var consumeTask = _consumeTask ?? Task.CompletedTask;
                        var loopsTask = Task.WhenAll(receiveTask, consumeTask);

                        if (closeTimeoutMs != Timeout.Infinite)
                        {
                            var delayTask = Task.Delay(closeTimeoutMs, cancellationToken);
                            var finished = await Task.WhenAny(loopsTask, delayTask).ConfigureAwait(false);
                            if (finished != loopsTask)
                            {
                                SafeCancelCts();
                                SafeAbortWebSocket();
                            }
                        }

                        try
                        {
                            await loopsTask.ConfigureAwait(false);
                        }
                        catch
                        {
                            // 后台循环内部已统一处理异常
                        }
                    }
                }
                finally
                {
                    ReleaseCtsRef();
                }
            }

            Interlocked.CompareExchange(ref _lifecycleState, StateClosed, StateConnected);
            FailAllPendingWaiters(new InvalidOperationException("WebSocket 连接已关闭。"));
            NotifyDisconnectedOnce(_closeArgs ?? clientCloseArgs);
        }

        /// <summary>
        /// 释放当前客户端占用的连接与资源，并终止所有等待中的请求。
        /// </summary>
        public void Dispose()
        {
            int previousState = Interlocked.Exchange(ref _lifecycleState, StateDisposed);
            if (previousState == StateDisposed)
                return;

            var disposeCloseArgs = new CmdClientClosedEventArgs(null, "Client disposed", null, true);
            Interlocked.CompareExchange(ref _closeArgs, disposeCloseArgs, null);

            FailAllPendingWaiters(new ObjectDisposedException(nameof(CmdClient), "连接已释放。"));

            SafeCancelCts();
            _messageChannel?.Writer.TryComplete();
            SafeAbortWebSocket();

            try
            {
                _ws.Dispose();
            }
            catch
            {
                // 忽略重复或并发释放底层 WebSocket 时的异常
            }

            ReleaseCtsRef();

            if (previousState == StateConnected)
            {
                NotifyDisconnectedOnce(_closeArgs ?? disposeCloseArgs);
            }
        }

        private async Task ReceiveLoopAsync()
        {
            var buffer = new byte[_receiveBufferSize];
            var ms = new MemoryStream();
            bool discardingOversized = false;

            try
            {
                while (!_cts.IsCancellationRequested &&
                       (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseSent))
                {
                    WebSocketReceiveResult result;
                    try
                    {
                        result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(
                            ref _closeArgs,
                            new CmdClientClosedEventArgs(null, null, ex, false),
                            null);
                        SafeInvoke(OnFatalError, ex);
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Interlocked.CompareExchange(
                            ref _closeArgs,
                            new CmdClientClosedEventArgs(result.CloseStatus, result.CloseStatusDescription, null, false),
                            null);

                        if (_ws.State == WebSocketState.CloseReceived && !_cts.IsCancellationRequested)
                        {
                            await TrySendRemoteCloseAckAsync().ConfigureAwait(false);
                        }

                        break;
                    }

                    try
                    {
                        if (discardingOversized)
                        {
                            if (result.EndOfMessage)
                            {
                                discardingOversized = false;
                            }
                            continue;
                        }

                        if (result.EndOfMessage && ms.Length == 0)
                        {
                            if (_maxMessageSize > 0 && result.Count > _maxMessageSize)
                            {
                                SafeInvoke(OnError, new InvalidOperationException(
                                    $"收到超出最大限制 ({_maxMessageSize} 字节) 的消息，已丢弃。"));
                                continue;
                            }

                            var data = new byte[result.Count];
                            Buffer.BlockCopy(buffer, 0, data, 0, result.Count);
                            await _messageChannel.Writer
                                .WriteAsync(new IncomingMessage(data, result.MessageType), _cts.Token)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            if (_maxMessageSize > 0 && ms.Length + result.Count > _maxMessageSize)
                            {
                                ResetMemoryStream(ref ms);
                                discardingOversized = !result.EndOfMessage;
                                SafeInvoke(OnError, new InvalidOperationException(
                                    $"收到超出最大限制 ({_maxMessageSize} 字节) 的分片消息，已丢弃。"));
                                continue;
                            }

                            ms.Write(buffer, 0, result.Count);

                            if (result.EndOfMessage)
                            {
                                var payload = ms.ToArray();
                                ResetMemoryStream(ref ms);
                                await _messageChannel.Writer
                                    .WriteAsync(new IncomingMessage(payload, result.MessageType), _cts.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ChannelClosedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        SafeInvoke(OnError, ex);
                        ResetMemoryStream(ref ms);
                        discardingOversized = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常取消退出
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(
                    ref _closeArgs,
                    new CmdClientClosedEventArgs(null, null, ex, false),
                    null);
                SafeInvoke(OnFatalError, ex);
            }
            finally
            {
                ms.Dispose();
                _messageChannel?.Writer.TryComplete();
                ReleaseCtsRef();
            }
        }

        private async Task ConsumeLoopAsync()
        {
            var reader = _messageChannel.Reader;
            try
            {
                while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var incoming))
                    {
                        try
                        {
                            var msg = _messageParser(incoming.Data, incoming.MessageType);
                            if (msg == null || (string.IsNullOrEmpty(msg.Name) && string.IsNullOrEmpty(msg.RequestId)))
                                continue;

                            if (TryDequeuePendingWaiter(msg.Name, msg.RequestId, out var pending))
                            {
                                pending.Tcs.TrySetResult(msg.Data);
                            }
                            else if (!string.IsNullOrEmpty(msg.Name) && _commandMap.TryGetValue(msg.Name, out var cmdHandler))
                            {
                                if (_preserveMessageOrder)
                                {
                                    await ExecuteCommandHandlerAsync(msg.Name, cmdHandler, msg.Data)
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    var name = msg.Name;
                                    var payload = msg.Data;
                                    _ = Task.Run(() => ExecuteCommandHandlerAsync(name, cmdHandler, payload));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            SafeInvoke(OnError, new InvalidOperationException("消息解析或处理失败。", ex));
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常取消退出
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(
                    ref _closeArgs,
                    new CmdClientClosedEventArgs(null, null, ex, false),
                    null);
                SafeInvoke(OnFatalError, new InvalidOperationException("消费循环意外终止。", ex));
            }
            finally
            {
                Interlocked.CompareExchange(ref _lifecycleState, StateClosed, StateConnected);

                var closeArgs = _closeArgs ?? new CmdClientClosedEventArgs(
                    _ws.CloseStatus,
                    _ws.CloseStatusDescription,
                    null,
                    false);

                Exception closeException = Volatile.Read(ref _lifecycleState) == StateDisposed
                    ? (Exception)new ObjectDisposedException(nameof(CmdClient), "连接已释放。")
                    : closeArgs.Exception != null
                        ? new InvalidOperationException("WebSocket 连接因异常中断。", closeArgs.Exception)
                        : new InvalidOperationException("WebSocket 连接已关闭。");

                FailAllPendingWaiters(closeException);
                NotifyDisconnectedOnce(closeArgs);
                ReleaseCtsRef();
            }
        }

        private async Task ExecuteCommandHandlerAsync(string cmdName, Func<object, Task> handler, object data)
        {
            try
            {
                await handler(data).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SafeInvoke(OnError, new InvalidOperationException($"指令 '{cmdName}' 执行异常。", ex));
            }
        }

        private async Task TrySendRemoteCloseAckAsync()
        {
            using (var ackCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                ackCts.CancelAfter(RemoteCloseAckTimeoutMs);
                bool lockAcquired = false;
                try
                {
                    await _sendLock.WaitAsync(ackCts.Token).ConfigureAwait(false);
                    lockAcquired = true;

                    if (_ws.State == WebSocketState.CloseReceived)
                    {
                        await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Ack", ackCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch
                {
                    // 回复关闭握手失败不影响退出流程
                }
                finally
                {
                    if (lockAcquired)
                        _sendLock.Release();
                }
            }
        }

        private PendingTcsContext RegisterPendingWaiter(string cmdName, string requestId)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctx = new PendingTcsContext(cmdName, requestId, tcs);

            lock (_pendingLock)
            {
                if (_pendingClosed)
                {
                    throw _pendingCloseException ?? new InvalidOperationException("WebSocket 连接已关闭。");
                }

                if (!string.IsNullOrEmpty(requestId))
                {
                    if (_pendingByRequestId.ContainsKey(requestId))
                    {
                        throw new InvalidOperationException($"已存在相同 RequestId ('{requestId}') 的等待请求。");
                    }

                    _pendingByRequestId.Add(requestId, ctx);
                }
                else
                {
                    if (!_pendingByName.TryGetValue(cmdName, out var list))
                    {
                        list = new LinkedList<PendingTcsContext>();
                        _pendingByName.Add(cmdName, list);
                    }

                    ctx.NameNode = list.AddLast(ctx);
                }
            }

            return ctx;
        }

        private bool TryDequeuePendingWaiter(string cmdName, string requestId, out PendingTcsContext pending)
        {
            lock (_pendingLock)
            {
                if (!string.IsNullOrEmpty(requestId) && _pendingByRequestId.TryGetValue(requestId, out pending))
                {
                    _pendingByRequestId.Remove(requestId);
                    return true;
                }

                if (!string.IsNullOrEmpty(cmdName) && _pendingByName.TryGetValue(cmdName, out var list) && list.First != null)
                {
                    var firstNode = list.First;
                    pending = firstNode.Value;
                    list.RemoveFirst();
                    pending.NameNode = null;

                    if (list.Count == 0)
                    {
                        _pendingByName.Remove(cmdName);
                    }

                    return true;
                }
            }

            pending = null;
            return false;
        }

        private void RemovePendingWaiter(PendingTcsContext ctx)
        {
            lock (_pendingLock)
            {
                if (!string.IsNullOrEmpty(ctx.RequestId))
                {
                    if (_pendingByRequestId.TryGetValue(ctx.RequestId, out var existing) && ReferenceEquals(existing, ctx))
                    {
                        _pendingByRequestId.Remove(ctx.RequestId);
                    }
                }
                else if (ctx.NameNode != null && ctx.NameNode.List != null)
                {
                    var list = ctx.NameNode.List;
                    list.Remove(ctx.NameNode);
                    ctx.NameNode = null;

                    if (list.Count == 0)
                    {
                        _pendingByName.Remove(ctx.CommandName);
                    }
                }
            }
        }

        private void FailAllPendingWaiters(Exception reason)
        {
            List<PendingTcsContext> drained = null;

            lock (_pendingLock)
            {
                if (!_pendingClosed)
                {
                    _pendingClosed = true;
                    _pendingCloseException = reason;
                }

                if (_pendingByName.Count > 0 || _pendingByRequestId.Count > 0)
                {
                    drained = new List<PendingTcsContext>();

                    foreach (var list in _pendingByName.Values)
                    {
                        foreach (var item in list)
                        {
                            item.NameNode = null;
                            drained.Add(item);
                        }
                    }

                    foreach (var item in _pendingByRequestId.Values)
                    {
                        drained.Add(item);
                    }

                    _pendingByName.Clear();
                    _pendingByRequestId.Clear();
                }
            }

            if (drained == null)
                return;

            foreach (var item in drained)
            {
                item.Tcs.TrySetException(reason);
            }
        }

        private void TransitionToClosedOnConnectFailure(Exception ex)
        {
            Interlocked.CompareExchange(ref _lifecycleState, StateClosed, StateConnecting);
            FailAllPendingWaiters(new InvalidOperationException("WebSocket 连接失败。", ex));
        }

        private void NotifyDisconnectedOnce(CmdClientClosedEventArgs args)
        {
            if (Interlocked.Exchange(ref _disconnectNotified, 1) == 0)
            {
                SafeInvoke(OnDisconnected, args);
            }
        }

        private bool TryAddCtsRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _ctsRefCount);
                if (current <= 0)
                    return false;

                if (Interlocked.CompareExchange(ref _ctsRefCount, current + 1, current) == current)
                    return true;
            }
        }

        private void ReleaseCtsRef()
        {
            if (Interlocked.Decrement(ref _ctsRefCount) == 0)
            {
                _cts.Dispose();
            }
        }

        private void SafeCancelCts()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放则忽略
            }
        }

        private void SafeAbortWebSocket()
        {
            try
            {
                _ws.Abort();
            }
            catch
            {
                // 忽略已关闭或已释放时的异常
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _lifecycleState) == StateDisposed)
            {
                throw new ObjectDisposedException(nameof(CmdClient));
            }
        }

        private static void ResetMemoryStream(ref MemoryStream ms)
        {
            if (ms.Capacity <= MaxReusableMemoryStreamCapacity)
            {
                ms.SetLength(0);
                ms.Position = 0;
            }
            else
            {
                ms.Dispose();
                ms = new MemoryStream();
            }
        }

        private static void ValidateOptions(CmdClientOptions options, out Uri uri)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            if (string.IsNullOrWhiteSpace(options.Url))
                throw new ArgumentException("Url 不能为空。", nameof(options));

            if (!Uri.TryCreate(options.Url, UriKind.Absolute, out uri) ||
                (!uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) &&
                 !uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("Url 必须是有效的 ws:// 或 wss:// 绝对地址。", nameof(options));
            }

            if (options.MessageParser == null && options.MessageParserWithType == null)
                throw new ArgumentException("必须设置 MessageParser 或 MessageParserWithType。", nameof(options));

            if (options.EnableConnectTimeout && options.ConnectTimeoutSeconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "启用连接超时时，ConnectTimeoutSeconds 必须大于 0。");

            if (options.ReceiveBufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "ReceiveBufferSize 必须大于 0。");
        }

        private static void ValidateTimeout(int timeoutMs)
        {
            if (timeoutMs <= 0 && timeoutMs != Timeout.Infinite)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeoutMs),
                    timeoutMs,
                    "超时时间必须大于 0，或为 Timeout.Infinite (-1)。");
            }
        }

        private static T CastResult<T>(string cmdName, object result)
        {
            if (result == null)
            {
                if (default(T) == null)
                    return default(T);

                throw new InvalidCastException(
                    $"指令 '{cmdName}' 返回了 null，无法转换为非空值类型 {typeof(T).Name}。");
            }

            if (result is T typed)
                return typed;

            throw new InvalidCastException(
                $"指令 '{cmdName}' 数据类型不匹配：期望 {typeof(T).Name}，实际为 {result.GetType().Name}。");
        }

        private static void SafeInvoke<TArg>(Action<TArg> handler, TArg arg)
        {
            if (handler == null)
                return;

            foreach (Delegate d in handler.GetInvocationList())
            {
                try
                {
                    ((Action<TArg>)d)(arg);
                }
                catch
                {
                    // 隔离事件订阅者自身异常，防止崩溃内部收发循环
                }
            }
        }

        private readonly struct IncomingMessage
        {
            public IncomingMessage(byte[] data, WebSocketMessageType messageType)
            {
                Data = data;
                MessageType = messageType;
            }

            public byte[] Data { get; }

            public WebSocketMessageType MessageType { get; }
        }
    }
}
