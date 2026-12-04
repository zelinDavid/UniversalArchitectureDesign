using System;

namespace Game.HotUpdate.Network
{
    /// <summary>
    /// 业务层协议结构。
    /// 线上完整包 = [length:4][msgId:4][body]，其中 length 与拆包由 AOT 的 FrameCodec 负责，
    /// 本类只处理业务包头：4 字节小端 msgId + body。
    ///
    /// 约定：
    /// - msgId &lt; 100 为系统消息（心跳等），业务消息从 100 开始分配；
    /// - body 的序列化建议用 Protobuf / FlatBuffers 生成代码，示例见下方注释。
    /// </summary>
    public static class ProtocolCodec
    {
        /// <summary>心跳请求（客户端 → 服务端），body 为空。</summary>
        public const int HeartbeatMsgId = 1;

        /// <summary>心跳应答（服务端 → 客户端），body 为空。</summary>
        public const int HeartbeatAckMsgId = 2;

        /// <summary>业务包头长度：msgId 占 4 字节。</summary>
        public const int HeaderSize = 4;

        /// <summary>把 msgId 和 body 打包成业务包体（不含 AOT 分帧头）。</summary>
        public static byte[] Encode(int msgId, byte[] body)
        {
            int bodyLength = body == null ? 0 : body.Length;
            var data = new byte[HeaderSize + bodyLength];

            data[0] = (byte)msgId;
            data[1] = (byte)(msgId >> 8);
            data[2] = (byte)(msgId >> 16);
            data[3] = (byte)(msgId >> 24);

            if (bodyLength > 0)
                Buffer.BlockCopy(body, 0, data, HeaderSize, bodyLength);

            return data;
        }

        /// <summary>解析业务包体（AOT 已去掉分帧头）。</summary>
        public static bool TryDecode(byte[] packet, out int msgId, out byte[] body)
        {
            msgId = 0;
            body = Array.Empty<byte>();

            if (packet == null || packet.Length < HeaderSize)
                return false;

            msgId = packet[0] | (packet[1] << 8) | (packet[2] << 16) | (packet[3] << 24);

            int bodyLength = packet.Length - HeaderSize;
            if (bodyLength > 0)
            {
                body = new byte[bodyLength];
                Buffer.BlockCopy(packet, HeaderSize, body, 0, bodyLength);
            }

            return true;
        }
    }
}

// ---------------------------------------------------------------------------
// body 序列化示例（正式项目建议用 Protobuf / FlatBuffers，不要手写二进制）：
//
// 写：
//   using var stream = new System.IO.MemoryStream();
//   using var writer = new System.IO.BinaryWriter(stream);
//   writer.Write(playerId);       // int32，小端
//   writer.Write(nickname);       // 长度前缀 + UTF8
//   writer.Write(level);
//   byte[] body = stream.ToArray();
//
// 读：
//   using var reader = new System.IO.BinaryReader(new System.IO.MemoryStream(body));
//   int playerId = reader.ReadInt32();
//   string nickname = reader.ReadString();
//   int level = reader.ReadInt32();
// ---------------------------------------------------------------------------
