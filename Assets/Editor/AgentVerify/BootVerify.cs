using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Game.AOT.Addressable;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build.DataBuilders;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UniversalArchitectureDesign.Editor.AddressableAutoBuild;

namespace UniversalArchitectureDesign.AgentVerify
{
    /// <summary>
    /// 临时验证脚手架（验证完成后删除）：
    /// SetupFromCommandLine    切换 Remote.LoadPath / 加宏 / 切 Play Mode 脚本，并记录原状态
    /// BuildFromCommandLine    同步 Group + 构建 Addressables，输出报告
    /// TeardownFromCommandLine 还原上述设置
    /// </summary>
    public static class BootVerify
    {
        private const string DefineSymbol = "BOOT_REMOTE_UPDATE_IN_EDITOR";
        private const string TestRemoteLoadPath = "http://127.0.0.1:8080";
        private const string RemoteLoadPathVariable = "Remote.LoadPath";
        private const string ReportDirectory = "Logs/AgentVerify";
        private const string StateFilePath = ReportDirectory + "/setup-state.json";

        public static void SetupFromCommandLine()
        {
            var settings = RequireSettings();
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            var profileId = settings.activeProfileId;

            var state = new StringBuilder();
            state.Append("{\n");
            state.Append("  \"profileId\": ").Append(Quote(profileId)).Append(",\n");
            state.Append("  \"remoteLoadPath\": ").Append(Quote(settings.profileSettings.GetValueByName(profileId, RemoteLoadPathVariable))).Append(",\n");
            state.Append("  \"playModeBuilderIndex\": ").Append(settings.ActivePlayModeDataBuilderIndex).Append(",\n");
            state.Append("  \"defineSymbols\": ").Append(Quote(PlayerSettings.GetScriptingDefineSymbolsForGroup(group))).Append(",\n");
            state.Append("  \"buildTargetGroup\": ").Append(Quote(group.ToString())).Append("\n");
            state.Append("}\n");
            WriteReport("setup-state.json", state.ToString());

            settings.profileSettings.SetValue(profileId, RemoteLoadPathVariable, TestRemoteLoadPath);

            var packed = settings.DataBuilders.OfType<BuildScriptPackedPlayMode>().FirstOrDefault();
            if (packed == null)
                throw new InvalidOperationException("没有找到 Use Existing Build (requires built groups) 数据构建器。");
            settings.ActivePlayModeDataBuilderIndex = settings.DataBuilders.IndexOf(packed);
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();

            var defines = PlayerSettings.GetScriptingDefineSymbolsForGroup(group);
            if (!SplitDefines(defines).Contains(DefineSymbol))
            {
                var updated = string.IsNullOrEmpty(defines) ? DefineSymbol : defines + ";" + DefineSymbol;
                PlayerSettings.SetScriptingDefineSymbolsForGroup(group, updated);
            }

            AssetDatabase.SaveAssets();
            Debug.Log($"[AgentVerify] Setup 完成：Remote.LoadPath={TestRemoteLoadPath}，PlayModeBuilderIndex={settings.ActivePlayModeDataBuilderIndex}，宏已添加。");
            EditorApplication.Exit(0);
        }

        public static void BuildFromCommandLine()
        {
            var config = AddressableAutoBuildConfig.LoadDefault();
            if (config == null)
            {
                Debug.LogError("[AgentVerify] 未找到 AddressableAutoBuildConfig。");
                EditorApplication.Exit(2);
                return;
            }

            var result = AddressableBuildService.Build(config);
            var json = new StringBuilder();
            json.Append("{\n");
            json.Append("  \"succeeded\": ").Append(result.succeeded ? "true" : "false").Append(",\n");
            json.Append("  \"error\": ").Append(Quote(result.error)).Append(",\n");
            json.Append("  \"reportPath\": ").Append(Quote(result.reportPath)).Append(",\n");
            json.Append("  \"seedManifestPath\": ").Append(Quote(result.seedManifestPath)).Append(",\n");
            json.Append("  \"remoteStreamingAssetsPath\": ").Append(Quote(result.remoteStreamingAssetsPath)).Append(",\n");
            json.Append("  \"stagedRemoteBundleCount\": ").Append(result.stagedRemoteBundleCount).Append(",\n");
            json.Append("  \"stagedRemoteCatalogFileCount\": ").Append(result.stagedRemoteCatalogFileCount).Append(",\n");
            json.Append("  \"stagedRemoteFileCount\": ").Append(result.stagedRemoteFileCount).Append(",\n");
            json.Append("  \"duplicateDependencyCount\": ").Append(result.duplicateDependencyCount).Append(",\n");
            json.Append("  \"groups\": [");

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var first = true;
            if (settings != null)
            {
                foreach (var group in settings.groups)
                {
                    if (group == null)
                        continue;
                    var managed = group.GetSchema<ManagedGroupSchema>();
                    if (managed == null)
                        continue;
                    var bundled = group.GetSchema<BundledAssetGroupSchema>();
                    var mustDownloadEntries = group.entries.Count(entry =>
                        entry.labels != null && entry.labels.Contains(AddressableLabels.MustDownload));
                    var sample = group.entries
                        .Where(entry => entry.labels != null && entry.labels.Contains(AddressableLabels.MustDownload))
                        .Select(entry => entry.address)
                        .FirstOrDefault() ?? string.Empty;

                    json.Append(first ? "\n" : ",\n");
                    first = false;
                    json.Append("    {\"name\": ").Append(Quote(group.Name))
                        .Append(", \"sourcePath\": ").Append(Quote(managed.SourcePath))
                        .Append(", \"type\": ").Append(Quote(managed.ResourceType))
                        .Append(", \"remote\": ").Append(bundled != null && bundled.LoadPath.GetValue(settings).StartsWith("http") ? "true" : "false")
                        .Append(", \"entryCount\": ").Append(group.entries.Count)
                        .Append(", \"mustDownloadEntryCount\": ").Append(mustDownloadEntries)
                        .Append(", \"sampleMustDownloadAddress\": ").Append(Quote(sample))
                        .Append("}");
                }
            }
            json.Append("\n  ]\n}\n");
            WriteReport("build-report.json", json.ToString());

            Debug.Log($"[AgentVerify] 构建结束 succeeded={result.succeeded}，报告：{result.reportPath}");
            EditorApplication.Exit(result.succeeded ? 0 : 3);
        }

        public static void TeardownFromCommandLine()
        {
            var settings = RequireSettings();
            var statePath = Path.Combine(ProjectRoot(), StateFilePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(statePath))
            {
                Debug.LogError("[AgentVerify] 没有找到 setup-state.json，无法还原设置。");
                EditorApplication.Exit(4);
                return;
            }

            var text = File.ReadAllText(statePath);
            var profileId = ReadJsonString(text, "profileId");
            var remoteLoadPath = ReadJsonString(text, "remoteLoadPath");
            var defines = ReadJsonString(text, "defineSymbols");
            var playModeIndex = ReadJsonInt(text, "playModeBuilderIndex");

            settings.profileSettings.SetValue(profileId, RemoteLoadPathVariable, remoteLoadPath);
            settings.ActivePlayModeDataBuilderIndex = playModeIndex;
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();

            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            PlayerSettings.SetScriptingDefineSymbolsForGroup(group, defines);
            AssetDatabase.SaveAssets();

            Debug.Log($"[AgentVerify] Teardown 完成：Remote.LoadPath 还原为 {remoteLoadPath}，宏已移除。");
            EditorApplication.Exit(0);
        }

        private static AddressableAssetSettings RequireSettings()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                throw new InvalidOperationException("AddressableAssetSettings 不存在。");
            return settings;
        }

        private static IEnumerable<string> SplitDefines(string defines)
        {
            return (defines ?? string.Empty)
                .Split(new[] {';', ','}, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim())
                .Where(value => value.Length > 0);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty;
        }

        private static void WriteReport(string fileName, string content)
        {
            var directory = Path.Combine(ProjectRoot(), ReportDirectory);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, fileName), content);
        }

        private static string Quote(string value)
        {
            if (value == null)
                return "null";
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private static string ReadJsonString(string json, string key)
        {
            var marker = "\"" + key + "\":";
            var index = json.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
                return string.Empty;
            var start = json.IndexOf('"', index + marker.Length);
            if (start < 0)
                return string.Empty;
            var end = start + 1;
            var builder = new StringBuilder();
            while (end < json.Length)
            {
                var c = json[end];
                if (c == '\\' && end + 1 < json.Length)
                {
                    builder.Append(json[end + 1]);
                    end += 2;
                    continue;
                }
                if (c == '"')
                    break;
                builder.Append(c);
                end++;
            }
            return builder.ToString();
        }

        private static int ReadJsonInt(string json, string key)
        {
            var marker = "\"" + key + "\":";
            var index = json.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
                return 0;
            index += marker.Length;
            var end = index;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-'))
                end++;
            return int.TryParse(json.Substring(index, end - index), out var value) ? value : 0;
        }
    }
}
