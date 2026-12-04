using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.HotUpdate.Network
{
    /// <summary>
    /// 消息路由：msgId → 处理函数。
    /// 所有回调都在主线程执行，可以安全访问 Unity API。
    /// </summary>
    public sealed class MessageRouter
    {
        private readonly Dictionary<int, Action<byte[]>> handlers = new Dictionary<int, Action<byte[]>>();

        /// <summary>注册消息处理函数。同一 msgId 重复注册会覆盖。</summary>
        public void Register(int msgId, Action<byte[]> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            handlers[msgId] = handler;
        }

        /// <summary>注销消息处理函数。</summary>
        public void Unregister(int msgId)
        {
            handlers.Remove(msgId);
        }

        /// <summary>是否已注册该消息。</summary>
        public bool HasHandler(int msgId)
        {
            return handlers.ContainsKey(msgId);
        }

        /// <summary>分发一条消息。未注册的消息会被忽略。</summary>
        public void Dispatch(int msgId, byte[] body)
        {
            if (!handlers.TryGetValue(msgId, out var handler))
                return;

            try
            {
                handler(body);
            }
            catch (Exception e)
            {
                // 单个业务处理的异常不能影响后续消息
                Debug.LogException(e);
            }
        }

        /// <summary>清空所有注册。</summary>
        public void Clear()
        {
            handlers.Clear();
        }
    }
}
