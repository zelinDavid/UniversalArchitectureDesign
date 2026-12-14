using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HybridCLR;
using UnityEditor;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class AotMetadataPreprocessResult
    {
        /// <summary>没有可用的 AOT dll（尚未出过 IL2CPP 包）时为 true；此时不算失败，只是跳过。</summary>
        public bool skipped;
        public readonly List<string> copiedAssets = new List<string>();
        public readonly List<string> errors = new List<string>();
        public bool Succeeded => errors.Count == 0;
    }

    /// <summary>
    /// 把 HybridCLR 裁剪后的 AOT 补充元数据 dll 写入
    /// <c>Assets/StreamingAssets/AOTDlls/&lt;BuildTarget&gt;/</c>，并生成 aot_manifest.json。
    /// <para>
    /// 刻意不经过 Addressables：裁剪 dll 与出包时的 AOT 代码一一对应，跨包不兼容、也不应热更，
    /// 属于"随 APK 分发的启动数据"。启动流程在 Addressables 初始化之前直接读 StreamingAssets。
    /// </para>
    /// 来源目录由 HybridCLR 的 CopyStrippedAOTAssemblies 在 IL2CPP 玩家包构建后自动填充：
    /// Library/HybridCLR/AssembliesPostIl2CppStrip/&lt;BuildTarget&gt;。
    /// 没有 dll 时跳过并清掉旧文件，避免把过期 AOT dll 打进包。
    /// </summary>
    public static class AotMetadataPreprocessor
    {
        public const string StreamingAssetsFolder = "StreamingAssets/AOTDlls";
        public const string ManifestFileName = "aot_manifest.json";

        [Serializable]
        private sealed class AotManifest
        {
            public string target;
            public string generatedAt;
            public string[] files;
        }

        public static AotMetadataPreprocessResult Run()
        {
            var result = new AotMetadataPreprocessResult();
            var target = EditorUserBuildSettings.activeBuildTarget;
            var sourceDirectory = SettingsUtil.GetAssembliesPostIl2CppStripDir(target);
            var destinationDirectory = Path.Combine("Assets", StreamingAssetsFolder, target.ToString());
            var desiredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var sourceDlls = Directory.Exists(sourceDirectory)
                ? Directory.GetFiles(sourceDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<string>();

            if (sourceDlls.Count == 0)
            {
                result.skipped = true;
                CleanupStaleFiles(destinationDirectory, desiredFiles);
                Debug.LogWarning(
                    $"[AOT] 未找到裁剪后的 AOT dll：{sourceDirectory}\n" +
                    "  先出一次 IL2CPP 玩家包（HybridCLR 的构建后处理会自动把裁剪 dll 复制到该目录），再重新构建。");
                return result;
            }

            Directory.CreateDirectory(destinationDirectory);
            var fileNames = new List<string>();
            foreach (var sourcePath in sourceDlls)
            {
                var fileName = Path.GetFileName(sourcePath) + ".bytes";
                var destinationPath = Path.Combine(destinationDirectory, fileName);
                try
                {
                    File.Copy(sourcePath, destinationPath, true);
                    desiredFiles.Add(fileName);
                    fileNames.Add(fileName);
                    result.copiedAssets.Add(destinationPath.Replace('\\', '/'));
                }
                catch (Exception exception)
                {
                    result.errors.Add($"复制 AOT dll 失败：{sourcePath} -> {destinationPath}：{exception.Message}");
                }
            }

            CleanupStaleFiles(destinationDirectory, desiredFiles);

            var manifest = new AotManifest
            {
                target = target.ToString(),
                generatedAt = DateTimeOffset.Now.ToString("O"),
                files = fileNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray(),
            };
            File.WriteAllText(Path.Combine(destinationDirectory, ManifestFileName), JsonUtility.ToJson(manifest, true));
            AssetDatabase.Refresh();

            Debug.Log($"[AOT] 已把 {fileNames.Count} 个 AOT 补充元数据 dll 写入 StreamingAssets/AOTDlls/{target}（随 APK 分发，不走 Addressables）。");
            return result;
        }

        private static void CleanupStaleFiles(string directory, HashSet<string> desiredFiles)
        {
            if (!Directory.Exists(directory))
                return;

            foreach (var path in Directory.GetFiles(directory))
            {
                var fileName = Path.GetFileName(path);
                if (string.Equals(fileName, ManifestFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (desiredFiles.Contains(fileName))
                    continue;

                try
                {
                    File.Delete(path);
                    var metaPath = path + ".meta";
                    if (File.Exists(metaPath))
                        File.Delete(metaPath);
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[AOT] 清理旧 AOT dll 失败：{path}：{exception.Message}");
                }
            }
        }
    }
}