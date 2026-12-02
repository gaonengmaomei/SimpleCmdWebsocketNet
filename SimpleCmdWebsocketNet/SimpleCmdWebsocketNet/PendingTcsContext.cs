using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SimpleCmdWebsocketNet
{
    /// <summary>
    /// 表示一个等待响应的异步上下文。
    /// </summary>
    internal sealed class PendingTcsContext
    {
        public PendingTcsContext(string commandName, string requestId, TaskCompletionSource<object> tcs)
        {
            CommandName = commandName;
            RequestId = requestId;
            Tcs = tcs;
            CreateTime = DateTime.UtcNow;
        }

        public string CommandName { get; }

        public string RequestId { get; }

        public TaskCompletionSource<object> Tcs { get; }

        public DateTime CreateTime { get; }

        public LinkedListNode<PendingTcsContext> NameNode { get; set; }
    }
}
