namespace SimpleCmdWebsocketNet
{
    /// <summary>
    /// 服务端消息的解析结果。
    /// </summary>
    public class MessageParseResult
    {
        /// <summary>
        /// 指令名称，用于匹配等待中的请求或已注册的指令处理器。
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// 可选的请求关联标识（RequestId / CorrelationId）。
        /// 当存在同名指令并发请求时，可在发送与解析时同时提供该标识以实现精准乱序匹配；
        /// 若为空，则按 <see cref="Name"/> 以先进先出（FIFO）顺序匹配。
        /// </summary>
        public string RequestId { get; set; }

        /// <summary>
        /// 解析后的消息数据负载。
        /// </summary>
        public object Data { get; set; }
    }
}
