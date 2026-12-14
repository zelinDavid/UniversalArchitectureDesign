using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public static class AddressableBuildPlanner
    {
        private static readonly HashSet<string> ExcludedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".asmdef", ".asmref", ".meta", ".dll", ".pdb", ".mdb", ".rsp"
        };

        public static AddressableBuildPlan CreatePlan(AddressableAutoBuildConfig config)
        {
            var plan = new AddressableBuildPlan();
            if (config == null)
            {
                plan.errors.Add("未指定 AddressableAutoBuildConfig。");
                return plan;
            }

            var configPath = AssetDatabase.GetAssetPath(config);
            plan.configGuid = AssetDatabase.AssetPathToGUID(configPath);
            if (string.IsNullOrEmpty(plan.configGuid))
                plan.errors.Add("配置必须保存为项目 Asset 后才能构建。");

            var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var plannedGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var plannedAddresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var ruleIndex = 0; ruleIndex < config.rules.Count; ruleIndex++)
            {
                var rule = config.rules[ruleIndex];
                if (rule == null || !rule.enabled)
                    continue;

                if (rule.mustDownload && !rule.remote)
                    plan.errors.Add($"mustDownload 只能用于 Remote 规则：{rule.rootPath}（本地资源随包体分发，无需下载）");

                if (rule.loadOnBoot && rule.remote)
                    plan.errors.Add($"loadOnBoot 只能用于 Local 规则：{rule.rootPath}（远端内容请用 mustDownload 或业务懒加载）");

                var rootPath = GetEffectiveRoot(config, rule);
                if (!AssetDatabase.IsValidFolder(rootPath))
                {
                    plan.warnings.Add($"规则目录不存在，已跳过：{rootPath}");
                    continue;
                }

                var units = DiscoverUnits(rootPath, rule).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
                if (units.Count == 0)
                {
                    plan.warnings.Add($"规则目录中没有可打包资源：{rootPath}");
                    continue;
                }

                foreach (var unitPath in units)
                {
                    var group = BuildGroup(plan.configGuid, rootPath, unitPath, rule, plan);
                    if (group == null)
                        continue;

                    if (config.failWhenSourceUnitIsOversized &&
                        group.sourceSizeBytes > group.maximumSourceSizeMB * 1024d * 1024d)
                        plan.errors.Add($"资源单元超过大小上限且配置为阻止构建：{group.sourcePath}");

                    if (!groupNames.Add(group.name))
                    {
                        plan.errors.Add($"生成了重复 Group 名称：{group.name}。请调整规则根目录或资源子目录名称。");
                        continue;
                    }

                    foreach (var entry in group.entries)
                    {
                        if (plannedGuids.TryGetValue(entry.guid, out var previousGroup))
                            plan.errors.Add($"资源同时归属于多个打包单元：{entry.assetPath}（{previousGroup} / {group.name}）");
                        else
                            plannedGuids.Add(entry.guid, group.name);

                        if (plannedAddresses.TryGetValue(entry.address, out var previousAsset))
                            plan.errors.Add($"Address 重复：{entry.address}（{previousAsset} / {entry.assetPath}）");
                        else
                            plannedAddresses.Add(entry.address, entry.assetPath);
                    }

                    plan.groups.Add(group);
                }
            }

            ValidateManualEntryCollisions(plan);
            plan.groups.Sort((left, right) => string.Compare(left.name, right.name, StringComparison.OrdinalIgnoreCase));
            return plan;
        }

        private static AddressablePlanGroup BuildGroup(
            string configGuid,
            string rootPath,
            string unitPath,
            AddressableResourceRule rule,
            AddressableBuildPlan plan)
        {
            var relativeName = AddressableNamingUtility.GetRelativeResourceName(rootPath, unitPath);
            var groupName = AddressableNamingUtility.BuildGroupName(rule.type, relativeName);
            if (groupName.EndsWith("_", StringComparison.Ordinal))
            {
                plan.errors.Add($"无法从路径生成有效 Group 名称：{unitPath}");
                return null;
            }

            var assetPaths = EnumerateUnitAssets(unitPath, rule).ToList();
            if (assetPaths.Count == 0)
            {
                plan.warnings.Add($"资源单元为空，已跳过：{unitPath}");
                return null;
            }

            var group = new AddressablePlanGroup
            {
                name = groupName,
                sourceKey = $"{configGuid}:{rule.type}:{rootPath}:{unitPath}",
                sourcePath = unitPath,
                typeToken = AddressableNamingUtility.GetTypeToken(rule.type),
                remote = rule.remote,
                staticContent = rule.staticContent,
                mustDownload = rule.mustDownload,
                loadOnBoot = rule.loadOnBoot,
                maximumSourceSizeMB = Mathf.Max(1f, rule.maximumSourceSizeMB),
                sourceSizeBytes = CalculateSourceSize(assetPaths)
            };

            var limitBytes = group.maximumSourceSizeMB * 1024d * 1024d;
            if (group.sourceSizeBytes > limitBytes)
            {
                var message = $"资源单元超过 {group.maximumSourceSizeMB:0.#} MB：{unitPath}（约 {group.sourceSizeBytes / 1024d / 1024d:0.##} MB）";
                plan.warnings.Add(message);
            }

            var publicAssets = FindPublicAssets(rule.type, assetPaths, relativeName).ToList();
            if (publicAssets.Count == 0)
            {
                plan.errors.Add($"资源单元没有找到 {rule.type} 的可加载主资源：{unitPath}");
                return group;
            }

            var preferredPublicAsset = ChoosePreferredPublicAsset(publicAssets, relativeName);
            foreach (var assetPath in assetPaths)
            {
                var guid = AssetDatabase.AssetPathToGUID(assetPath);
                if (string.IsNullOrEmpty(guid))
                    continue;

                var isPublic = publicAssets.Contains(assetPath, StringComparer.OrdinalIgnoreCase);
                var address = isPublic
                    ? BuildPublicAddress(rule.type, groupName, assetPath, preferredPublicAsset, publicAssets.Count)
                    : $"__managed/{groupName}/{guid}";
                group.entries.Add(new AddressablePlanEntry
                {
                    guid = guid,
                    assetPath = assetPath,
                    address = address,
                    publicAddress = isPublic
                });
            }

            return group;
        }

        public static string BuildPublicAddress(
            AddressableResourceType type,
            string groupName,
            string assetPath,
            string preferredPublicAsset,
            int publicAssetCount)
        {
            if (type == AddressableResourceType.HotUpdateDll)
            {
                if (publicAssetCount == 1)
                    return groupName;
                var assemblyName = AddressableNamingUtility.GetAssemblyNameFromBytesPath(assetPath);
                return AddressableNamingUtility.BuildAdditionalAddress(groupName, assemblyName);
            }

            if (string.Equals(assetPath, preferredPublicAsset, StringComparison.OrdinalIgnoreCase))
                return groupName;

            return AddressableNamingUtility.BuildAdditionalAddress(groupName, Path.GetFileNameWithoutExtension(assetPath));
        }

        private static IEnumerable<string> DiscoverUnits(string rootPath, AddressableResourceRule rule)
        {
            if (rule.discoveryMode == ResourceUnitDiscoveryMode.FolderContainingMatchingAssets)
            {
                return FindAssets(rootPath, rule)
                    .Select(path => AddressableNamingUtility.NormalizeAssetPath(Path.GetDirectoryName(path)))
                    .Where(path => !string.IsNullOrEmpty(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
            }

            var result = new List<string>();
            result.AddRange(AssetDatabase.GetSubFolders(rootPath));
            result.AddRange(FindAssets(rootPath, rule).Where(path =>
                string.Equals(
                    AddressableNamingUtility.NormalizeAssetPath(Path.GetDirectoryName(path)),
                    rootPath,
                    StringComparison.OrdinalIgnoreCase)));
            return result.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> EnumerateUnitAssets(string unitPath, AddressableResourceRule rule)
        {
            if (!AssetDatabase.IsValidFolder(unitPath))
                return IsEligibleAsset(unitPath, rule) ? new[] {unitPath} : Array.Empty<string>();

            var assets = FindAssets(unitPath, rule);
            if (rule.discoveryMode != ResourceUnitDiscoveryMode.FolderContainingMatchingAssets)
                return assets;

            return assets.Where(path => string.Equals(
                AddressableNamingUtility.NormalizeAssetPath(Path.GetDirectoryName(path)),
                unitPath,
                StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<string> FindAssets(string rootPath, AddressableResourceRule rule)
        {
            return AssetDatabase.FindAssets(string.Empty, new[] {rootPath})
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => IsEligibleAsset(path, rule))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsEligibleAsset(string assetPath, AddressableResourceRule rule)
        {
            if (string.IsNullOrEmpty(assetPath) || AssetDatabase.IsValidFolder(assetPath))
                return false;
            if (assetPath.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (assetPath.IndexOf("/AddressableAssetsData/", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            if (!string.IsNullOrWhiteSpace(rule.requiredSuffix) &&
                !assetPath.EndsWith(rule.requiredSuffix.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            var extension = Path.GetExtension(assetPath);
            if (ExcludedExtensions.Contains(extension) && !assetPath.EndsWith(".dll.bytes", StringComparison.OrdinalIgnoreCase))
                return false;

            return AssetDatabase.LoadMainAssetAtPath(assetPath) != null &&
                   !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(assetPath));
        }

        private static IEnumerable<string> FindPublicAssets(AddressableResourceType type, IEnumerable<string> paths, string relativeName)
        {
            var candidates = paths.Where(path => IsPublicAssetType(type, path)).ToList();
            if (type == AddressableResourceType.Common && candidates.Count == 0)
                candidates = paths.ToList();
            return candidates;
        }

        private static bool IsPublicAssetType(AddressableResourceType type, string path)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            switch (type)
            {
                case AddressableResourceType.Model:
                case AddressableResourceType.Environment:
                case AddressableResourceType.Prefab:
                case AddressableResourceType.UI:
                case AddressableResourceType.VFX:
                    return extension == ".prefab";
                case AddressableResourceType.Atlas:
                    return extension == ".spriteatlas";
                case AddressableResourceType.Font:
                    var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
                    return extension == ".ttf" || extension == ".otf" ||
                           (mainType != null && mainType.Name.IndexOf("FontAsset", StringComparison.OrdinalIgnoreCase) >= 0);
                case AddressableResourceType.Audio:
                    return extension == ".wav" || extension == ".mp3" || extension == ".ogg" || extension == ".aif" || extension == ".aiff";
                case AddressableResourceType.Shader:
                    return extension == ".shader" || extension == ".shadergraph" || extension == ".compute";
                case AddressableResourceType.Scene:
                    return extension == ".unity";
                case AddressableResourceType.HotUpdateDll:
                    return path.EndsWith(".dll.bytes", StringComparison.OrdinalIgnoreCase);
                case AddressableResourceType.Common:
                    return true;
                default:
                    return false;
            }
        }

        private static string ChoosePreferredPublicAsset(IReadOnlyList<string> publicAssets, string relativeName)
        {
            var expectedName = AddressableNamingUtility.NormalizeSegment(relativeName.Split('/').LastOrDefault());
            var matching = publicAssets.FirstOrDefault(path =>
                string.Equals(
                    AddressableNamingUtility.NormalizeSegment(Path.GetFileNameWithoutExtension(path)),
                    expectedName,
                    StringComparison.OrdinalIgnoreCase));
            return matching ?? publicAssets[0];
        }

        private static long CalculateSourceSize(IEnumerable<string> assetPaths)
        {
            long size = 0;
            var projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty;
            foreach (var assetPath in assetPaths)
            {
                var absolutePath = Path.Combine(projectRoot, assetPath);
                if (File.Exists(absolutePath))
                    size += new FileInfo(absolutePath).Length;
            }
            return size;
        }

        private static string GetEffectiveRoot(AddressableAutoBuildConfig config, AddressableResourceRule rule)
        {
            var configured = rule.type == AddressableResourceType.HotUpdateDll
                ? config.hotUpdateDllStagingRoot
                : rule.rootPath;
            return AddressableNamingUtility.NormalizeAssetPath(configured);
        }

        private static void ValidateManualEntryCollisions(AddressableBuildPlan plan)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                plan.errors.Add("AddressableAssetSettings 不存在，请先创建 Addressables Settings。");
                return;
            }

            foreach (var group in plan.groups)
            {
                foreach (var entry in group.entries)
                {
                    var existing = settings.FindAssetEntry(entry.guid);
                    if (existing == null || existing.parentGroup == null)
                        continue;
                    var managed = existing.parentGroup.GetSchema<ManagedGroupSchema>();
                    if (managed == null || managed.ConfigGuid != plan.configGuid)
                        plan.errors.Add($"资源已存在于手工 Group，工具不会移动它：{entry.assetPath}（{existing.parentGroup.Name}）");
                }
            }
        }
    }
}
