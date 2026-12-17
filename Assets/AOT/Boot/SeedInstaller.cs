using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;

namespace Game.AOT.Boot
{
    /// <summary>首包种子清单（由 AutoBuild 写在 StreamingAssets/AddressableSeed/&lt;BuildTarget&gt;/seed_manifest.json）。</summary>
    [Serializable]
    public sealed class SeedManifest
    {
        public int formatVersion;
        public string generatedAt;
        public string buildTarget;
        public string remoteLoadPath;
        public SeedFile[] files;
    }

    [Serializable]
    public sealed class SeedFile
    {
        public string relativePath;
        public string remoteRelativePath;
        public string remoteUrl;
        public string kind;
        public long sizeBytes;
        public string sha256;
    }

    public sealed class SeedInstallResult
    {
        /// <summary>缓存目录里还没有导入完成标记（视为首次启动，需要把首包资源导入缓存）。</summary>
        public bool FirstLaunch;

        /// <summary>本次把种子 catalog（json/hash）播种到了沙盒缓存目录。</summary>
        public bool CatalogSeeded;

        public bool Failed;

        /// <summary>种子的 catalog hash 内容（与远端 catalog_base.hash 同源）。</summary>
        public string CatalogHash;

        /// <summary>catalog hash 文件名（如 catalog_base.hash）。</summary>
        public string CatalogHashFileName;

        public int CatalogFileCount;
        public int BundleCount;
        public string Error;

        public string FolderName;
        public string TargetFolder;
        public SeedManifest Manifest;

        /// <summary>引擎缓存目录（Addressables 的 CacheDirectoryOverride）。</summary>
        public string CacheDirectory;

        /// <summary>首包资源导入完成标记（放在缓存目录里，清缓存会一并清掉）。</summary>
        public string MarkerPath;

        /// <summary>种子 bundle 文件名 → StreamingAssets URL（用于首启地址改写，让 Addressables 从包内"下载"进缓存）。</summary>
        public readonly Dictionary<string, string> BundleUrlsByName =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool Available => !Failed && BundleCount > 0;
    }

    /// <summary>
    /// 首包种子：首次启动（缓存目录没有导入完成标记）时，把 StreamingAssets 里的 catalog 播种到沙盒，
    /// 并提供"远端 bundle 地址 → StreamingAssets 地址"的映射。Addressables 在下载 mustDownload 时会顺着
    /// 这个映射从包内读取 bundle，并写进引擎缓存（需要 Remote 组打开 UseUnityWebRequestForLocalBundles）。
    /// 导入完成后由调用方 MarkImported，后续启动不再映射，直接走远端比对与差异下载。
    /// </summary>
    public static class SeedInstaller
    {
        public const string DefaultFolderName = "AddressableSeed";
        public const string ManifestFileName = "seed_manifest.json";

        /// <summary>引擎缓存目录（与 CacheInitializationSettings 的 CacheDirectoryOverride 保持一致）。</summary>
        public const string CacheRelativeDirectory = "com.unity.addressables/ab_cache";

        private const string MarkerFileName = "seed_imported.flag";
        private const string KindBundle = "Bundle";
        private const string KindCatalog = "Catalog";
        private const string KindCatalogHash = "CatalogHash";

        /// <summary>
        /// 初始化 Addressables 之前调用：判断是否首次启动，生成 StreamingAssets 映射；
        /// 首次启动时把种子 catalog（json/hash）播种到 persistentDataPath/com.unity.addressables/。
        /// </summary>
        public static IEnumerator Prepare(string folderName, Action<float, string> report, Action<SeedInstallResult> onDone)
        {
            var result = new SeedInstallResult();
            folderName = string.IsNullOrEmpty(folderName) ? DefaultFolderName : folderName;
            result.FolderName = folderName;

            var targetFolder = ResolveTargetFolder();
            result.TargetFolder = targetFolder;
            if (string.IsNullOrEmpty(targetFolder))
            {
                result.Failed = true;
                result.Error = "当前平台没有对应的种子目录。";
                onDone?.Invoke(result);
                yield break;
            }

            var cacheDirectory = Path.Combine(
                Application.persistentDataPath,
                CacheRelativeDirectory.Replace('/', Path.DirectorySeparatorChar));
            result.CacheDirectory = cacheDirectory;
            result.MarkerPath = Path.Combine(cacheDirectory, MarkerFileName);
            result.FirstLaunch = !File.Exists(result.MarkerPath);

            var manifestPath = StreamingAssetsIO.Combine(folderName + "/" + targetFolder + "/" + ManifestFileName);
            string manifestText = null;
            string error = null;
            yield return StreamingAssetsIO.ReadText(manifestPath, text => manifestText = text, e => error = e);
            if (error != null)
            {
                result.Failed = true;
                result.Error = error;
                Debug.Log($"[Seed] 没有首包种子（StreamingAssets/{folderName}/{targetFolder}），跳过：{error}");
                onDone?.Invoke(result);
                yield break;
            }

            SeedManifest manifest = null;
            try
            {
                manifest = JsonUtility.FromJson<SeedManifest>(manifestText);
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }

            if (manifest == null || manifest.files == null || manifest.files.Length == 0)
            {
                result.Failed = true;
                result.Error = error ?? "种子清单为空。";
                Debug.Log("[Seed] 种子清单为空或解析失败，跳过。" + result.Error);
                onDone?.Invoke(result);
                yield break;
            }

            result.Manifest = manifest;
            var catalogs = manifest.files.Where(file => IsKind(file, KindCatalog)).ToArray();
            var catalogHashes = manifest.files.Where(file => IsKind(file, KindCatalogHash)).ToArray();
            var bundles = manifest.files.Where(file => IsKind(file, KindBundle)).ToArray();
            result.CatalogFileCount = catalogs.Length + catalogHashes.Length;

            // 文件名 → StreamingAssets URL（Android 为 jar:file://…，其它平台为 file:///…）。
            foreach (var file in bundles)
            {
                var fileName = FileName(file);
                result.BundleUrlsByName[fileName] = StreamingAssetsIO.ToRequestUrl(
                    StreamingAssetsIO.Combine(folderName + "/" + targetFolder + "/" + file.relativePath));
            }

            result.BundleCount = result.BundleUrlsByName.Count;
            var catalogHashFile = catalogHashes.FirstOrDefault();
            if (catalogHashFile != null)
                result.CatalogHashFileName = FileName(catalogHashFile);

            if (!result.FirstLaunch)
            {
                Debug.Log($"[Seed] 缓存目录已有导入完成标记，跳过首包种子：bundle={result.BundleCount}");
                onDone?.Invoke(result);
                yield break;
            }

            // 读种子 catalog hash 内容（仅用于日志/排查）。
            if (catalogHashFile != null)
            {
                string hashText = null;
                error = null;
                yield return StreamingAssetsIO.ReadText(
                    StreamingAssetsIO.Combine(folderName + "/" + targetFolder + "/" + catalogHashFile.relativePath),
                    text => hashText = text,
                    e => error = e);
                if (error == null && hashText != null)
                    result.CatalogHash = hashText.Trim();
            }

            // 首次启动：播种 catalog（先 json、后 hash，hash 落盘 = 提交标记），让远端比对命中"无更新"。
            var orderedCatalogFiles = catalogs.Concat(catalogHashes).ToArray();
            var catalogCacheDirectory = Path.Combine(Application.persistentDataPath, "com.unity.addressables");
            try
            {
                Directory.CreateDirectory(catalogCacheDirectory);
            }
            catch (Exception exception)
            {
                result.Failed = true;
                result.Error = "创建 catalog 缓存目录失败：" + exception.Message;
                Debug.LogWarning("[Seed] " + result.Error);
                onDone?.Invoke(result);
                yield break;
            }

            for (var index = 0; index < orderedCatalogFiles.Length; index++)
            {
                var file = orderedCatalogFiles[index];
                var fileName = FileName(file);
                var sourcePath = StreamingAssetsIO.Combine(folderName + "/" + targetFolder + "/" + file.relativePath);
                byte[] bytes = null;
                error = null;
                yield return StreamingAssetsIO.ReadBytes(sourcePath, data => bytes = data, e => error = e);

                if (error != null || bytes == null || bytes.Length == 0)
                {
                    result.Failed = true;
                    result.Error = $"读取种子 catalog 失败（{fileName}）：{error ?? "空文件"}";
                    Debug.LogWarning("[Seed] " + result.Error);
                    onDone?.Invoke(result);
                    yield break;
                }

                if (!string.IsNullOrEmpty(file.sha256) &&
                    !string.Equals(Sha256Hex(bytes), file.sha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.Failed = true;
                    result.Error = $"种子 catalog SHA-256 不匹配（{fileName}）";
                    Debug.LogWarning("[Seed] " + result.Error);
                    onDone?.Invoke(result);
                    yield break;
                }

                try
                {
                    File.WriteAllBytes(Path.Combine(catalogCacheDirectory, fileName), bytes);
                }
                catch (Exception exception)
                {
                    result.Failed = true;
                    result.Error = $"写入 catalog 缓存失败（{fileName}）：{exception.Message}";
                    Debug.LogWarning("[Seed] " + result.Error);
                    onDone?.Invoke(result);
                    yield break;
                }

                report?.Invoke((index + 1f) / Mathf.Max(1, orderedCatalogFiles.Length),
                    $"播种种子 catalog（{index + 1}/{orderedCatalogFiles.Length}）：{fileName}");
            }

            result.CatalogSeeded = true;
            Debug.Log($"[Seed] 首次启动：catalog 已播种（{result.CatalogFileCount}），bundle 映射 {result.BundleCount} 个");
            onDone?.Invoke(result);
        }

        /// <summary>首包资源导入缓存成功后调用：写入完成标记，后续启动不再做首包映射。</summary>
        public static void MarkImported(SeedInstallResult seed)
        {
            if (seed == null || string.IsNullOrEmpty(seed.MarkerPath))
                return;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(seed.MarkerPath));
                File.WriteAllText(seed.MarkerPath, DateTime.UtcNow.ToString("O"));
                Debug.Log("[Seed] 首包资源已导入缓存，写入完成标记：" + seed.MarkerPath);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[Seed] 写首包导入完成标记失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 生成地址改写：远端 http 地址的文件名命中种子 → 换成 StreamingAssets URL，
        /// 由 AssetBundleProvider 走 UnityWebRequest + CachedAssetBundle 从包内读取并写入缓存。
        /// 未命中返回原地址，交给后续（服务端前缀）改写。
        /// </summary>
        public static Func<string, string> CreateIdTransform(IDictionary<string, string> bundleUrlsByName)
        {
            if (bundleUrlsByName == null || bundleUrlsByName.Count == 0)
                return null;

            var map = new Dictionary<string, string>(bundleUrlsByName, StringComparer.OrdinalIgnoreCase);
            return internalId =>
            {
                if (string.IsNullOrEmpty(internalId) || !IsHttpUrl(internalId))
                    return internalId;

                var schemeEnd = internalId.IndexOf("://", StringComparison.Ordinal) + 3;
                var pathStart = internalId.IndexOf('/', schemeEnd);
                if (pathStart < 0 || pathStart == internalId.Length - 1)
                    return internalId;

                var relative = internalId.Substring(pathStart + 1);
                if (relative.IndexOf('/') >= 0)
                    return internalId; // 只支持根下平铺

                return map.TryGetValue(relative, out var streamingUrl) ? streamingUrl : internalId;
            };
        }

        private static string ResolveTargetFolder()
        {
            return AotMetadataLoader.ResolveBuildTargetFolder();
        }

        private static bool IsKind(SeedFile file, string kind)
        {
            return string.Equals(file.kind, kind, StringComparison.OrdinalIgnoreCase);
        }

        private static string FileName(SeedFile file)
        {
            return Path.GetFileName(file.remoteRelativePath);
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2")));
            }
        }

        private static bool IsHttpUrl(string value)
        {
            return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }
    }
}