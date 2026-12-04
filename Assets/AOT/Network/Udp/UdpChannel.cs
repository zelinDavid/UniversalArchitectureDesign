#if UNITY_EDITOR || !UNITY_WEBGL
using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Game.AOT.Network
{
    /// <summary>
    /// UDP 数据报通道：一个数据报对应一次 OnMessage，不做分帧（应用层自行控制包大小）。
    /// UDP 无握手，Connect 成功后立即触发 OnOpen；WebGL 平台不可用。
    /// </summary>
    public sealed class UdpChannel : IMessageChannel
    {
        private readonly string host;
        private readonly int port;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);

        private UdpClient udp;
        private CancellationTokenSource cts;
        private volatile ChannelState state = ChannelState.Closed;
        private bool disposed;

        public UdpChannel(string host, int port)
        {
            if (string.IsNullOrEmpty(host)) throw new ArgumentException("host is empty", nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));

            this.host = host;
            this.port = port;
        }

        public ChannelState State => state;

        public bool IsConnected => state == ChannelState.Open;

        public event Action OnOpen;
        public event Action<byte[]> OnMessage;
        public event Action<ChannelCloseInfo> OnClose;
        public event Action<Exception> OnError;

        public void Connect()
        {
            if (disposed) throw new ObjectDisposedException(nameof(UdpChannel));
            if (state != ChannelState.Closed) return;

            state = ChannelState.Connecting;
            try
            {
                udp = new UdpClient();
                udp.Connect(host, port);
                cts = new CancellationTokenSource();
                state = ChannelState.Open;

                NetworkDispatcher.Post(() => OnOpen?.Invoke());
                _ = ReceiveLoopAsync(cts.Token);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var u = udp;
                    if (u == null) break;

                    var result = await u.ReceiveAsync().ConfigureAwait(false);
                    var data = result.Buffer;
                    NetworkDispatcher.Post(() => OnMessage?.Invoke(data));
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested) Fail(e);
            }
        }

        public void Send(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (state != ChannelState.Open) throw new InvalidOperationException("UDP channel is not open");

            _ = SendAsync(data);
        }

        private async Task SendAsync(byte[] data)
        {
            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var u = udp;
                if (u == null || state != ChannelState.Open) return;

                await u.SendAsync(data, data.Length).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                sendLock.Release();
            }
        }

        public void Close()
        {
            CloseInternal(0, "closed by client");
        }

        private void CloseInternal(int code, string reason)
        {
            if (state == ChannelState.Closed || state == ChannelState.Closing) return;

            state = ChannelState.Closing;
            Cleanup();
            state = ChannelState.Closed;
            NetworkDispatcher.Post(() => OnClose?.Invoke(new ChannelCloseInfo(code, reason)));
        }

        private void Fail(Exception e)
        {
            if (state == ChannelState.Closed || state == ChannelState.Closing) return;

            state = ChannelState.Closed;
            Cleanup();
            NetworkDispatcher.Post(() => OnError?.Invoke(e));
            NetworkDispatcher.Post(() => OnClose?.Invoke(new ChannelCloseInfo(-1, e.Message)));
        }

        private void Cleanup()
        {
            cts?.Cancel();
            udp?.Close();
            cts?.Dispose();
            udp = null;
            cts = null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            Close();
            sendLock.Dispose();
        }
    }
}
#else
using System;

namespace Game.AOT.Network
{
    /// <summary>WebGL 平台不支持裸 UDP，该实现仅用于保证跨平台编译与调用一致。</summary>
    public sealed class UdpChannel : IMessageChannel
    {
        public UdpChannel(string host, int port) { }

        public ChannelState State => ChannelState.Closed;

        public bool IsConnected => false;

#pragma warning disable 67
        public event Action OnOpen;
        public event Action<byte[]> OnMessage;
        public event Action<ChannelCloseInfo> OnClose;
        public event Action<Exception> OnError;
#pragma warning restore 67

        public void Connect()
        {
            var e = new PlatformNotSupportedException("UDP is not supported on WebGL platform.");
            NetworkDispatcher.Post(() => OnError?.Invoke(e));
            NetworkDispatcher.Post(() => OnClose?.Invoke(new ChannelCloseInfo(-2, e.Message)));
        }

        public void Send(byte[] data) => throw new PlatformNotSupportedException("UDP is not supported on WebGL platform.");

        public void Close() { }

        public void Dispose() { }
    }
}
#endif
