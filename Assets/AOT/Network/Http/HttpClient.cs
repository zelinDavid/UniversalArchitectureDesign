using System;
using System.Text;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Game.AOT.Network
{
    /// <summary>
    /// 基于 UnityWebRequest 的 HTTP/HTTPS 客户端。
    /// 全平台可用（含 WebGL），必须在 Unity 主线程调用。
    /// </summary>
    public static class HttpClient
    {
        /// <summary>发起一次 HTTP 请求。</summary>
        public static async Task<HttpResult> SendAsync(HttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrEmpty(request.Url)) throw new ArgumentException("request url is empty", nameof(request));

            using var www = CreateWebRequest(request);
            var operation = www.SendWebRequest();
            while (!operation.isDone)
                await Task.Yield();

            return BuildResult(www);
        }

        /// <summary>便捷 GET。</summary>
        public static Task<HttpResult> GetAsync(string url, int timeoutSeconds = 15)
        {
            return SendAsync(new HttpRequest
            {
                Method = HttpMethod.Get,
                Url = url,
                TimeoutSeconds = timeoutSeconds,
            });
        }

        /// <summary>便捷 JSON POST。</summary>
        public static Task<HttpResult> PostJsonAsync(string url, string json, int timeoutSeconds = 15)
        {
            return SendAsync(new HttpRequest
            {
                Method = HttpMethod.Post,
                Url = url,
                Body = json,
                ContentType = "application/json",
                TimeoutSeconds = timeoutSeconds,
            });
        }

        private static UnityWebRequest CreateWebRequest(HttpRequest request)
        {
            var www = new UnityWebRequest(request.Url, ToMethodString(request.Method));
            www.downloadHandler = new DownloadHandlerBuffer();

            if (!string.IsNullOrEmpty(request.Body))
            {
                www.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(request.Body));
                www.SetRequestHeader("Content-Type", request.ContentType);
            }

            foreach (var header in request.Headers)
                www.SetRequestHeader(header.Key, header.Value);

            www.timeout = request.TimeoutSeconds;
            return www;
        }

        private static HttpResult BuildResult(UnityWebRequest www)
        {
            var result = new HttpResult
            {
                Success = www.result == UnityWebRequest.Result.Success,
                StatusCode = www.responseCode,
                Error = www.error,
            };

            if (www.downloadHandler != null)
            {
                result.Text = www.downloadHandler.text;
                result.Data = www.downloadHandler.data;
            }

            if (!result.Success && string.IsNullOrEmpty(result.Error))
                result.Error = "HTTP " + result.StatusCode;

            return result;
        }

        private static string ToMethodString(HttpMethod method)
        {
            switch (method)
            {
                case HttpMethod.Post: return UnityWebRequest.kHttpVerbPOST;
                case HttpMethod.Put: return UnityWebRequest.kHttpVerbPUT;
                case HttpMethod.Delete: return UnityWebRequest.kHttpVerbDELETE;
                case HttpMethod.Head: return UnityWebRequest.kHttpVerbHEAD;
                case HttpMethod.Patch: return "PATCH";
                default: return UnityWebRequest.kHttpVerbGET;
            }
        }
    }
}
