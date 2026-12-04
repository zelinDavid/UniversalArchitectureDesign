namespace Game.AOT.Network
{
    /// <summary>HTTP 请求结果。</summary>
    public sealed class HttpResult
    {
        /// <summary>是否拿到 2xx/3xx 成功响应。</summary>
        public bool Success;

        /// <summary>HTTP 状态码；网络层失败时为 0。</summary>
        public long StatusCode;

        /// <summary>响应正文（UTF-8 文本）。</summary>
        public string Text;

        /// <summary>响应正文原始字节。</summary>
        public byte[] Data;

        /// <summary>失败原因（网络错误或非成功状态码）。</summary>
        public string Error;
    }
}
