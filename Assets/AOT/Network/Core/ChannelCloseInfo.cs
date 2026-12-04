namespace Game.AOT.Network
{
    /// <summary>通道关闭信息。</summary>
    public readonly struct ChannelCloseInfo
    {
        /// <summary>关闭码：0 正常关闭，-1 发生错误，-2 平台不支持，其余由具体协议定义。</summary>
        public readonly int Code;

        /// <summary>关闭原因。</summary>
        public readonly string Reason;

        public ChannelCloseInfo(int code, string reason)
        {
            Code = code;
            Reason = reason;
        }
    }
}
