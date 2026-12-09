using UnityEditor.AddressableAssets.Build.DataBuilders;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.Build.Pipeline;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    [CreateAssetMenu(
        fileName = "FixedGroupNameBuildScriptPackedMode.asset",
        menuName = "Addressables/Content Builders/Fixed Group Name Build Script")]
    public sealed class FixedGroupNameBuildScriptPackedMode : BuildScriptPackedMode
    {
        public override string Name => "Fixed Group Name Build Script";

        protected override string ConstructAssetBundleName(
            AddressableAssetGroup assetGroup,
            BundledAssetGroupSchema schema,
            BundleDetails info,
            string assetBundleName)
        {
            if (assetGroup == null || assetGroup.GetSchema<ManagedGroupSchema>() == null)
                return base.ConstructAssetBundleName(assetGroup, schema, info, assetBundleName);

            if (schema.BundleNaming != BundledAssetGroupSchema.BundleNamingStyle.NoHash)
                return base.ConstructAssetBundleName(assetGroup, schema, info, assetBundleName);

            var groupName = PathStem(assetGroup.Name);

            // Addressables needs a temporary hash while it finalizes the catalog.
            // Its NoHash post-process strips the final "_<hash>" suffix from the
            // file and catalog location, leaving exactly "<group>.bundle".
            return $"{groupName}_{info.Hash}.bundle";
        }

        internal static string FinalBundleFileName(string groupName)
        {
            return PathStem(groupName) + ".bundle";
        }

        private static string PathStem(string groupName)
        {
            return groupName
                .Replace(" ", string.Empty)
                .Replace('\\', '/')
                .Replace("//", "/")
                .ToLowerInvariant();
        }
    }
}
