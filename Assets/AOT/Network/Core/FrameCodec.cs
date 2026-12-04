using System;

namespace Game.AOT.Network
{
    /// <summary>
    /// TCP 消息分帧协议：4 字节小端长度头 + 原始 payload。
    /// 与业务协议无关，热更层只需要负责把业务对象序列化成 byte[]。
    /// </summary>
    public static class FrameCodec
    {
        public const int HeaderSize = 4;

        /// <summary>单帧最大长度，防止恶意超长包撑爆内存。</summary>
        public const int MaxFrameSize = 4 * 1024 * 1024;

        /// <summary>给 payload 加上长度头。</summary>
        public static byte[] Wrap(byte[] payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (payload.Length > MaxFrameSize) throw new ArgumentException("payload exceeds max frame size", nameof(payload));

            var frame = new byte[HeaderSize + payload.Length];
            int size = payload.Length;
            frame[0] = (byte)size;
            frame[1] = (byte)(size >> 8);
            frame[2] = (byte)(size >> 16);
            frame[3] = (byte)(size >> 24);
            Buffer.BlockCopy(payload, 0, frame, HeaderSize, size);
            return frame;
        }
    }

    /// <summary>
    /// TCP 接收侧的粘包/拆包解码器。
    /// 非线程安全：只允许在同一个读线程内使用。
    /// </summary>
    public sealed class FrameDecoder
    {
        private byte[] buffer = new byte[4096];
        private int length;

        /// <summary>追加从网络读到的原始字节。</summary>
        public void Append(byte[] data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (count <= 0) return;

            EnsureCapacity(length + count);
            Buffer.BlockCopy(data, offset, buffer, length, count);
            length += count;
        }

        /// <summary>尝试取出一个完整帧；返回 false 表示当前数据还不够。</summary>
        public bool TryDecode(out byte[] payload)
        {
            payload = null;
            if (length < FrameCodec.HeaderSize) return false;

            int size = buffer[0] | (buffer[1] << 8) | (buffer[2] << 16) | (buffer[3] << 24);
            if (size < 0 || size > FrameCodec.MaxFrameSize)
                throw new InvalidOperationException("invalid frame size: " + size);

            int total = FrameCodec.HeaderSize + size;
            if (length < total) return false;

            if (size > 0)
            {
                payload = new byte[size];
                Buffer.BlockCopy(buffer, FrameCodec.HeaderSize, payload, 0, size);
            }
            else
            {
                payload = Array.Empty<byte>();
            }

            int remaining = length - total;
            if (remaining > 0)
                Buffer.BlockCopy(buffer, total, buffer, 0, remaining);
            length = remaining;
            return true;
        }

        private void EnsureCapacity(int required)
        {
            if (buffer.Length >= required) return;

            int size = buffer.Length;
            while (size < required) size *= 2;

            var expanded = new byte[size];
            Buffer.BlockCopy(buffer, 0, expanded, 0, length);
            buffer = expanded;
        }
    }
}
