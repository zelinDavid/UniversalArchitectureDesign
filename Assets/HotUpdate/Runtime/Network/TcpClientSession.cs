using System;
using Game.AOT.Network;
using UnityEngine;

namespace Game.HotUpdate.Network
{
    /// <summary>会话状态（比底层通道多了重连中的状态）。</summary>
    public enum SessionState
    {
        Disconnected,
        Connecting,
        Connected,
        Reconnecting,
    }

    /// <summary>
    /// 热更侧 TCP 会话：连接管理 + 心跳 + 心跳超时检测 + 自动重连 + 消息路由。
    ///
    /// 必须由主线程驱动：
    ///   session.Tick(Time.unscaledDeltaTime);   // 每帧调用
    ///
    /// 分发关系：
    ///   AOT TcpChannel（byte[] 收发/分帧） → 本类（心跳/重连/路由） → 业务 Handler
    /// </summary>
    public sealed class TcpClientSession : IDisposable
    {
        private readonly NetworkConfig config;
        private readonly TcpChannel channel;
        private readonly MessageRouter router = new MessageRouter();
        private readonly System.Random random = new System.Random();

        private SessionState state = SessionState.Disconnected;
        private bool disposed;
        private bool userClosed;

        private float sinceLastHeartbeat;
        private float sinceLastReceive;
        private float reconnectDelay;
        private float reconnectTimer;
        private int reconnectAttempts;
        private ChannelCloseInfo? pendingCloseInfo;

        public TcpClientSession(NetworkConfig config)
        {
            this.config = config ?? throw new ArgumentNullException(nameof(config));

            channel = new TcpChannel(this.config.Host, this.config.Port, this.config.ConnectTimeoutMs);
            channel.OnOpen += HandleChannelOpen;
            channel.OnMessage += HandleChannelMessage;
            channel.OnClose += HandleChannelClose;
            channel.OnError += HandleChannelError;
        }

        /// <summary>当前会话状态。</summary>
        public SessionState State => state;

        /// <summary>消息路由，业务模块通过它注册消息处理函数。</summary>
        public MessageRouter Router => router;

        /// <summary>连接建立（含重连成功）。</summary>
        public event Action OnConnected;

        /// <summary>连接断开（每次断开都会触发；是否随后重连见 State）。</summary>
        public event Action<ChannelCloseInfo> OnDisconnected;

        /// <summary>收到业务消息（已解析掉 msgId 头；心跳应答不会触发）。用于全局旁路，如日志/统计。</summary>
        public event Action<int, byte[]> OnMessage;

        /// <summary>底层错误。</summary>
        public event Action<Exception> OnError;

        /// <summary>发起连接。连接中/已连接时调用会被忽略；重连等待中调用会立即重连。</summary>
        public void Connect()
        {
            if (disposed) throw new ObjectDisposedException(nameof(TcpClientSession));

            userClosed = false;

            if (state == SessionState.Connected || state == SessionState.Connecting)
                return;

            if (state == SessionState.Reconnecting)
            {
                reconnectTimer = 0f;
                return;
            }

            reconnectAttempts = 0;
            reconnectDelay = config.ReconnectInitialDelaySeconds;
            reconnectTimer = 0f;
            state = SessionState.Connecting;
            channel.Connect();
        }

        /// <summary>主线程每帧驱动心跳与重连计时。</summary>
        public void Tick(float deltaTime)
        {
            if (disposed || deltaTime <= 0f) return;

            switch (state)
            {
                case SessionState.Connected:
                    TickConnected(deltaTime);
                    break;
                case SessionState.Reconnecting:
                    TickReconnect(deltaTime);
                    break;
            }
        }

        /// <summary>发送一条业务消息。未连接时返回 false，不抛异常。</summary>
        public bool Send(int msgId, byte[] body)
        {
            if (disposed || state != SessionState.Connected)
                return false;

            try
            {
                channel.Send(ProtocolCodec.Encode(msgId, body));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Network] send failed: " + e.Message);
                return false;
            }
        }

        /// <summary>主动关闭连接，并停止自动重连。</summary>
        public void Close()
        {
            userClosed = true;
            state = SessionState.Disconnected;
            channel.Close();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            userClosed = true;

            channel.OnOpen -= HandleChannelOpen;
            channel.OnMessage -= HandleChannelMessage;
            channel.OnClose -= HandleChannelClose;
            channel.OnError -= HandleChannelError;
            channel.Dispose();

            router.Clear();
        }

        private void TickConnected(float deltaTime)
        {
            sinceLastHeartbeat += deltaTime;
            sinceLastReceive += deltaTime;

            // 超过心跳超时时间（默认 30 秒 = 3 个心跳周期）没收到任何服务端消息 → 判定断线
            if (sinceLastReceive >= config.HeartbeatTimeoutSeconds)
            {
                Debug.LogWarning("[Network] heartbeat timeout (" + config.HeartbeatTimeoutSeconds + "s)");
                DropConnection(-3, "heartbeat timeout");
                return;
            }

            if (sinceLastHeartbeat >= config.HeartbeatIntervalSeconds)
            {
                sinceLastHeartbeat = 0f;
                if (!Send(config.HeartbeatMsgId, null))
                    DropConnection(-3, "heartbeat send failed");
            }
        }

        private void TickReconnect(float deltaTime)
        {
            reconnectTimer -= deltaTime;
            if (reconnectTimer > 0f) return;

            state = SessionState.Connecting;
            channel.Connect();
        }

        /// <summary>主动断开连接，并带上原因（配合 channel.Close 同步回调的 OnClose）。</summary>
        private void DropConnection(int code, string reason)
        {
            pendingCloseInfo = new ChannelCloseInfo(code, reason);
            channel.Close();
            pendingCloseInfo = null;
        }

        private void HandleChannelOpen()
        {
            state = SessionState.Connected;
            reconnectAttempts = 0;
            reconnectDelay = config.ReconnectInitialDelaySeconds;
            sinceLastHeartbeat = 0f;
            sinceLastReceive = 0f;
            OnConnected?.Invoke();
        }

        private void HandleChannelMessage(byte[] packet)
        {
            sinceLastReceive = 0f;

            if (!ProtocolCodec.TryDecode(packet, out int msgId, out byte[] body))
            {
                Debug.LogWarning("[Network] invalid packet, length=" + (packet == null ? 0 : packet.Length));
                return;
            }

            if (msgId == config.HeartbeatAckMsgId)
                return;

            router.Dispatch(msgId, body);
            OnMessage?.Invoke(msgId, body);
        }

        private void HandleChannelClose(ChannelCloseInfo info)
        {
            if (pendingCloseInfo.HasValue)
                info = pendingCloseInfo.Value;

            state = SessionState.Disconnected;
            OnDisconnected?.Invoke(info);

            if (!disposed && !userClosed && config.AutoReconnect)
                ScheduleReconnect();
        }

        private void HandleChannelError(Exception e)
        {
            Debug.LogWarning("[Network] " + e.Message);
            OnError?.Invoke(e);
        }

        private void ScheduleReconnect()
        {
            if (config.MaxReconnectAttempts > 0 && reconnectAttempts >= config.MaxReconnectAttempts)
            {
                Debug.LogWarning("[Network] max reconnect attempts reached: " + reconnectAttempts);
                return;
            }

            reconnectAttempts++;

            // 指数退避 + ±抖动
            float baseDelay = Math.Min(reconnectDelay, config.ReconnectMaxDelaySeconds);
            double jitter = 1.0 + (random.NextDouble() * 2.0 - 1.0) * config.ReconnectJitter;
            float delay = (float)Math.Max(0.1, baseDelay * jitter);

            reconnectDelay = Math.Min(baseDelay * config.ReconnectBackoffMultiplier, config.ReconnectMaxDelaySeconds);
            reconnectTimer = delay;
            state = SessionState.Reconnecting;

            Debug.Log("[Network] reconnect #" + reconnectAttempts + " in " + delay.ToString("F1") + "s");
        }
    }
}
