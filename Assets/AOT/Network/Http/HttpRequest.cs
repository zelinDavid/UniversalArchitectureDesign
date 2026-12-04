using System.Collections.Generic;

namespace Game.AOT.Network
{
    /// <summary>HTTP 请求方法。</summary>
    public enum HttpMethod
    {
        Get,
        Post,
        Put,
        Delete,
        Head,
        Patch,
    }

    /// <summary>
    /// 一次 HTTP 请求的参数描述。热更层只描述请求，收发与结果解析交给 HttpClient。
    /// </summary>
    public sealed class HttpRequest
    {
        public HttpMethod Method = HttpMethod.Get;

        public string Url;

        /// <summary>请求体原文；GET 等无体请求留空。</summary>
        public string Body;

        public string ContentType = "application/json";

        public int TimeoutSeconds = 15;

        /// <summary>额外的请求头。</summary>
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>();
    }
}
