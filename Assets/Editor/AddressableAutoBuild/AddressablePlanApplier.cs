using System;
using System.Collections.Generic;
using System.Linq;
using Game.AOT.Addressable;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public static class AddressablePlanApplier
    {
        public const string GeneratorVersion = "1.1.0";
        private const string ManagedLabel = "managed";

        public static void Apply(AddressableAutoBuildConfig config, AddressableBuildPlan plan)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            if (plan == null || !plan.IsValid)
                throw new InvalidOperationException("构建计划无效，不能同步 Addressables。");

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                throw new InvalidOperationException("AddressableAssetSettings 不存在。");

            ConfigureRemoteCatalog(settings, plan.groups.Any(group => group.remote));
            settings.AddLabel(ManagedLabel, false);
            if (plan.groups.Any(group => group.mustDownload))
                settings.AddLabel(AddressableLabels.MustDownload, false);
            if (plan.groups.Any(group => group.loadOnBoot))
                settings.AddLabel(AddressableLabels.LoadOnBoot, false);
            foreach (var typeToken in plan.groups.Select(group => group.typeToken).Distinct())
                settings.AddLabel(TypeLabel(typeToken), false);

            var managedGroups = settings.groups
                .Where(group => group != null && group.GetSchema<ManagedGroupSchema>() != null)
                .ToList();
            var managedBySource = managedGroups
                .Where(group =>
                {
                    var schema = group.GetSchema<ManagedGroupSchema>();
                    return schema.ConfigGuid == plan.configGuid && !string.IsNullOrEmpty(schema.SourceKey);
                })
                .GroupBy(group => group.GetSchema<ManagedGroupSchema>().SourceKey)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            var desiredSourceKeys = new HashSet<string>(plan.groups.Select(group => group.sourceKey), StringComparer.Ordinal);
            foreach (var desired in plan.groups)
            {
                if (!managedBySource.TryGetValue(desired.sourceKey, out var group))
                {
                    var nameCollision = settings.FindGroup(desired.name);
                    if (nameCollision != null)
                    {
                        var collisionSchema = nameCollision.GetSchema<ManagedGroupSchema>();
                        if (collisionSchema == null || collisionSchema.ConfigGuid != plan.configGuid)
                            throw new InvalidOperationException($"Group 名称与现有手工 Group 或其他配置冲突：{desired.name}");
                        group = nameCollision;
                    }
                    else
                    {
                        group = settings.CreateGroup(
                            desired.name,
                            false,
                            false,
                            false,
                            null,
                            typeof(BundledAssetGroupSchema),
                            typeof(ContentUpdateGroupSchema),
                            typeof(ManagedGroupSchema));
                    }
                    managedBySource.Add(desired.sourceKey, group);
                }
                else if (!string.Equals(group.Name, desired.name, StringComparison.Ordinal))
                {
                    var nameCollision = settings.FindGroup(desired.name);
                    if (nameCollision != null && nameCollision != group)
                        throw new InvalidOperationException($"无法重命名自动 Group，名称已被占用：{desired.name}");
                    group.Name = desired.name;
                }

                ConfigureGroup(settings, group, desired, plan.configGuid);
                SynchronizeEntries(settings, group, desired);
            }

            if (config.deleteObsoleteManagedGroups)
            {
                foreach (var obsolete in managedGroups)
                {
                    var schema = obsolete.GetSchema<ManagedGroupSchema>();
                    if (schema != null && schema.ConfigGuid == plan.configGuid && !desiredSourceKeys.Contains(schema.SourceKey))
                        settings.RemoveGroup(obsolete);
                }
            }

            settings.SetDirty(AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
            AssetDatabase.SaveAssets();
        }

        [MenuItem("Tools/Addressables/Sync Groups", priority = 101)]
        public static void SyncGroups()
        {
            var config = AddressableAutoBuildConfig.LoadDefault();
            if (config == null)
            {
                EditorUtility.DisplayDialog("同步失败", "未找到默认 AddressableAutoBuildConfig。", "确定");
                return;
            }

            var hotUpdate = HotUpdateDllPreprocessor.Run(config);
            if (!hotUpdate.Succeeded)
            {
                EditorUtility.DisplayDialog("同步失败", string.Join("\n", hotUpdate.errors), "确定");
                return;
            }

            var plan = AddressableBuildPlanner.CreatePlan(config);
            if (!plan.IsValid)
            {
                EditorUtility.DisplayDialog("同步失败", string.Join("\n", plan.errors), "确定");
                return;
            }

            try
            {
                Apply(config, plan);
                EditorUtility.DisplayDialog(
                    "同步完成",
                    $"已同步 {plan.groups.Count} 个 Group、{plan.EntryCount} 个 Entry。",
                    "确定");
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogException(exception);
                EditorUtility.DisplayDialog("同步失败", exception.Message, "确定");
            }
        }

        private static void ConfigureRemoteCatalog(AddressableAssetSettings settings, bool hasRemoteGroups)
        {
            // 手动更新模式：启动期 Addressables 初始化不联网，远端 catalog 的检查/更新由
            // 入口场景的启动逻辑（Game.AOT.Boot.AddressablesBootFlow）显式驱动。
            settings.DisableCatalogUpdateOnStartup = true;

            if (!hasRemoteGroups)
                return;

            settings.BuildRemoteCatalog = true;
            if (!settings.RemoteCatalogBuildPath.SetVariableByName(settings, AddressableAssetSettings.kRemoteBuildPath) ||
                !settings.RemoteCatalogLoadPath.SetVariableByName(settings, AddressableAssetSettings.kRemoteLoadPath))
                throw new InvalidOperationException("Remote Catalog 无法绑定 Addressables Remote Profile 路径。");
        }

        private static void ConfigureGroup(
            AddressableAssetSettings settings,
            AddressableAssetGroup group,
            AddressablePlanGroup desired,
            string configGuid)
        {
            var bundled = group.GetSchema<BundledAssetGroupSchema>() ?? group.AddSchema<BundledAssetGroupSchema>(false);
            bundled.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackTogether;
            bundled.Compression = BundledAssetGroupSchema.BundleCompressionMode.LZ4;
            bundled.BundleNaming = BundledAssetGroupSchema.BundleNamingStyle.NoHash;
            bundled.IncludeAddressInCatalog = true;
            bundled.IncludeGUIDInCatalog = true;
            bundled.IncludeLabelsInCatalog = true;
            bundled.InternalBundleIdMode = BundledAssetGroupSchema.BundleInternalIdMode.GroupGuidProjectIdHash;

            // Remote 组：首启会把 bundle 地址改写成 StreamingAssets（Android 为 jar:file://），
            // 打开此开关后 AssetBundleProvider 走 UnityWebRequest + CachedAssetBundle，
            // 把包内资源"下载"进引擎缓存；Local 组保持 LoadFromFile，不绕道 UWR。
            bundled.UseUnityWebRequestForLocalBundles = desired.remote;

            var buildPathName = desired.remote ? AddressableAssetSettings.kRemoteBuildPath : AddressableAssetSettings.kLocalBuildPath;
            var loadPathName = desired.remote ? AddressableAssetSettings.kRemoteLoadPath : AddressableAssetSettings.kLocalLoadPath;
            if (!bundled.BuildPath.SetVariableByName(settings, buildPathName) ||
                !bundled.LoadPath.SetVariableByName(settings, loadPathName))
                throw new InvalidOperationException($"Group {group.Name} 无法绑定 Addressables Profile 路径。");

            var contentUpdate = group.GetSchema<ContentUpdateGroupSchema>() ?? group.AddSchema<ContentUpdateGroupSchema>(false);
            contentUpdate.StaticContent = desired.staticContent;

            var managed = group.GetSchema<ManagedGroupSchema>() ?? group.AddSchema<ManagedGroupSchema>(false);
            managed.Configure(configGuid, desired.sourceKey, desired.sourcePath, desired.typeToken, GeneratorVersion);
            EditorUtility.SetDirty(group);
        }

        private static void SynchronizeEntries(
            AddressableAssetSettings settings,
            AddressableAssetGroup group,
            AddressablePlanGroup desired)
        {
            var desiredGuids = new HashSet<string>(desired.entries.Select(entry => entry.guid), StringComparer.OrdinalIgnoreCase);
            foreach (var obsolete in group.entries.Where(entry => !desiredGuids.Contains(entry.guid)).ToList())
                settings.RemoveAssetEntry(obsolete.guid, false);

            foreach (var planned in desired.entries)
            {
                var entry = settings.CreateOrMoveEntry(planned.guid, group, false, false);
                if (entry == null)
                    throw new InvalidOperationException($"无法创建 Addressable Entry：{planned.assetPath}");
                entry.address = planned.address;
                entry.SetLabel(ManagedLabel, true, false, false);
                entry.SetLabel(TypeLabel(desired.typeToken), true, false, false);
                entry.SetLabel(AddressableLabels.MustDownload, desired.mustDownload, false, false);
                entry.SetLabel(AddressableLabels.LoadOnBoot, desired.loadOnBoot, false, false);
            }
        }

        private static string TypeLabel(string typeToken)
        {
            return "type:" + typeToken;
        }
    }
}
