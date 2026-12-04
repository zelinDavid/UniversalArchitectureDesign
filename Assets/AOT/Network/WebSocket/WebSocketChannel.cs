using System;
using UnityWebSocket;

namespace Game.AOT.Network
{
    /// <summary>
    /// WebSocket 通道，底层使用 UnityWebSocket（全平台，含 WebGL）。
    /// 事件由 UnityWebSocket 内部的 WebSocketManager 在主线程派发。
    /// </summary>
    public sealed class WebSocketChannel : IMessageChannel
    {
        private readonly string address;
        private IWebSocket socket;
        private volatile ChannelState state = ChannelState.Closed;
        private bool disposed;

        /// <param name="address">完整地址，例如 ws://127.0.0.1:8080/ws 或 wss://host/ws。</param>
        public WebSocketChannel(string address)
        {
            if (string.IsNullOrEmpty(address)) throw new ArgumentException("address is empty", nameof(address));
            this.address = address;
        }

        public ChannelState State => GetState();

        public bool IsConnected => GetState() == ChannelState.Open;

        public event Action OnOpen;
        public event Action<byte[]> OnMessage;
        public event Action<ChannelCloseInfo> OnClose;
        public event Action<Exception> OnError;

        public void Connect()
        {
            if (disposed) throw new ObjectDisposedException(nameof(WebSocketChannel));
            if (state != ChannelState.Closed) return;

            state = ChannelState.Connecting;
            socket = new WebSocket(address);
            socket.OnOpen += HandleOpen;
            socket.OnMessage += HandleMessage;
            socket.OnClose += HandleClose;
            socket.OnError += HandleError;
            socket.ConnectAsync();
        }

        public void Send(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            var s = socket;
            if (s == null || s.ReadyState != WebSocketState.Open)
                throw new InvalidOperationException("WebSocket channel is not open");

            s.SendAsync(data);
        }

        public void Close()
        {
            var s = socket;
            if (s == null) return;
            if (state == ChannelState.Closed || state == ChannelState.Closing) return;

            state = ChannelState.Closing;
            s.CloseAsync();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            var s = socket;
            if (s != null)
            {
                s.OnOpen -= HandleOpen;
                s.OnMessage -= HandleMessage;
                s.OnClose -= HandleClose;
                s.OnError -= HandleError;
                s.CloseAsync();
            }

            socket = null;
            state = ChannelState.Closed;
        }

        private ChannelState GetState()
        {
            var s = socket;
            if (s == null) return state;

            switch (s.ReadyState)
            {
                case WebSocketState.Connecting: return ChannelState.Connecting;
                case WebSocketState.Open: return ChannelState.Open;
                case WebSocketState.Closing: return ChannelState.Closing;
                default: return ChannelState.Closed;
            }
        }

        private void HandleOpen(object sender, OpenEventArgs e)
        {
            state = ChannelState.Open;
            OnOpen?.Invoke();
        }

        private void HandleMessage(object sender, MessageEventArgs e)
        {
            OnMessage?.Invoke(e.RawData ?? Array.Empty<byte>());
        }

        private void HandleClose(object sender, CloseEventArgs e)
        {
            state = ChannelState.Closed;
            OnClose?.Invoke(new ChannelCloseInfo(e.Code, e.Reason));
        }

        private void HandleError(object sender, ErrorEventArgs e)
        {
            OnError?.Invoke(e.Exception ?? new Exception(e.Message));
        }
    }
}
