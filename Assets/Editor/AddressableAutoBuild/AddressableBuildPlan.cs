using System;
using System.Collections.Generic;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    [Serializable]
    public sealed class AddressablePlanEntry
    {
        public string guid;
        public string assetPath;
        public string address;
        public bool publicAddress;
    }

    [Serializable]
    public sealed class AddressablePlanGroup
    {
        public string name;
        public string sourceKey;
        public string sourcePath;
        public string typeToken;
        public bool remote;
        public bool staticContent;
        public bool mustDownload;
        public bool loadOnBoot;
        public long sourceSizeBytes;
        public float maximumSourceSizeMB;
        public readonly List<AddressablePlanEntry> entries = new List<AddressablePlanEntry>();
    }

    public sealed class AddressableBuildPlan
    {
        public string configGuid;
        public readonly List<AddressablePlanGroup> groups = new List<AddressablePlanGroup>();
        public readonly List<string> warnings = new List<string>();
        public readonly List<string> errors = new List<string>();

        public bool IsValid => errors.Count == 0;
        public int EntryCount
        {
            get
            {
                var count = 0;
                foreach (var group in groups)
                    count += group.entries.Count;
                return count;
            }
        }
    }
}
