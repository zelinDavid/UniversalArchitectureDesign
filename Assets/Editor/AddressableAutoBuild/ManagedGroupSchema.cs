using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class ManagedGroupSchema : AddressableAssetGroupSchema
    {
        [SerializeField] private string configGuid;
        [SerializeField] private string sourceKey;
        [SerializeField] private string sourcePath;
        [SerializeField] private string resourceType;
        [SerializeField] private string generatorVersion;

        public string ConfigGuid => configGuid;
        public string SourceKey => sourceKey;
        public string SourcePath => sourcePath;
        public string ResourceType => resourceType;
        public string GeneratorVersion => generatorVersion;

        public void Configure(string ownerConfigGuid, string key, string path, string type, string version)
        {
            configGuid = ownerConfigGuid;
            sourceKey = key;
            sourcePath = path;
            resourceType = type;
            generatorVersion = version;
            EditorUtility.SetDirty(this);
        }
    }
}
