using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace Game.AOT.Boot
{
    /// <summary>
    /// StreamingAssets 读取工具：Android 的 StreamingAssets 在 APK 内（jar:），必须走 UnityWebRequest；
    /// 其它平台是真实目录，转换成 file:// 后同样用 UnityWebRequest 统一处理。
    /// </summary>
    public static class StreamingAssetsIO
    {
        /// <summary>拼出 StreamingAssets 下的绝对路径（Android 上会保留 jar: 前缀）。</summary>
        public static string Combine(string relativePath)
        {
            var root = Application.streamingAssetsPath;
            if (string.IsNullOrEmpty(relativePath))
                return root;

            return root.TrimEnd('/') + "/" + relativePath.TrimStart('/');
        }

        public static IEnumerator ReadText(string path, Action<string> onSuccess, Action<string> onError)
        {
            using (var request = UnityWebRequest.Get(ToRequestUrl(path)))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                    onSuccess?.Invoke(request.downloadHandler != null ? request.downloadHandler.text : null);
                else
                    onError?.Invoke(request.error);
            }
        }

        public static IEnumerator ReadBytes(string path, Action<byte[]> onSuccess, Action<string> onError)
        {
            using (var request = UnityWebRequest.Get(ToRequestUrl(path)))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success && request.downloadHandler != null)
                    onSuccess?.Invoke(request.downloadHandler.data);
                else
                    onError?.Invoke(request.error);
            }
        }

        /// <summary>把本地路径转换成 UnityWebRequest 可用的 URL（http/jar/file 原样返回）。</summary>
        public static string ToRequestUrl(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            if (path.StartsWith("jar:", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("://"))
                return path;

            return "file:///" + path.Replace('\\', '/');
        }
    }
}