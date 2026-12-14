using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Build.DataBuilders;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class AddressableBuildExecutionResult
    {
        public bool succeeded;
        public string error;
        public string reportPath;
        public string analyzeReportPath;
        public string remoteStreamingAssetsPath;
        public string seedManifestPath;
        public int duplicateDependencyCount;
        public int stagedRemoteBundleCount;
        public int stagedRemoteCatalogFileCount;
        public int stagedRemoteFileCount;
        public AddressableBuildPlan plan;
    }

    [Serializable]
    internal sealed class AddressableAutoBuildReport
    {
        public string generatedAt;
        public string buildTarget;
        public string profileName;
        public double durationSeconds;
        public string error;
        public string contentStateFilePath;
        public string duplicateAnalyzeReportPath;
        public int duplicateDependencyCount;
        public string remoteStreamingAssetsPath;
        public string seedManifestPath;
        public int stagedRemoteBundleCount;
        public int stagedRemoteCatalogFileCount;
        public int stagedRemoteFileCount;
        public List<AddressableAutoBuildGroupReport> groups = new List<AddressableAutoBuildGroupReport>();
        public List<AddressableAutoBuildBundleReport> bundles = new List<AddressableAutoBuildBundleReport>();
    }

    [Serializable]
    internal sealed class AddressableAutoBuildGroupReport
    {
        public string groupName;
        public string resourceType;
        public string sourcePath;
        public long sourceSizeBytes;
        public bool remote;
        public bool staticContent;
        public bool mustDownload;
        public List<AddressableAutoBuildEntryReport> entries = new List<AddressableAutoBuildEntryReport>();
    }

    [Serializable]
    internal sealed class AddressableAutoBuildEntryReport
    {
        public string address;
        public string assetPath;
        public string guid;
        public bool publicAddress;
        public string sha256;
    }

    [Serializable]
    internal sealed class AddressableAutoBuildBundleReport
    {
        public string groupName;
        public string internalBundleName;
        public string filePath;
        public string streamingAssetsPath;
        public long fileSizeBytes;
        public string crc;
        public string hash;
    }

    [Serializable]
    internal sealed class AddressableSeedManifest
    {
        public int formatVersion = 1;
        public string generatedAt;
        public string buildTarget;
        public string remoteLoadPath;
        public List<AddressableSeedFile> files = new List<AddressableSeedFile>();
    }

    [Serializable]
    internal sealed class AddressableSeedFile
    {
        public string relativePath;
        public string remoteRelativePath;
        public string remoteUrl;
        public string kind;
        public long sizeBytes;
        public string sha256;
    }

    internal sealed class AddressableSeedStageResult
    {
        public string destinationDirectory;
        public string manifestPath;
        public int copiedBundleCount;
        public int copiedCatalogFileCount;
        public int copiedFileCount;
        public readonly Dictionary<string, string> destinationByGroup =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public static class AddressableBuildService
    {
        private const string FixedNameBuilderAssetPath =
            "Assets/AddressableAssetsData/DataBuilders/FixedGroupNameBuildScriptPackedMode.asset";

        public static AddressableBuildExecutionResult Build(AddressableAutoBuildConfig config)
        {
            var execution = new AddressableBuildExecutionResult();
            if (config == null)
            {
                execution.error = "未指定 AddressableAutoBuildConfig。";
                return execution;
            }

            var hotUpdate = HotUpdateDllPreprocessor.Run(config);
            if (!hotUpdate.Succeeded)
            {
                execution.error = string.Join("\n", hotUpdate.errors);
                return execution;
            }

            var aotMetadata = AotMetadataPreprocessor.Run();
            if (!aotMetadata.Succeeded)
            {
                execution.error = string.Join("\n", aotMetadata.errors);
                return execution;
            }

            var plan = AddressableBuildPlanner.CreatePlan(config);
            execution.plan = plan;
            if (!plan.IsValid)
            {
                execution.error = string.Join("\n", plan.errors);
                return execution;
            }

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                execution.error = "AddressableAssetSettings 不存在。";
                return execution;
            }

            try
            {
                ValidatePlayerVersionOverride(settings);
                AddressablePlanApplier.Apply(config, plan);
                var analyzeResult = AddressableDuplicateAnalyzeService.Analyze(settings);
                execution.analyzeReportPath = analyzeResult.reportPath;
                execution.duplicateDependencyCount = analyzeResult.duplicateCount;
                if (!analyzeResult.succeeded)
                    throw new InvalidOperationException(
                        "Addressables 重复依赖 Analyze 未成功，已停止正式构建：" + analyzeResult.error);

                SelectFixedNamePackedModeBuilder(settings);

                var stopwatch = Stopwatch.StartNew();
                AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult buildResult);
                stopwatch.Stop();

                AddressableSeedStageResult stageResult = null;
                if (buildResult != null && string.IsNullOrEmpty(buildResult.Error))
                {
                    DeleteLegacyManagedBundleFiles(buildResult);
                    stageResult = StageRemoteContentInStreamingAssets(settings, plan, buildResult);
                    execution.remoteStreamingAssetsPath = stageResult.destinationDirectory;
                    execution.seedManifestPath = stageResult.manifestPath;
                    execution.stagedRemoteBundleCount = stageResult.copiedBundleCount;
                    execution.stagedRemoteCatalogFileCount = stageResult.copiedCatalogFileCount;
                    execution.stagedRemoteFileCount = stageResult.copiedFileCount;
                }

                var report = CreateReport(
                    settings,
                    plan,
                    buildResult,
                    stopwatch.Elapsed.TotalSeconds,
                    analyzeResult,
                    stageResult);
                execution.reportPath = WriteReport(report);
                execution.error = buildResult == null ? "Addressables 未返回构建结果。" : buildResult.Error;
                execution.succeeded = string.IsNullOrEmpty(execution.error);
                if (execution.succeeded)
                    Debug.Log($"Addressables 自动构建完成。报告：{execution.reportPath}");
                else
                    Debug.LogError($"Addressables 自动构建失败：{execution.error}\n报告：{execution.reportPath}");
            }
            catch (Exception exception)
            {
                execution.error = exception.ToString();
                execution.succeeded = false;
                Debug.LogException(exception);
            }

            return execution;
        }

        [MenuItem("Tools/Addressables/Build From Command Line", priority = 103)]
        public static void BuildFromCommandLine()
        {
            var config = AddressableAutoBuildConfig.LoadDefault();
            var result = Build(config);
            if (!result.succeeded)
                throw new InvalidOperationException(result.error);
        }

        /// <summary>
        /// catalog 文件名前缀来自 OverridePlayerVersion，必须是非空固定字面量：
        /// 留空会退化成 UTC 时间戳（每次构建都变），含 [ ] / { } 变量则随 Profile 变化。
        /// 版本语义应放在 CDN 的版本目录里，catalog 文件名必须长期稳定（旧包会一直请求这个名字）。
        /// </summary>
        private static void ValidatePlayerVersionOverride(AddressableAssetSettings settings)
        {
            var raw = settings.OverridePlayerVersion;
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidOperationException(
                    "AddressableAssetSettings.OverridePlayerVersion 不能留空：留空会退化成 UTC 时间戳，catalog 文件名每次构建都变。" +
                    "请填固定字面量，例如 base（catalog_base.json）。");

            if (raw.IndexOf('[') >= 0 || raw.IndexOf('{') >= 0)
                throw new InvalidOperationException(
                    $"AddressableAssetSettings.OverridePlayerVersion 必须是固定字面量（当前：{raw}）。" +
                    "版本语义请放到 CDN 的版本目录，catalog 文件名保持长期稳定。");

            Debug.Log($"[AutoBuild] catalog 文件名：catalog_{raw}.json|.hash（OverridePlayerVersion={raw}）");
        }

        private static void SelectFixedNamePackedModeBuilder(AddressableAssetSettings settings)
        {
            var builder = settings.DataBuilders
                .OfType<FixedGroupNameBuildScriptPackedMode>()
                .FirstOrDefault();

            if (builder == null)
            {
                builder = AssetDatabase.LoadAssetAtPath<FixedGroupNameBuildScriptPackedMode>(
                    FixedNameBuilderAssetPath);
            }

            if (builder == null)
            {
                builder = ScriptableObject.CreateInstance<FixedGroupNameBuildScriptPackedMode>();
                AssetDatabase.CreateAsset(builder, FixedNameBuilderAssetPath);
            }

            if (!settings.DataBuilders.Contains(builder) && !settings.AddDataBuilder(builder, false))
                throw new InvalidOperationException("无法注册固定 Group 名称的 Addressables Data Builder。");

            var builderIndex = settings.DataBuilders.IndexOf(builder);
            if (builderIndex < 0)
                throw new InvalidOperationException("Addressables Settings 中没有固定 Group 名称的 Data Builder。");

            settings.ActivePlayerDataBuilderIndex = builderIndex;
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
        }

        private static AddressableAutoBuildReport CreateReport(
            AddressableAssetSettings settings,
            AddressableBuildPlan plan,
            AddressablesPlayerBuildResult result,
            double durationSeconds,
            AddressableDuplicateAnalyzeExecutionResult analyzeResult,
            AddressableSeedStageResult stageResult)
        {
            var report = new AddressableAutoBuildReport
            {
                generatedAt = DateTimeOffset.Now.ToString("O"),
                buildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                profileName = settings.profileSettings.GetProfileName(settings.activeProfileId),
                durationSeconds = durationSeconds,
                error = result == null
                    ? "Addressables 未返回构建结果。"
                    : result.Error ?? string.Empty,
                contentStateFilePath = result?.ContentStateFilePath ?? string.Empty,
                duplicateAnalyzeReportPath = analyzeResult?.reportPath ?? string.Empty,
                duplicateDependencyCount = analyzeResult?.duplicateCount ?? 0,
                remoteStreamingAssetsPath = stageResult?.destinationDirectory ?? string.Empty,
                seedManifestPath = stageResult?.manifestPath ?? string.Empty,
                stagedRemoteBundleCount = stageResult?.copiedBundleCount ?? 0,
                stagedRemoteCatalogFileCount = stageResult?.copiedCatalogFileCount ?? 0,
                stagedRemoteFileCount = stageResult?.copiedFileCount ?? 0
            };

            foreach (var group in plan.groups)
            {
                var groupReport = new AddressableAutoBuildGroupReport
                {
                    groupName = group.name,
                    resourceType = group.typeToken,
                    sourcePath = group.sourcePath,
                    sourceSizeBytes = group.sourceSizeBytes,
                    remote = group.remote,
                    staticContent = group.staticContent,
                    mustDownload = group.mustDownload
                };
                foreach (var entry in group.entries)
                {
                    groupReport.entries.Add(new AddressableAutoBuildEntryReport
                    {
                        address = entry.address,
                        assetPath = entry.assetPath,
                        guid = entry.guid,
                        publicAddress = entry.publicAddress,
                        sha256 = entry.assetPath.EndsWith(".dll.bytes", StringComparison.OrdinalIgnoreCase)
                            ? CalculateSha256(entry.assetPath)
                            : string.Empty
                    });
                }
                report.groups.Add(groupReport);
            }

            if (result?.AssetBundleBuildResults != null)
            {
                foreach (var bundle in result.AssetBundleBuildResults)
                {
                    var finalFilePath = ResolveFinalBundlePath(bundle);
                    var groupName = bundle.SourceAssetGroup != null ? bundle.SourceAssetGroup.Name : string.Empty;
                    var streamingAssetsPath = stageResult != null &&
                                              stageResult.destinationByGroup.TryGetValue(groupName, out var destination)
                        ? destination
                        : string.Empty;
                    report.bundles.Add(new AddressableAutoBuildBundleReport
                    {
                        groupName = groupName,
                        internalBundleName = bundle.InternalBundleName,
                        filePath = finalFilePath,
                        streamingAssetsPath = streamingAssetsPath,
                        fileSizeBytes = File.Exists(finalFilePath) ? new FileInfo(finalFilePath).Length : 0,
                        crc = bundle.Crc.ToString(),
                        hash = bundle.Hash
                    });
                }
            }

            return report;
        }

        private static AddressableSeedStageResult StageRemoteContentInStreamingAssets(
            AddressableAssetSettings settings,
            AddressableBuildPlan plan,
            AddressablesPlayerBuildResult result)
        {
            var seedDirectory = Path.Combine(
                "Assets",
                "StreamingAssets",
                "AddressableSeed",
                EditorUserBuildSettings.activeBuildTarget.ToString());
            var destinationDirectory = Path.Combine(seedDirectory, "Remote");
            Directory.CreateDirectory(destinationDirectory);

            var sourceDirectory = settings.RemoteCatalogBuildPath.GetValue(settings);
            if (string.IsNullOrEmpty(sourceDirectory) || !Directory.Exists(sourceDirectory))
                throw new DirectoryNotFoundException(
                    $"Remote.BuildPath 不存在，无法生成 StreamingAssets 首包种子：{sourceDirectory}");

            var remoteLoadPath = settings.RemoteCatalogLoadPath.GetValue(settings).TrimEnd('/', '\\');

            var remoteGroupNames = new HashSet<string>(
                plan.groups.Where(group => group.remote).Select(group => group.name),
                StringComparer.OrdinalIgnoreCase);
            var desiredBundleFileNames = new HashSet<string>(
                result.AssetBundleBuildResults == null
                    ? Enumerable.Empty<string>()
                    : result.AssetBundleBuildResults
                        .Where(bundle => bundle.SourceAssetGroup != null &&
                                         bundle.SourceAssetGroup.GetSchema<ManagedGroupSchema>() != null &&
                                         remoteGroupNames.Contains(bundle.SourceAssetGroup.Name))
                        .Select(bundle => Path.GetFileName(ResolveFinalBundlePath(bundle))),
                StringComparer.OrdinalIgnoreCase);
            var desiredRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stageResult = new AddressableSeedStageResult
            {
                destinationDirectory = seedDirectory.Replace('\\', '/')
            };
            var manifest = new AddressableSeedManifest
            {
                generatedAt = DateTimeOffset.Now.ToString("O"),
                buildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                remoteLoadPath = remoteLoadPath
            };

            foreach (var sourcePath in GetCurrentRemoteRuntimeFiles(sourceDirectory, desiredBundleFileNames))
            {
                if (!IsRemoteRuntimeFile(sourcePath))
                    continue;

                var relativePath = MakeRelativePath(sourceDirectory, sourcePath);
                var normalizedRelativePath = relativePath.Replace('\\', '/');
                var destinationPath = Path.Combine(destinationDirectory, relativePath);
                var destinationParent = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(destinationParent))
                    Directory.CreateDirectory(destinationParent);
                File.Copy(sourcePath, destinationPath, true);
                desiredRelativePaths.Add(normalizedRelativePath);

                var kind = GetSeedFileKind(sourcePath);
                if (kind == "Bundle")
                    stageResult.copiedBundleCount++;
                if (kind == "Catalog" || kind == "CatalogHash")
                    stageResult.copiedCatalogFileCount++;
                stageResult.copiedFileCount++;
                manifest.files.Add(new AddressableSeedFile
                {
                    relativePath = "Remote/" + normalizedRelativePath,
                    remoteRelativePath = normalizedRelativePath,
                    remoteUrl = remoteLoadPath + "/" + normalizedRelativePath,
                    kind = kind,
                    sizeBytes = new FileInfo(sourcePath).Length,
                    sha256 = CalculateFileSha256(sourcePath)
                });
            }

            foreach (var existingPath in Directory.EnumerateFiles(
                         destinationDirectory,
                         "*",
                         SearchOption.AllDirectories))
            {
                if (existingPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;
                var relativePath = MakeRelativePath(destinationDirectory, existingPath).Replace('\\', '/');
                if (desiredRelativePaths.Contains(relativePath))
                    continue;

                var assetPath = existingPath.Replace('\\', '/');
                if (!AssetDatabase.DeleteAsset(assetPath) && File.Exists(existingPath))
                    File.Delete(existingPath);
            }

            if (stageResult.copiedCatalogFileCount == 0)
                throw new InvalidOperationException(
                    "Remote.BuildPath 中没有 catalog 文件。请确认 Build Remote Catalog 已启用并重新构建。");

            if (result.AssetBundleBuildResults != null)
            {
                foreach (var bundle in result.AssetBundleBuildResults)
                {
                    var group = bundle.SourceAssetGroup;
                    if (group == null ||
                        group.GetSchema<ManagedGroupSchema>() == null ||
                        !remoteGroupNames.Contains(group.Name))
                        continue;

                    var fileName = Path.GetFileName(ResolveFinalBundlePath(bundle));
                    var destinationPath = Path.Combine(destinationDirectory, fileName);
                    if (!File.Exists(destinationPath))
                        throw new FileNotFoundException(
                            $"Remote Bundle 不存在于首包种子中：{destinationPath}",
                            destinationPath);
                    stageResult.destinationByGroup[group.Name] = destinationPath.Replace('\\', '/');
                }
            }

            manifest.files = manifest.files
                .OrderBy(file => file.relativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var manifestPath = Path.Combine(seedDirectory, "seed_manifest.json");
            File.WriteAllText(manifestPath, JsonUtility.ToJson(manifest, true));
            stageResult.manifestPath = manifestPath.Replace('\\', '/');

            AssetDatabase.Refresh();
            return stageResult;
        }

        private static bool IsRemoteRuntimeFile(string path)
        {
            if (string.Equals(
                    Path.GetFileName(path),
                    "addressables_content_state.bin",
                    StringComparison.OrdinalIgnoreCase))
                return false;

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".bundle":
                case ".json":
                case ".bin":
                case ".hash":
                    return true;
                default:
                    return false;
            }
        }

        private static IEnumerable<string> GetCurrentRemoteRuntimeFiles(
            string sourceDirectory,
            HashSet<string> desiredBundleFileNames)
        {
            var runtimeFiles = Directory
                .EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
                .Where(IsRemoteRuntimeFile)
                .ToList();
            var currentCatalogData = runtimeFiles
                .Where(path => IsCatalogFile(path) &&
                               !Path.GetExtension(path).Equals(".hash", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .FirstOrDefault();
            var currentCatalogStem = string.IsNullOrEmpty(currentCatalogData)
                ? string.Empty
                : Path.GetFileNameWithoutExtension(currentCatalogData);

            return runtimeFiles.Where(path =>
            {
                if (Path.GetExtension(path).Equals(".bundle", StringComparison.OrdinalIgnoreCase))
                    return desiredBundleFileNames.Contains(Path.GetFileName(path));
                return !IsCatalogFile(path) ||
                       string.Equals(
                           Path.GetFileNameWithoutExtension(path),
                           currentCatalogStem,
                           StringComparison.OrdinalIgnoreCase);
            });
        }

        private static bool IsCatalogFile(string path)
        {
            return Path.GetFileName(path).StartsWith("catalog_", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetSeedFileKind(string path)
        {
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(path);
            if (extension.Equals(".bundle", StringComparison.OrdinalIgnoreCase))
                return "Bundle";
            if (fileName.StartsWith("catalog_", StringComparison.OrdinalIgnoreCase))
                return extension.Equals(".hash", StringComparison.OrdinalIgnoreCase)
                    ? "CatalogHash"
                    : "Catalog";
            return "RemoteData";
        }

        private static string MakeRelativePath(string rootDirectory, string path)
        {
            var root = Path.GetFullPath(rootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(path);
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"路径不在预期目录内：{path}");
            return fullPath.Substring(root.Length);
        }

        private static string ResolveFinalBundlePath(AddressablesPlayerBuildResult.BundleBuildResult bundle)
        {
            var group = bundle.SourceAssetGroup;
            if (group == null || group.GetSchema<ManagedGroupSchema>() == null)
                return bundle.FilePath;

            var directory = Path.GetDirectoryName(bundle.FilePath) ?? string.Empty;
            return Path.Combine(directory, FixedGroupNameBuildScriptPackedMode.FinalBundleFileName(group.Name));
        }

        private static void DeleteLegacyManagedBundleFiles(AddressablesPlayerBuildResult result)
        {
            if (result.AssetBundleBuildResults == null)
                return;

            var deletedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bundle in result.AssetBundleBuildResults)
            {
                var group = bundle.SourceAssetGroup;
                if (group == null || group.GetSchema<ManagedGroupSchema>() == null)
                    continue;

                var finalPath = ResolveFinalBundlePath(bundle);
                var directory = Path.GetDirectoryName(finalPath);
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    continue;

                var stem = Path.GetFileNameWithoutExtension(finalPath);
                foreach (var candidate in Directory.EnumerateFiles(directory, stem + "_*.bundle"))
                {
                    var candidateName = Path.GetFileName(candidate);
                    var suffix = candidateName.Substring(stem.Length);
                    var isLegacyName = suffix.StartsWith("_assets_", StringComparison.OrdinalIgnoreCase) ||
                                       suffix.StartsWith("_scenes_", StringComparison.OrdinalIgnoreCase);
                    if (!isLegacyName || !deletedPaths.Add(candidate))
                        continue;

                    File.Delete(candidate);
                }
            }
        }

        private static string WriteReport(AddressableAutoBuildReport report)
        {
            const string reportDirectory = "Library/AddressableAutoBuild/Reports";
            Directory.CreateDirectory(reportDirectory);
            var reportPath = Path.Combine(reportDirectory, DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
            return reportPath.Replace('\\', '/');
        }

        private static string CalculateSha256(string assetPath)
        {
            var projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty;
            var absolutePath = Path.Combine(projectRoot, assetPath);
            if (!File.Exists(absolutePath))
                return string.Empty;

            return CalculateFileSha256(absolutePath);
        }

        private static string CalculateFileSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(stream).Select(value => value.ToString("x2")));
        }
    }
}
