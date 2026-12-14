using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
        /// <summary>catalog 已就绪（本次复制，或沙盒里本来就是同一版本）。</summary>
        public bool Prepared;

        /// <summary>沙盒缓存里已有"不同版本"的 catalog（比种子新）→ 不使用种子，避免降级。</summary>
        public bool Superseded;

        public bool Failed;

        /// <summary>种子版本标识（catalog hash 的 sha256 前 16 位），也用作沙盒 bundle 目录名。</summary>
        public string Stamp;

        /// <summary>种子的 catalog hash 内容（与远端 catalog_base.hash 同源）。</summary>
        public string CatalogHash;

        public int CatalogFileCount;
        public int BundleCount;
        public string SeedDirectory;
        public string Error;

        // 供第二阶段（比对完 hash 之后）复制 bundle 使用。
        public string FolderName;
        public string TargetFolder;
        public SeedManifest Manifest;

        /// <summary>种子 bundle 文件名 → 沙盒绝对路径（用于地址改写）。</summary>
        public readonly Dictionary<string, string> BundlePathsByName =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 首包种子：分两步，避免"远端已更新还要白拷一遍大文件"。
    /// <list type="number">
    /// <item><b>Prepare</b>（Addressables 初始化前）：只把 StreamingAssets 里的 catalog（json/hash）播种到
    ///   persistentDataPath/com.unity.addressables/。若沙盒缓存已有**不同版本**的 catalog，则标记 Superseded、
    ///   什么都不覆盖（缓存为准，防止 catalog 降级）。</item>
    /// <item><b>InstallBundles</b>（远端 catalog 比对完之后）：只有"没有发生 catalog 更新"时才调用，
    ///   把种子 bundle 复制到 persistentDataPath/AddressableSeed/&lt;stamp&gt;/bundle/ 并生成地址改写。</item>
    /// </list>
    /// 远端有更新时由调用方 <b>Discard</b> 掉旧种子，本次走远端下载，下次启动也不会再复用它。
    /// </summary>
    public static class SeedInstaller
    {
        public const string DefaultFolderName = "AddressableSeed";
        public const string ManifestFileName = "seed_manifest.json";
        public const string SandboxFolderName = "AddressableSeed";

        private const string KindBundle = "Bundle";
        private const string KindCatalog = "Catalog";
        private const string KindCatalogHash = "CatalogHash";

        /// <summary>第一步：只播种 catalog（必须早于 Addressables 初始化）。</summary>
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
            result.CatalogFileCount = catalogs.Length + catalogHashes.Length;

            // 读种子的 catalog hash 内容（用于比对沙盒缓存是否已是别的版本）
            string seedHash = null;
            string seedHashFileName = null;
            var catalogHashFile = catalogHashes.FirstOrDefault();
            if (catalogHashFile != null)
            {
                seedHashFileName = FileName(catalogHashFile);
                string hashText = null;
                error = null;
                yield return StreamingAssetsIO.ReadText(
                    StreamingAssetsIO.Combine(folderName + "/" + targetFolder + "/" + catalogHashFile.relativePath),
                    text => hashText = text,
                    e => error = e);
                if (error == null && hashText != null)
                    seedHash = hashText.Trim();
            }

            result.CatalogHash = seedHash;
            result.Stamp = BuildStamp(seedHash, manifest.generatedAt);

            var catalogCacheDirectory = Path.Combine(Application.persistentDataPath, "com.unity.addressables");
            var cacheHashPath = seedHashFileName == null ? null : Path.Combine(catalogCacheDirectory, seedHashFileName);

            // 沙盒里已经有"不同版本"的 catalog → 缓存为准，不播种、不覆盖（防止 catalog 降级）。
            if (cacheHashPath != null && File.Exists(cacheHashPath))
            {
                string cachedHash = null;
                try
                {
                    cachedHash = File.ReadAllText(cacheHashPath).Trim();
                }
                catch (Exception exception)
                {
                    Debug.LogWarning("[Seed] 读取沙盒 catalog 缓存 hash 失败：" + exception.Message);
                }

                if (!string.IsNullOrEmpty(cachedHash) &&
                    !string.IsNullOrEmpty(seedHash) &&
                    !string.Equals(cachedHash, seedHash, StringComparison.OrdinalIgnoreCase))
                {
                    result.Superseded = true;
                    Debug.Log($"[Seed] 沙盒 catalog 缓存（{cachedHash.Substring(0, Math.Min(8, cachedHash.Length))}…）" +
                              $"与种子（{seedHash.Substring(0, Math.Min(8, seedHash.Length))}…）不同，跳过种子、以缓存为准。");
                    onDone?.Invoke(result);
                    yield break;
                }
            }

            // 播种 catalog：先 json、后 hash（hash 落盘 = 提交标记）。
            var orderedCatalogFiles = catalogs.Concat(catalogHashes).ToArray();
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
                    continue;
                }

                if (!string.IsNullOrEmpty(file.sha256) &&
                    !string.Equals(Sha256Hex(bytes), file.sha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.Failed = true;
                    result.Error = $"种子 catalog SHA-256 不匹配（{fileName}）";
                    Debug.LogWarning("[Seed] " + result.Error);
                    continue;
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
                }

                report?.Invoke((index + 1f) / Mathf.Max(1, orderedCatalogFiles.Length),
                    $"播种 catalog（{index + 1}/{orderedCatalogFiles.Length}）：{fileName}");
            }

            result.Prepared = !result.Failed;
            Debug.Log($"[Seed] catalog 播种{(result.Prepared ? "完成" : "失败")}：catalog={result.CatalogFileCount}，stamp={result.Stamp}");
            onDone?.Invoke(result);
        }

        /// <summary>第二步：catalog 比对"无更新"时才复制种子 bundle，并生成地址改写。</summary>
        public static IEnumerator InstallBundles(SeedInstallResult seed, Action<float, string> report, Action onDone)
        {
            if (seed == null || seed.Manifest == null || string.IsNullOrEmpty(seed.Stamp))
            {
                onDone?.Invoke();
                yield break;
            }

            var bundles = seed.Manifest.files.Where(file => IsKind(file, KindBundle)).ToArray();
            var seedRoot = Path.Combine(Application.persistentDataPath, SandboxFolderName, seed.Stamp);
            var bundleDirectory = Path.Combine(seedRoot, "bundle");
            seed.SeedDirectory = seedRoot;

            try
            {
                Directory.CreateDirectory(bundleDirectory);
            }
            catch (Exception exception)
            {
                seed.Failed = true;
                seed.Error = "创建种子目录失败：" + exception.Message;
                Debug.LogWarning("[Seed] " + seed.Error);
                onDone?.Invoke();
                yield break;
            }

            for (var index = 0; index < bundles.Length; index++)
            {
                var file = bundles[index];
                var fileName = FileName(file);
                var destination = Path.Combine(bundleDirectory, fileName);

                // 同 stamp 目录里的文件视为有效（stamp 由 catalog 版本决定），已存在就跳过复制。
                if (!File.Exists(destination))
                {
                    var sourcePath = StreamingAssetsIO.Combine(seed.FolderName + "/" + seed.TargetFolder + "/" + file.relativePath);
                    byte[] bytes = null;
                    string error = null;
                    yield return StreamingAssetsIO.ReadBytes(sourcePath, data => bytes = data, e => error = e);

                    if (error != null || bytes == null || bytes.Length == 0)
                    {
                        seed.Error = $"读取种子 bundle 失败（{fileName}）：{error ?? "空文件"}";
                        Debug.LogWarning("[Seed] " + seed.Error);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(file.sha256) &&
                        !string.Equals(Sha256Hex(bytes), file.sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        seed.Error = $"种子 bundle SHA-256 不匹配（{fileName}）";
                        Debug.LogWarning("[Seed] " + seed.Error);
                        continue;
                    }

                    try
                    {
                        File.WriteAllBytes(destination, bytes);
                    }
                    catch (Exception exception)
                    {
                        seed.Error = $"写入种子 bundle 失败（{fileName}）：{exception.Message}";
                        Debug.LogWarning("[Seed] " + seed.Error);
                        continue;
                    }
                }

                report?.Invoke((index + 1f) / Mathf.Max(1, bundles.Length),
                    $"复制种子 bundle（{index + 1}/{bundles.Length}）：{fileName}");
            }

            seed.BundlePathsByName.Clear();
            foreach (var file in bundles)
            {
                var fileName = FileName(file);
                var path = Path.Combine(bundleDirectory, fileName);
                if (File.Exists(path))
                    seed.BundlePathsByName[fileName] = path;
            }

            seed.BundleCount = seed.BundlePathsByName.Count;
            CleanupOtherStamps(Path.Combine(Application.persistentDataPath, SandboxFolderName), seed.Stamp);
            Debug.Log($"[Seed] 种子 bundle 就绪：{seed.BundleCount} 个（stamp={seed.Stamp}）");
            onDone?.Invoke();
        }

        /// <summary>远端 catalog 已更新：丢弃旧种子（本次与后续都不再使用它）。</summary>
        public static void Discard(SeedInstallResult seed)
        {
            if (seed == null || string.IsNullOrEmpty(seed.Stamp))
                return;

            var directory = Path.Combine(Application.persistentDataPath, SandboxFolderName, seed.Stamp);
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
                seed.BundlePathsByName.Clear();
                seed.BundleCount = 0;
                Debug.Log("[Seed] 远端 catalog 已更新，已丢弃旧种子目录：" + directory);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[Seed] 清理旧种子失败（{directory}）：{exception.Message}");
            }
        }

        /// <summary>
        /// 生成地址改写：远端 http 地址的文件名命中种子 → 换成沙盒文件路径
        /// （AssetBundleProvider 会走 LoadFromFile）。未命中返回原地址，交给后续（服务端前缀）改写。
        /// </summary>
        public static Func<string, string> CreateIdTransform(IDictionary<string, string> bundlePathsByName)
        {
            if (bundlePathsByName == null || bundlePathsByName.Count == 0)
                return null;

            var map = new Dictionary<string, string>(bundlePathsByName, StringComparer.OrdinalIgnoreCase);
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

                return map.TryGetValue(relative, out var localPath) ? localPath : internalId;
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

        private static string BuildStamp(string catalogHash, string generatedAt)
        {
            var source = string.IsNullOrEmpty(catalogHash) ? generatedAt ?? string.Empty : catalogHash;
            return Sha256Hex(Encoding.UTF8.GetBytes(source)).Substring(0, 16);
        }

        private static void CleanupOtherStamps(string sandboxRoot, string currentStamp)
        {
            if (!Directory.Exists(sandboxRoot))
                return;

            foreach (var directory in Directory.GetDirectories(sandboxRoot))
            {
                if (string.Equals(Path.GetFileName(directory), currentStamp, StringComparison.Ordinal))
                    continue;

                try
                {
                    Directory.Delete(directory, true);
                    Debug.Log("[Seed] 清理旧种子目录：" + directory);
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[Seed] 清理旧种子目录失败（{directory}）：{exception.Message}");
                }
            }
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