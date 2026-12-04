namespace Game.AOT.Network
{
    /// <summary>通道生命周期状态。</summary>
    public enum ChannelState
    {
        Closed = 0,
        Connecting = 1,
        Open = 2,
        Closing = 3,
    }
}
