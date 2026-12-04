using System;

namespace Game.AOT.Network
{
    /// <summary>
    /// 长连接消息通道统一接口。TCP / UDP / WebSocket 都实现它，
    /// 热更层面向接口编程，按配置切换底层协议。
    /// 约定：所有事件保证在 Unity 主线程触发；Send 允许从任意线程调用。
    /// </summary>
    public interface IMessageChannel : IDisposable
    {
        /// <summary>当前通道状态。</summary>
        ChannelState State { get; }

        /// <summary>是否已连接。</summary>
        bool IsConnected { get; }

        /// <summary>连接建立（UDP 在 Connect 后立即触发，无握手）。</summary>
        event Action OnOpen;

        /// <summary>收到一条完整消息（TCP 已按分帧协议拆包，UDP 为一个数据报，WebSocket 为一条消息）。</summary>
        event Action<byte[]> OnMessage;

        /// <summary>连接关闭。</summary>
        event Action<ChannelCloseInfo> OnClose;

        /// <summary>发生错误。</summary>
        event Action<Exception> OnError;

        /// <summary>发起连接。重复调用会被忽略。</summary>
        void Connect();

        /// <summary>发送一条消息（TCP 内部会自动加分帧头）。</summary>
        void Send(byte[] data);

        /// <summary>主动关闭连接。</summary>
        void Close();
    }
}
