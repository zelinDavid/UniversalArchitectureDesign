using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Game.AOT.Boot
{
    /// <summary>AOT 补充元数据清单（由 AutoBuild 写在 StreamingAssets/AOTDlls/&lt;BuildTarget&gt;/aot_manifest.json）。</summary>
    [Serializable]
    public sealed class AotMetadataManifest
    {
        public string target;
        public string generatedAt;
        public string[] files;
    }

    /// <summary>
    /// AOT 补充元数据读取：数据随 APK 放在 StreamingAssets（不经过 Addressables），
    /// 因为裁剪后的 AOT dll 与出包时的 AOT 代码一一对应，跨包不兼容、也不应热更。
    /// Android 的 StreamingAssets 是 jar:，统一用 UnityWebRequest 读；其它平台走 file://。
    /// </summary>
    public static class AotMetadataLoader
    {
        public const string DefaultFolderName = "AOTDlls";
        public const string ManifestFileName = "aot_manifest.json";

        /// <summary>当前平台的 StreamingAssets 子目录名（对应 AutoBuild 的 BuildTarget）。</summary>
        public static string ResolveBuildTargetFolder()
        {
#if UNITY_ANDROID
            return "Android";
#elif UNITY_IOS
            return "iOS";
#elif UNITY_STANDALONE_WIN
            return "StandaloneWindows64";
#elif UNITY_STANDALONE_OSX
            return "StandaloneOSX";
#elif UNITY_STANDALONE_LINUX
            return "StandaloneLinux64";
#else
            return string.Empty;
#endif
        }

        public static string GetManifestUrl(string folderName, string buildTargetFolder)
        {
            return ToRequestUrl(Application.streamingAssetsPath + "/" + folderName + "/" + buildTargetFolder + "/" + ManifestFileName);
        }

        public static string GetDllUrl(string folderName, string buildTargetFolder, string fileName)
        {
            return ToRequestUrl(Application.streamingAssetsPath + "/" + folderName + "/" + buildTargetFolder + "/" + fileName);
        }

        public static IEnumerator ReadText(string url, Action<string> onSuccess, Action<string> onError)
        {
            using (var request = UnityWebRequest.Get(url))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                    onSuccess?.Invoke(request.downloadHandler != null ? request.downloadHandler.text : null);
                else
                    onError?.Invoke(request.error);
            }
        }

        public static IEnumerator ReadBytes(string url, Action<byte[]> onSuccess, Action<string> onError)
        {
            using (var request = UnityWebRequest.Get(url))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success && request.downloadHandler != null)
                    onSuccess?.Invoke(request.downloadHandler.data);
                else
                    onError?.Invoke(request.error);
            }
        }

        private static string ToRequestUrl(string path)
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