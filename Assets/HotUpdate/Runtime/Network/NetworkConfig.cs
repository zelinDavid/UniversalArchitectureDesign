namespace Game.HotUpdate.Network
{
    /// <summary>
    /// 网络参数。默认值取自移动端网游的行业常见取值，按项目实际情况调整。
    /// </summary>
    public sealed class NetworkConfig
    {
        /// <summary>服务器地址。</summary>
        public string Host = "127.0.0.1";

        /// <summary>服务器端口。</summary>
        public int Port = 9000;

        /// <summary>
        /// TCP 连接超时（毫秒）。
        /// 行业常见 5~10 秒；移动弱网下过短会误判，取 10 秒。
        /// </summary>
        public int ConnectTimeoutMs = 10000;

        /// <summary>
        /// 心跳发送间隔（秒）。
        /// 移动网游常见 10~30 秒；太频繁费电、太稀疏发现断线慢，取 10 秒。
        /// </summary>
        public float HeartbeatIntervalSeconds = 10f;

        /// <summary>
        /// 心跳超时（秒）：超过该时间没收到任何服务端消息即判定断线。
        /// 行业常见做法是 3 个心跳周期，即 30 秒。
        /// </summary>
        public float HeartbeatTimeoutSeconds = 30f;

        /// <summary>断线后是否自动重连。</summary>
        public bool AutoReconnect = true;

        /// <summary>
        /// 首次重连延迟（秒）。
        /// 行业常见 1 秒起步，避免连接刚断就立刻重连。
        /// </summary>
        public float ReconnectInitialDelaySeconds = 1f;

        /// <summary>
        /// 重连最大延迟（秒）。
        /// 指数退避封顶，行业常见 30~60 秒，取 30 秒。
        /// </summary>
        public float ReconnectMaxDelaySeconds = 30f;

        /// <summary>
        /// 重连退避倍数。
        /// 2 表示延迟序列为 1s、2s、4s、8s、16s、30s(封顶)。
        /// </summary>
        public float ReconnectBackoffMultiplier = 2f;

        /// <summary>
        /// 重连抖动的随机幅度（±比例）。
        /// 0.2 表示实际延迟在基准值上下浮动 20%，避免大量客户端同时重连造成雪崩。
        /// </summary>
        public float ReconnectJitter = 0.2f;

        /// <summary>最大连续重连次数，0 表示无限重试（前台游戏通常无限，直到用户退出）。</summary>
        public int MaxReconnectAttempts = 0;

        /// <summary>心跳请求的消息 ID。</summary>
        public int HeartbeatMsgId = ProtocolCodec.HeartbeatMsgId;

        /// <summary>心跳应答的消息 ID。</summary>
        public int HeartbeatAckMsgId = ProtocolCodec.HeartbeatAckMsgId;
    }
}
