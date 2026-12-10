using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Game.AOT.Addressable;
using Game.AOT.Boot;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace UniversalArchitectureDesign.AgentVerify
{
    /// <summary>
    /// 临时验证用例（验证完成后删除）：跑真实 Launch 场景的启动流程，确认只下载 mustDownload 资源。
    /// </summary>
    public sealed class BootDownloadTests
    {
        private const string LaunchScenePath = "Assets/Scenes/Launch.unity";
        private const float TimeoutSeconds = 300f;

        [UnityTest]
        public IEnumerator OnlyMustDownloadBundlesAreDownloaded()
        {
            var cacheCleared = Caching.ClearCache();

            yield return EditorSceneManager.LoadSceneAsyncInPlayMode(
                LaunchScenePath,
                new LoadSceneParameters(LoadSceneMode.Single));

            var deadline = Time.realtimeSinceStartup + TimeoutSeconds;
            while (AddressablesBootFlow.LastResult == null && Time.realtimeSinceStartup < deadline)
                yield return null;

            var result = AddressablesBootFlow.LastResult;
            var mustDownloadAddresses = new List<string>();
            var mustDownloadSize = -1L;
            var sceneTransitionSize = -1L;
            var locationsError = string.Empty;

            var locationsOp = Addressables.LoadResourceLocationsAsync(AddressableLabels.MustDownload, typeof(object));
            yield return locationsOp;
            if (locationsOp.Status == AsyncOperationStatus.Succeeded && locationsOp.Result != null)
            {
                var locations = locationsOp.Result;
                mustDownloadAddresses.AddRange(locations.Select(location => location.PrimaryKey));
                if (locations.Count > 0)
                {
                    var sizeOp = Addressables.GetDownloadSizeAsync(locations);
                    yield return sizeOp;
                    mustDownloadSize = sizeOp.Status == AsyncOperationStatus.Succeeded ? sizeOp.Result : -2L;
                    Addressables.Release(sizeOp);
                }
            }
            else
            {
                locationsError = locationsOp.OperationException != null
                    ? locationsOp.OperationException.Message
                    : "unknown";
            }
            Addressables.Release(locationsOp);

            var sceneOp = Addressables.LoadResourceLocationsAsync("Scene_Transition", typeof(object));
            yield return sceneOp;
            if (sceneOp.Status == AsyncOperationStatus.Succeeded && sceneOp.Result != null && sceneOp.Result.Count > 0)
            {
                var sizeOp = Addressables.GetDownloadSizeAsync(sceneOp.Result);
                yield return sizeOp;
                sceneTransitionSize = sizeOp.Status == AsyncOperationStatus.Succeeded ? sizeOp.Result : -2L;
                Addressables.Release(sizeOp);
            }
            Addressables.Release(sceneOp);

            var cachePath = Caching.currentCacheForWriting.path;
            var cacheFiles = Directory.Exists(cachePath)
                ? Directory.GetFiles(cachePath, "*", SearchOption.AllDirectories)
                : Array.Empty<string>();

            var json = new StringBuilder();
            json.Append("{\n");
            json.Append("  \"persistentDataPath\": ").Append(Quote(Application.persistentDataPath)).Append(",\n");
            json.Append("  \"cacheCleared\": ").Append(cacheCleared ? "true" : "false").Append(",\n");
            json.Append("  \"cachePath\": ").Append(Quote(cachePath)).Append(",\n");
            json.Append("  \"cacheFileCount\": ").Append(cacheFiles.Length).Append(",\n");
            json.Append("  \"cacheFiles\": [");
            json.Append(string.Join(", ", cacheFiles.Select(path => Quote(Path.GetFileName(path) + " (" + new FileInfo(path).Length + "B)"))));
            json.Append("],\n");
            json.Append("  \"bootResult\": ");
            if (result == null)
            {
                json.Append("null,\n");
            }
            else
            {
                json.Append("{\n");
                json.Append("    \"succeeded\": ").Append(result.Succeeded ? "true" : "false").Append(",\n");
                json.Append("    \"skippedRemoteInEditor\": ").Append(result.SkippedRemoteInEditor ? "true" : "false").Append(",\n");
                json.Append("    \"catalogUpdated\": ").Append(result.CatalogUpdated ? "true" : "false").Append(",\n");
                json.Append("    \"catalogCheckFailed\": ").Append(result.CatalogCheckFailed ? "true" : "false").Append(",\n");
                json.Append("    \"catalogUpdateFailed\": ").Append(result.CatalogUpdateFailed ? "true" : "false").Append(",\n");
                json.Append("    \"mustDownloadSkipped\": ").Append(result.MustDownloadSkipped ? "true" : "false").Append(",\n");
                json.Append("    \"mustDownloadFailed\": ").Append(result.MustDownloadFailed ? "true" : "false").Append(",\n");
                json.Append("    \"downloadSizeBytes\": ").Append(result.DownloadSizeBytes).Append(",\n");
                json.Append("    \"downloadedBytes\": ").Append(result.DownloadedBytes).Append(",\n");
                json.Append("    \"error\": ").Append(Quote(result.Error)).Append(",\n");
                json.Append("    \"warnings\": [")
                    .Append(string.Join(", ", result.Warnings.Select(Quote)))
                    .Append("]\n");
                json.Append("  },\n");
            }
            json.Append("  \"mustDownloadLocationCount\": ").Append(mustDownloadAddresses.Count).Append(",\n");
            json.Append("  \"mustDownloadAddresses\": [").Append(string.Join(", ", mustDownloadAddresses.Select(Quote))).Append("],\n");
            json.Append("  \"mustDownloadRemainingSizeBytes\": ").Append(mustDownloadSize).Append(",\n");
            json.Append("  \"sceneTransitionRemainingSizeBytes\": ").Append(sceneTransitionSize).Append(",\n");
            json.Append("  \"locationsError\": ").Append(Quote(locationsError)).Append("\n");
            json.Append("}\n");

            var reportPath = Path.Combine(
                Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty,
                "Logs",
                "AgentVerify",
                "playmode-report.json");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath) ?? ".");
            File.WriteAllText(reportPath, json.ToString());
            Debug.Log("[AgentVerify] 运行报告已写入：" + reportPath);

            Assert.IsNotNull(result, "启动流程未在超时前结束。");
            Assert.IsTrue(result.Succeeded, "启动流程失败：" + result.Error);
            Assert.IsFalse(result.SkippedRemoteInEditor, "Editor 下不应跳过远端流程（宏未生效）。");
            Assert.IsTrue(result.CatalogUpdated, "首次运行应更新远端 catalog。");
            Assert.Greater(result.DownloadSizeBytes, 0L, "mustDownload 下载大小应大于 0（沙盒为空时）。");
            Assert.Greater(mustDownloadAddresses.Count, 0, "构建产物里没有 mustDownload 标签的 location。");
            Assert.AreEqual(0L, mustDownloadSize, "mustDownload 资源下载后应全部命中缓存。");
            Assert.Greater(sceneTransitionSize, 0L, "非 mustDownload 的 Scene_Transition 不应被下载。");
        }

        private static string Quote(string value)
        {
            if (value == null)
                return "null";
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
    }
}
