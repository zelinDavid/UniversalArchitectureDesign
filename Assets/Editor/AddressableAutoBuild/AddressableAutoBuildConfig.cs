using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public enum AddressableResourceType
    {
        Model,
        Environment,
        Prefab,
        UI,
        Atlas,
        Font,
        VFX,
        Audio,
        Shader,
        Scene,
        Common,
        HotUpdateDll
    }

    public enum ResourceUnitDiscoveryMode
    {
        ChildFolderOrAsset,
        FolderContainingMatchingAssets
    }

    [Serializable]
    public sealed class AddressableResourceRule
    {
        public bool enabled = true;
        public AddressableResourceType type;
        public string rootPath = "Assets/GameAssets";
        public ResourceUnitDiscoveryMode discoveryMode = ResourceUnitDiscoveryMode.ChildFolderOrAsset;
        [Tooltip("仅匹配指定后缀。留空表示使用该类型的默认资源规则。")]
        public string requiredSuffix = string.Empty;
        public bool remote = true;
        public bool staticContent;
        [Tooltip("启动阶段必须下载完成。同步 Group 时会写到组内所有 Entry 的 mustDownload 标签上，仅供 Remote 规则使用。")]
        public bool mustDownload;
        [Tooltip("启动阶段显式加载并持有。同步 Group 时会写到组内所有 Entry 的 loadOnBoot 标签上，仅供 Local 规则使用。")]
        public bool loadOnBoot;
        [Min(1f)] public float maximumSourceSizeMB = 32f;
    }

    [Serializable]
    public sealed class HotUpdateAssemblyPackage
    {
        [Tooltip("不带 .dll 后缀的程序集名称，例如 Game.HotUpdate。")]
        public string assemblyName = "Game.HotUpdate";
        [Tooltip("相对于 HotUpdateDll 暂存根目录的子目录，例如 Game/HotUpdate。")]
        public string packageSubfolder = "Game/HotUpdate";
        public bool includePdbInDevelopmentBuild;
    }

    [CreateAssetMenu(fileName = "AddressableAutoBuildConfig", menuName = "Addressables/Auto Build Config")]
    public sealed class AddressableAutoBuildConfig : ScriptableObject
    {
        public const string DefaultAssetPath = "Assets/Settings/AddressableAutoBuildConfig.asset";

        [Header("资源规则")]
        public List<AddressableResourceRule> rules = new List<AddressableResourceRule>();

        [Header("同步策略")]
        public bool deleteObsoleteManagedGroups = true;
        public bool failWhenSourceUnitIsOversized;

        [Header("HybridCLR 热更新 DLL")]
        public bool compileHotUpdateDllBeforeBuild = true;
        public bool developmentHotUpdateDll;
        public string hotUpdateDllStagingRoot = "Assets/Generated/HotUpdateDll";
        public List<HotUpdateAssemblyPackage> hotUpdateAssemblies = new List<HotUpdateAssemblyPackage>();

        public static AddressableAutoBuildConfig LoadDefault()
        {
            return AssetDatabase.LoadAssetAtPath<AddressableAutoBuildConfig>(DefaultAssetPath);
        }

        public static AddressableAutoBuildConfig CreateDefault()
        {
            var existing = LoadDefault();
            if (existing != null)
                return existing;

            EnsureAssetFolder("Assets/Settings");
            var config = CreateInstance<AddressableAutoBuildConfig>();
            config.rules = CreateDefaultRules();
            config.hotUpdateAssemblies.Add(new HotUpdateAssemblyPackage());
            AssetDatabase.CreateAsset(config, DefaultAssetPath);
            AssetDatabase.SaveAssets();
            return config;
        }

        private static List<AddressableResourceRule> CreateDefaultRules()
        {
            return new List<AddressableResourceRule>
            {
                Rule(AddressableResourceType.Model, "Assets/GameAssets/Models/Characters"),
                Rule(AddressableResourceType.Model, "Assets/GameAssets/Models/Monsters"),
                Rule(AddressableResourceType.Model, "Assets/GameAssets/Models/NPC"),
                Rule(AddressableResourceType.Environment, "Assets/GameAssets/Environment"),
                Rule(AddressableResourceType.Prefab, "Assets/GameAssets/Prefabs"),
                Rule(AddressableResourceType.UI, "Assets/GameAssets/UI/Prefabs", 16f),
                Rule(AddressableResourceType.Atlas, "Assets/GameAssets/UI/Atlases", mustDownload: true),
                Rule(AddressableResourceType.Font, "Assets/GameAssets/Fonts", loadOnBoot: true),
                Rule(AddressableResourceType.VFX, "Assets/GameAssets/VFX"),
                Rule(AddressableResourceType.Audio, "Assets/GameAssets/Audio"),
                Rule(AddressableResourceType.Shader, "Assets/GameAssets/Shaders"),
                Rule(AddressableResourceType.Scene, "Assets/GameAssets/Scenes"),
                Rule(AddressableResourceType.Common, "Assets/GameAssets/Common"),
                new AddressableResourceRule
                {
                    type = AddressableResourceType.HotUpdateDll,
                    rootPath = "Assets/Generated/HotUpdateDll",
                    discoveryMode = ResourceUnitDiscoveryMode.FolderContainingMatchingAssets,
                    requiredSuffix = ".dll.bytes",
                    remote = true,
                    staticContent = false,
                    mustDownload = true,
                    maximumSourceSizeMB = 16f
                },
            };
        }

        private static AddressableResourceRule Rule(
            AddressableResourceType type,
            string path,
            float maxSizeMB = 32f,
            bool mustDownload = false,
            bool loadOnBoot = false)
        {
            return new AddressableResourceRule
            {
                type = type,
                rootPath = path,
                maximumSourceSizeMB = maxSizeMB,
                remote = type != AddressableResourceType.Shader && type != AddressableResourceType.Font,
                staticContent = type == AddressableResourceType.Shader || type == AddressableResourceType.Font,
                mustDownload = mustDownload,
                loadOnBoot = loadOnBoot
            };
        }

        private static void EnsureAssetFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
                return;

            var segments = folder.Split('/');
            var current = segments[0];
            for (var i = 1; i < segments.Length; i++)
            {
                var next = current + "/" + segments[i];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(current, segments[i]);
                current = next;
            }
        }
    }
}
