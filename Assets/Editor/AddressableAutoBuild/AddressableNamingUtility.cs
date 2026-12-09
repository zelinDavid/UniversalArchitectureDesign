using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public static class AddressableNamingUtility
    {
        public static string GetTypeToken(AddressableResourceType type)
        {
            return type.ToString();
        }

        public static string BuildGroupName(AddressableResourceType type, string relativeResourceName)
        {
            var segments = SplitPath(relativeResourceName).Select(NormalizeSegment).Where(s => !string.IsNullOrEmpty(s));
            return GetTypeToken(type) + "_" + string.Join("_", segments);
        }

        public static string BuildAdditionalAddress(string groupName, string assetName)
        {
            return groupName + "_" + NormalizeSegment(assetName);
        }

        public static string NormalizeSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length);
            var pendingUnderscore = false;
            foreach (var character in value.Trim())
            {
                if (char.IsLetterOrDigit(character))
                {
                    if (pendingUnderscore && builder.Length > 0 && builder[builder.Length - 1] != '_')
                        builder.Append('_');
                    builder.Append(character);
                    pendingUnderscore = false;
                }
                else
                {
                    pendingUnderscore = true;
                }
            }

            return builder.ToString().Trim('_');
        }

        public static string NormalizeAssetPath(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').TrimEnd('/');
        }

        public static string GetRelativeResourceName(string rootPath, string assetOrFolderPath)
        {
            var root = NormalizeAssetPath(rootPath);
            var path = NormalizeAssetPath(assetOrFolderPath);
            if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(root.Length + 1);
            else if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
                path = Path.GetFileName(path);

            if (Path.HasExtension(path))
                path = Path.ChangeExtension(path, null);
            return NormalizeAssetPath(path);
        }

        public static string GetAssemblyNameFromBytesPath(string assetPath)
        {
            var fileName = Path.GetFileName(assetPath);
            const string suffix = ".dll.bytes";
            return fileName != null && fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - suffix.Length)
                : Path.GetFileNameWithoutExtension(fileName);
        }

        private static IEnumerable<string> SplitPath(string value)
        {
            return (value ?? string.Empty).Split(new[] {'/', '\\'}, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
