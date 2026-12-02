using System;
using System.Net.WebSockets;

namespace SimpleCmdWebsocketNet
{
    /// <summary>
    /// WebSocket 连接断开事件参数。
    /// </summary>
    public class CmdClientClosedEventArgs : EventArgs
    {
        /// <summary>
        /// 初始化 <see cref="CmdClientClosedEventArgs"/> 实例。
        /// </summary>
        /// <param name="closeStatus">WebSocket 关闭状态码（若由协议握手关闭）。</param>
        /// <param name="closeStatusDescription">关闭原因描述。</param>
        /// <param name="exception">导致断开的异常（正常关闭时为 <see langword="null"/>）。</param>
        /// <param name="isClientInitiated">是否由客户端主动发起关闭或释放。</param>
        public CmdClientClosedEventArgs(
            WebSocketCloseStatus? closeStatus,
            string closeStatusDescription,
            Exception exception,
            bool isClientInitiated)
        {
            CloseStatus = closeStatus;
            CloseStatusDescription = closeStatusDescription;
            Exception = exception;
            IsClientInitiated = isClientInitiated;
        }

        /// <summary>
        /// WebSocket 关闭状态码（若服务端或客户端发送了 Close 帧）。
        /// </summary>
        public WebSocketCloseStatus? CloseStatus { get; }

        /// <summary>
        /// 关闭状态描述信息。
        /// </summary>
        public string CloseStatusDescription { get; }

        /// <summary>
        /// 导致连接异常中断的异常对象；正常关闭时为 <see langword="null"/>。
        /// </summary>
        public Exception Exception { get; }

        /// <summary>
        /// 指示本次断开是否由客户端主动调用关闭或释放触发。
        /// </summary>
        public bool IsClientInitiated { get; }
    }
}
