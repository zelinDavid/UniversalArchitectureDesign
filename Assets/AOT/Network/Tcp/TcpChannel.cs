#if UNITY_EDITOR || !UNITY_WEBGL
using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Game.AOT.Network
{
    /// <summary>
    /// TCP 长连接通道，消息按 4 字节长度头分帧（见 FrameCodec）。
    /// WebGL 平台无法使用裸 TCP，此时 Connect 会通过 OnError 报告不支持。
    /// </summary>
    public sealed class TcpChannel : IMessageChannel
    {
        private readonly string host;
        private readonly int port;
        private readonly int connectTimeoutMs;

        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private TcpClient client;
        private NetworkStream stream;
        private CancellationTokenSource cts;
        private volatile ChannelState state = ChannelState.Closed;
        private bool disposed;

        public TcpChannel(string host, int port, int connectTimeoutMs = 10000)
        {
            if (string.IsNullOrEmpty(host)) throw new ArgumentException("host is empty", nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));

            this.host = host;
            this.port = port;
            this.connectTimeoutMs = connectTimeoutMs;
        }

        public ChannelState State => state;

        public bool IsConnected => state == ChannelState.Open;

        public event Action OnOpen;
        public event Action<byte[]> OnMessage;
        public event Action<ChannelCloseInfo> OnClose;
        public event Action<Exception> OnError;

        public void Connect()
        {
            if (disposed) throw new ObjectDisposedException(nameof(TcpChannel));
            if (state != ChannelState.Closed) return;

            state = ChannelState.Connecting;
            _ = ConnectAsync();
        }

        private async Task ConnectAsync()
        {
            TcpClient tcp = null;
            try
            {
                tcp = new TcpClient { NoDelay = true };
                var connectTask = tcp.ConnectAsync(host, port);
                var completed = await Task.WhenAny(connectTask, Task.Delay(connectTimeoutMs)).ConfigureAwait(false);

                if (completed != connectTask)
                {
                    tcp.Close();
                    throw new TimeoutException("TCP connect timeout: " + host + ":" + port);
                }

                await connectTask.ConfigureAwait(false);

                client = tcp;
                stream = tcp.GetStream();
                cts = new CancellationTokenSource();
                state = ChannelState.Open;

                NetworkDispatcher.Post(() => OnOpen?.Invoke());
                _ = ReceiveLoopAsync(cts.Token);
            }
            catch (Exception e)
            {
                tcp?.Close();
                Fail(e);
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            var decoder = new FrameDecoder();
            var buffer = new byte[8192];

            try
            {
                while (!token.IsCancellationRequested && state == ChannelState.Open)
                {
                    var s = stream;
                    if (s == null) break;

                    int read = await s.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                    if (read <= 0) break;

                    decoder.Append(buffer, 0, read);
                    while (decoder.TryDecode(out var payload))
                    {
                        var data = payload;
                        NetworkDispatcher.Post(() => OnMessage?.Invoke(data));
                    }
                }

                CloseInternal(0, "remote closed");
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        public void Send(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (state != ChannelState.Open) throw new InvalidOperationException("TCP channel is not open");

            _ = SendAsync(FrameCodec.Wrap(data));
        }

        private async Task SendAsync(byte[] frame)
        {
            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var s = stream;
                if (s == null || state != ChannelState.Open) return;

                await s.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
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
            stream?.Dispose();
            client?.Close();
            cts?.Dispose();
            stream = null;
            client = null;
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
    /// <summary>WebGL 平台不支持裸 TCP，该实现仅用于保证跨平台编译与调用一致。</summary>
    public sealed class TcpChannel : IMessageChannel
    {
        public TcpChannel(string host, int port, int connectTimeoutMs = 10000) { }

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
            var e = new PlatformNotSupportedException("TCP is not supported on WebGL platform.");
            NetworkDispatcher.Post(() => OnError?.Invoke(e));
            NetworkDispatcher.Post(() => OnClose?.Invoke(new ChannelCloseInfo(-2, e.Message)));
        }

        public void Send(byte[] data) => throw new PlatformNotSupportedException("TCP is not supported on WebGL platform.");

        public void Close() { }

        public void Dispose() { }
    }
}
#endif
