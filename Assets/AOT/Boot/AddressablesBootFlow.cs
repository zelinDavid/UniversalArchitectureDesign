using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Game.AOT.Addressable;
using HybridCLR;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;

namespace Game.AOT.Boot
{
    /// <summary>启动流程所处的阶段。</summary>
    public enum BootStage
    {
        None = 0,
        LoadingAotMetadata = 1,
        InstallingSeed = 2,
        ResolvingRemoteAddress = 3,
        InitializingAddressables = 4,
        LoadingLocalResources = 5,
        CheckingCatalogUpdates = 6,
        UpdatingCatalogs = 7,
        DownloadingMustDownload = 8,
        ImportingSeedResources = 9,
        LoadingHotUpdate = 10,
        Completed = 11,
    }

    /// <summary>启动流程参数，由入口组件（BootEntry）在 Inspector 上配置。</summary>
    public sealed class BootOptions
    {
        public int catalogUpdateMaxAttempts = 3;
        public int mustDownloadMaxAttempts = 3;
        public float retryDelaySeconds = 2f;

        /// <summary>是否启用"服务端下发远端前缀"（当前为测试实现，写死地址；关闭则用构建时烘死地址）。</summary>
        public bool useRemoteAddress = true;

        /// <summary>是否安装首包种子（沙盒里没有种子目录时，把 StreamingAssets 里的远端资源复制过去）。</summary>
        public bool installSeed = true;

        /// <summary>首包种子目录（StreamingAssets 下的子目录名）。</summary>
        public string seedFolder = SeedInstaller.DefaultFolderName;

        /// <summary>AOT 补充元数据的 StreamingAssets 子目录（AutoBuild 写入；留空则用默认 AOTDlls）。</summary>
        public string aotMetadataFolder = AotMetadataLoader.DefaultFolderName;

        /// <summary>热更程序集在 Addressables 里的地址列表。</summary>
        public string[] hotUpdateAssemblyAddresses = {"HotUpdateDll_Game_HotUpdate"};

        /// <summary>热更业务入口类型（反射调用，留空表示只加载不调用）。</summary>
        public string hotUpdateEntryType = "Game.HotUpdate.Boot.HotUpdateEntry";

        /// <summary>热更业务入口方法名（无参静态方法）。</summary>
        public string hotUpdateEntryMethod = "Run";
    }

    /// <summary>启动进度快照，供 Loading UI 订阅。</summary>
    public struct BootProgress
    {
        public BootStage Stage;
        public float StageProgress;
        public float OverallProgress;
        public string Message;
    }

    /// <summary>
    /// 启动流程结果。远端检查/更新/下载失败不会中断启动，对应失败项在这里标记，由后续 Loading UI 决定如何提示或重试。
    /// </summary>
    public sealed class BootResult
    {
        public bool Succeeded;
        public bool SkippedRemoteInEditor;
        public bool CatalogCheckFailed;
        public bool CatalogUpdateFailed;
        public bool CatalogUpdated;
        public bool MustDownloadSkipped;
        public bool MustDownloadFailed;
        public bool LocalResourcesFailed;
        public int LocalResourceCount;
        public int AotMetadataCount;
        public bool HotUpdateLoaded;
        public int HotUpdateAssemblyCount;
        public bool HotUpdateEntryInvoked;
        public string HotUpdateEntryResult;
        public bool RemoteAddressApplied;
        public string RemoteAddress;
        public string RemoteAddressError;
        public bool SeedInstalled;
        public int SeedBundleCount;
        public string SeedError;
        public long DownloadSizeBytes;
        public long DownloadedBytes;
        public string Error;
        public readonly List<string> Warnings = new List<string>();

        /// <summary>是否存在降级项（警告或任一远端步骤失败）。</summary>
        public bool HasWarning => Warnings.Count > 0 || CatalogCheckFailed || CatalogUpdateFailed || MustDownloadFailed;
    }

    /// <summary>
    /// Addressables 启动流程：手动检查并更新远端 catalog，然后只下载 mustDownload 标签的资源组。
    /// <para>
    /// 前提：Addressables Settings 的 Disable Catalog Update On Startup 必须为 true（由 AutoBuild 工具保证），
    /// 这样 Addressables 初始化只读取本地 catalog/缓存，不会在初始化阶段隐式联网。
    /// </para>
    /// 远端步骤失败时按配置重试，重试耗尽后降级继续，不阻塞启动。
    /// </summary>
    public static class AddressablesBootFlow
    {
        private const float InitializeWeight = 0.10f;
        private const float RemoteAddressWeight = 0.05f;
        private const float AotWeight = 0.10f;
        private const float SeedWeight = 0.05f;
        private const float LocalWeight = 0.10f;
        private const float ImportSeedWeight = 0.15f;
        private const float CheckWeight = 0.05f;
        private const float UpdateWeight = 0.10f;
        private const float DownloadWeight = 0.20f;
        private const float HotUpdateWeight = 0.10f;

        private const float AotBase = 0f;
        private const float SeedBase = AotBase + AotWeight;
        private const float RemoteAddressBase = SeedBase + SeedWeight;
        private const float InitBase = RemoteAddressBase + RemoteAddressWeight;
        private const float LocalBase = InitBase + InitializeWeight;
        private const float ImportSeedBase = LocalBase + LocalWeight;
        private const float CheckBase = ImportSeedBase + ImportSeedWeight;
        private const float UpdateBase = CheckBase + CheckWeight;
        private const float DownloadBase = UpdateBase + UpdateWeight;
        private const float HotUpdateBase = DownloadBase + DownloadWeight;

        /// <summary>进度变化回调（阶段切换与下载期间每帧触发）。</summary>
        public static event Action<BootProgress> ProgressChanged;

        /// <summary>流程结束回调（成功或降级都会触发一次）。</summary>
        public static event Action<BootResult> Completed;

        /// <summary>当前阶段。</summary>
        public static BootStage Stage { get; private set; }

        /// <summary>最近一次进度快照，晚订阅者可先读取它恢复 UI。</summary>
        public static BootProgress CurrentProgress { get; private set; }

        /// <summary>最近一次运行结果；未运行时为 null。</summary>
        public static BootResult LastResult { get; private set; }

        /// <summary>是否有流程正在运行。</summary>
        public static bool IsRunning { get; private set; }

        /// <summary>
        /// 启动期加载并持有的本地资源（Local 组、loadOnBoot 标签）。游戏运行期不释放，
        /// 保证后续场景/UI 直接使用这些字体与 Shader 时已经就绪。
        /// </summary>
        public static AsyncOperationHandle<IList<object>> LocalResources { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            ProgressChanged = null;
            Completed = null;
            Stage = BootStage.None;
            CurrentProgress = default;
            LastResult = null;
            IsRunning = false;
            LocalResources = default;
            HotUpdateAssemblies.Reset();
        }

        /// <summary>
        /// 执行启动流程。可直接由场景组件 StartCoroutine，也可由后续 Loading UI 接管驱动。
        /// </summary>
        public static IEnumerator Run(BootOptions options)
        {
            if (IsRunning)
            {
                Debug.LogWarning("[Boot] 启动流程已在运行，忽略本次调用。");
                yield break;
            }

            IsRunning = true;
            LastResult = null;
            var result = new BootResult();
            var steps = RunSteps(options ?? new BootOptions(), result);

            // 外层驱动内层流程，捕获同步段抛出的异常，保证状态与 Completed 回调一定能收尾。
            while (true)
            {
                bool moved;
                try
                {
                    moved = steps.MoveNext();
                }
                catch (Exception exception)
                {
                    result.Error = exception.ToString();
                    Debug.LogException(exception);
                    break;
                }

                if (!moved)
                    break;

                yield return steps.Current;
            }

            IsRunning = false;
            result.Succeeded = string.IsNullOrEmpty(result.Error);
            Stage = BootStage.Completed;
            LastResult = result;
            Report(BootStage.Completed, 1f, 1f, result.Succeeded ? "启动流程完成" : "启动流程结束（存在错误）");
            Debug.Log($"[Boot] 启动流程结束：Succeeded={result.Succeeded}，CatalogUpdated={result.CatalogUpdated}，" +
                      $"远端地址={result.RemoteAddressApplied}，种子={result.SeedInstalled}({result.SeedBundleCount})，本地资源={result.LocalResourceCount}，" +
                      $"热更={result.HotUpdateLoaded}/{result.HotUpdateEntryInvoked}，" +
                      $"下载 {FormatBytes(result.DownloadedBytes)}，降级={result.HasWarning}");
            InvokeCompleted(result);
        }

        private static IEnumerator RunSteps(BootOptions options, BootResult result)
        {
            Func<string, string> seedTransform = null;
            Func<string, string> remoteTransform = null;
            SeedInstallResult seed = null;

            // 1) AOT 补充元数据：随 APK 放在 StreamingAssets（与出包绑定，不走 Addressables），必须早于任何热更代码。
            yield return LoadAotMetadata(options, result);

            // 2) 首包种子（Addressables 初始化之前）：首次启动（缓存目录没有导入完成标记）时，
            //    播种 StreamingAssets 里的 catalog，并把远端 bundle 地址映射到 StreamingAssets；
            //    非首次启动不映射，直接走远端。
            if (options.installSeed)
            {
                Report(BootStage.InstallingSeed, 0f, SeedBase, "准备首包种子");
                yield return SeedInstaller.Prepare(
                    options.seedFolder,
                    (progress, message) => Report(BootStage.InstallingSeed, progress, SeedBase + SeedWeight * progress, message),
                    prepared => seed = prepared);

                if (seed != null && seed.Failed)
                {
                    result.SeedError = seed.Error;
                    AddWarning(result, "首包种子不可用（回退远端下载）：" + seed.Error);
                }
                else if (seed != null && seed.FirstLaunch && seed.Available)
                {
                    seedTransform = SeedInstaller.CreateIdTransform(seed.BundleUrlsByName);
                    result.SeedBundleCount = seed.BundleCount;
                    Debug.Log($"[Boot] 首次启动：首包 bundle 映射到 StreamingAssets（{seed.BundleCount} 个），导入后写入缓存。");
                }
                else if (seed != null)
                {
                    Debug.Log("[Boot] 缓存目录已有首包导入记录，跳过种子映射。");
                }

                Report(BootStage.InstallingSeed, 1f, SeedBase + SeedWeight, "首包种子处理完成");
            }

            // 3) 远端地址（可选，当前为测试实现）：向 Provider 要前缀，与 location 里的文件名拼接。
            //    必须早于 InitializeAsync：catalog 的 hash/catalog 请求也会走 InternalIdTransformFunc。
            if (options.useRemoteAddress)
            {
                Report(BootStage.ResolvingRemoteAddress, 0f, RemoteAddressBase, "解析远端地址");
                var provider = RemoteAddressProvider.Provider;
                var remoteRoot = string.Empty;
                string resolveError = null;
                if (provider == null)
                {
                    resolveError = "未配置远端地址 Provider。";
                }
                else
                {
                    try
                    {
                        if (!provider.TryResolve(out remoteRoot, out var error))
                            resolveError = error ?? "Provider 返回空地址。";
                    }
                    catch (Exception exception)
                    {
                        resolveError = exception.Message;
                    }
                }

                if (resolveError == null &&
                    RemoteAddressResolver.TryCreateTransform(remoteRoot, out var transform, out var transformError))
                {
                    remoteTransform = transform;
                    result.RemoteAddressApplied = true;
                    result.RemoteAddress = remoteRoot.Trim().TrimEnd('/');
                    Debug.Log($"[Boot] 远端地址重写已启用（测试接口，写死前缀）：{result.RemoteAddress}");
                }
                else
                {
                    result.RemoteAddressError = resolveError ?? "远端前缀校验失败。";
                    AddWarning(result, "远端地址不可用，继续使用构建时烘死的地址：" + result.RemoteAddressError);
                }

                Report(BootStage.ResolvingRemoteAddress, 1f, RemoteAddressBase + RemoteAddressWeight, "解析远端地址");
            }

            // 4) 安装地址改写链（首启 = 种子映射 + 服务端前缀；非首启只有服务端前缀）。
            InstallAddressTransform(seedTransform, remoteTransform);

            // 4) 初始化 Addressables：只读本地 catalog/缓存，不联网。
            Report(BootStage.InitializingAddressables, 0f, InitBase, "初始化 Addressables");
            AsyncOperationHandle<IResourceLocator> initHandle = default;
            try
            {
                initHandle = Addressables.InitializeAsync(false);
            }
            catch (Exception exception)
            {
                result.Error = "Addressables 初始化失败：" + exception.Message;
                yield break;
            }

            yield return Wait(initHandle, BootStage.InitializingAddressables, InitBase, InitializeWeight, "初始化 Addressables");
            var initSucceeded = initHandle.Status == AsyncOperationStatus.Succeeded;
            var initError = initHandle.OperationException;
            Release(initHandle);
            if (!initSucceeded)
            {
                result.Error = "Addressables 初始化失败：" + DescribeError(initError);
                yield break;
            }

            // 5) 加载并持有本地启动资源（Local 组，loadOnBoot 标签）。
            //    必须在远端 catalog 比较/更新之前完成：UpdateCatalogs 会原地替换 locator，
            //    之后再按地址取本地资源可能落到与包内不一致的路径上。
            Report(BootStage.LoadingLocalResources, 0f, LocalBase, "加载本地启动资源");
            AsyncOperationHandle<IList<IResourceLocation>> localLocationHandle = default;
            try
            {
                localLocationHandle = Addressables.LoadResourceLocationsAsync(AddressableLabels.LoadOnBoot, typeof(object));
            }
            catch (Exception exception)
            {
                result.LocalResourcesFailed = true;
                AddWarning(result, "查询本地启动资源失败：" + exception.Message);
            }

            if (localLocationHandle.IsValid())
            {
                yield return Wait(localLocationHandle, BootStage.LoadingLocalResources, LocalBase, LocalWeight, "查询本地启动资源");
                if (localLocationHandle.Status != AsyncOperationStatus.Succeeded)
                {
                    result.LocalResourcesFailed = true;
                    AddWarning(result, "查询本地启动资源失败：" + DescribeError(localLocationHandle.OperationException));
                }
                else if (localLocationHandle.Result == null || localLocationHandle.Result.Count == 0)
                {
                    Report(BootStage.LoadingLocalResources, 1f, LocalBase + LocalWeight, "没有 loadOnBoot 本地资源");
                    Debug.Log("[Boot] 没有 loadOnBoot 标签的本地资源，跳过本地预加载。");
                }
                else
                {
                    var localLocations = localLocationHandle.Result;
                    var requestCount = localLocations.Count;
                    AsyncOperationHandle<IList<object>> localLoadHandle = default;
                    try
                    {
                        localLoadHandle = Addressables.LoadAssetsAsync<object>(localLocations, null);
                    }
                    catch (Exception exception)
                    {
                        result.LocalResourcesFailed = true;
                        AddWarning(result, "加载本地启动资源失败：" + exception.Message);
                    }

                    if (localLoadHandle.IsValid())
                    {
                        while (!localLoadHandle.IsDone)
                        {
                            var percent = Mathf.Clamp01(localLoadHandle.PercentComplete);
                            Report(BootStage.LoadingLocalResources, percent, LocalBase + LocalWeight * percent,
                                $"加载本地启动资源（{requestCount} 项）");
                            yield return null;
                        }

                        if (localLoadHandle.Status == AsyncOperationStatus.Succeeded)
                        {
                            // 持有不释放：后续场景/UI 直接使用，且不受 catalog 更新影响。
                            LocalResources = localLoadHandle;
                            result.LocalResourceCount = localLoadHandle.Result != null ? localLoadHandle.Result.Count : requestCount;
                            Report(BootStage.LoadingLocalResources, 1f, LocalBase + LocalWeight,
                                $"本地启动资源就绪（{result.LocalResourceCount} 项）");
                            Debug.Log($"[Boot] 本地启动资源加载完成并持有：{result.LocalResourceCount} 项。");
                        }
                        else
                        {
                            result.LocalResourcesFailed = true;
                            AddWarning(result, "加载本地启动资源失败：" + DescribeError(localLoadHandle.OperationException));
                            Release(localLoadHandle);
                        }
                    }
                }

                Release(localLocationHandle);
            }

#if UNITY_EDITOR && !BOOT_REMOTE_UPDATE_IN_EDITOR
            // Editor 默认不联网：Remote.LoadPath 是 Profile 占位地址，需要联调远端流程时在
            // Player Settings → Scripting Define Symbols 添加 BOOT_REMOTE_UPDATE_IN_EDITOR 后重新编译。
            result.SkippedRemoteInEditor = true;
            Debug.Log("[Boot] Editor 模式默认跳过远端 catalog 检查与 mustDownload 下载。" +
                      "需要联调远端流程时，在 Player Settings 的 Scripting Define Symbols 添加 BOOT_REMOTE_UPDATE_IN_EDITOR。");
            yield break;
#endif

            // 6) 首启导入：地址此时指向 StreamingAssets，DownloadDependencies 会把 mustDownload 的包
            //    从包内读取并写进引擎缓存（Remote 组已打开 UseUnityWebRequestForLocalBundles）。
            //    导入完成后立刻切回远端映射，后面的 catalog 比对/差异下载都按远端地址算。
            if (seedTransform != null)
            {
                yield return ImportSeedResources(seed, options, result);
                seedTransform = null;
                InstallAddressTransform(null, remoteTransform);
                Debug.Log("[Boot] 首包导入结束，地址映射已切回远端。");
            }

            // 7) 检查并更新远端 catalog（catalog 永远走服务器，种子不参与）。
            yield return CheckAndUpdateCatalog(options, result);

            // 8) 只下载 mustDownload 标签的资源组（已在缓存里的同名同 hash 的包不会重复下载）。
            yield return DownloadMustDownload(options, result);

            // 7) 加载热更 dll（mustDownload 下载完成之后），并反射调用热更业务入口。
            var hotUpdateAddresses = options.hotUpdateAssemblyAddresses;
            if (HotUpdateAssemblies.Count > 0)
            {
                Report(BootStage.LoadingHotUpdate, 1f, 1f, "热更程序集已加载（跳过重复加载）");
            }
            else if (hotUpdateAddresses == null || hotUpdateAddresses.Length == 0)
            {
                Report(BootStage.LoadingHotUpdate, 1f, 1f, "未配置热更程序集地址（跳过）");
                Debug.Log("[Boot] 未配置热更程序集地址，跳过热更 dll 加载。");
            }
            else
            {
                for (var index = 0; index < hotUpdateAddresses.Length; index++)
                {
                    var address = hotUpdateAddresses[index];
                    var stageProgress = (index + 1f) / hotUpdateAddresses.Length;
                    Report(BootStage.LoadingHotUpdate, index / (float)hotUpdateAddresses.Length,
                        HotUpdateBase + HotUpdateWeight * stageProgress, $"加载热更 dll（{index + 1}/{hotUpdateAddresses.Length}）");

                    AsyncOperationHandle<TextAsset> dllHandle = default;
                    string failure = null;
                    try
                    {
                        dllHandle = Addressables.LoadAssetAsync<TextAsset>(address);
                    }
                    catch (Exception exception)
                    {
                        failure = exception.Message;
                    }

                    if (failure == null && dllHandle.IsValid())
                    {
                        while (!dllHandle.IsDone)
                            yield return null;

                        if (dllHandle.Status == AsyncOperationStatus.Succeeded && dllHandle.Result != null)
                        {
                            if (HotUpdateAssemblies.TryLoad(dllHandle.Result.name, dllHandle.Result.bytes, out var assemblyName, out var loadError))
                            {
                                result.HotUpdateAssemblyCount++;
                                Debug.Log($"[Boot] 热更程序集已加载：{assemblyName}（{dllHandle.Result.bytes.Length / 1024} KB）");
                            }
                            else
                            {
                                failure = loadError;
                            }
                        }
                        else
                        {
                            failure = DescribeError(dllHandle.OperationException);
                        }

                        Release(dllHandle);
                    }

                    if (failure != null)
                        AddWarning(result, $"热更 dll 加载失败（{address}）：{failure}");
                }

                if (result.HotUpdateAssemblyCount > 0)
                {
                    result.HotUpdateLoaded = true;
                    if (!string.IsNullOrEmpty(options.hotUpdateEntryType))
                    {
                        if (HotUpdateAssemblies.TryInvokeEntry(
                                options.hotUpdateEntryType, options.hotUpdateEntryMethod,
                                out var entryResult, out var entryError))
                        {
                            result.HotUpdateEntryInvoked = true;
                            result.HotUpdateEntryResult = entryResult;
                            Debug.Log($"[Boot] 热更入口已执行：{options.hotUpdateEntryType}.{options.hotUpdateEntryMethod} -> {entryResult}");
                        }
                        else
                        {
                            AddWarning(result, "热更入口调用失败：" + entryError);
                        }
                    }
                }
                else
                {
                    AddWarning(result, "没有加载到任何热更程序集。");
                }

                Report(BootStage.LoadingHotUpdate, 1f, 1f,
                    result.HotUpdateEntryInvoked ? "热更业务已启动" : "热更 dll 已加载");
            }
        }

        /// <summary>读取 StreamingAssets 里的 AOT 补充元数据清单，逐个 LoadMetadataForAOTAssembly。</summary>
        private static IEnumerator LoadAotMetadata(BootOptions options, BootResult result)
        {
            var folderName = string.IsNullOrEmpty(options.aotMetadataFolder)
                ? AotMetadataLoader.DefaultFolderName
                : options.aotMetadataFolder;
            var targetFolder = AotMetadataLoader.ResolveBuildTargetFolder();
            if (string.IsNullOrEmpty(targetFolder))
            {
                Report(BootStage.LoadingAotMetadata, 1f, AotBase + AotWeight, "当前平台无 AOT 补充元数据（跳过）");
                Debug.Log("[Boot] 当前平台没有对应的 AOT 元数据目录，跳过。");
                yield break;
            }

            Report(BootStage.LoadingAotMetadata, 0f, AotBase, $"读取 AOT 元数据清单（{targetFolder}）");
            string manifestText = null;
            string error = null;
            yield return AotMetadataLoader.ReadText(
                AotMetadataLoader.GetManifestUrl(folderName, targetFolder),
                text => manifestText = text,
                e => error = e);

            if (error != null)
            {
                Report(BootStage.LoadingAotMetadata, 1f, AotBase + AotWeight, "没有 AOT 补充元数据（跳过）");
                Debug.Log($"[Boot] 没有 AOT 补充元数据清单（StreamingAssets/{folderName}/{targetFolder}），跳过。原因：{error}");
                yield break;
            }

            AotMetadataManifest manifest = null;
            try
            {
                manifest = JsonUtility.FromJson<AotMetadataManifest>(manifestText);
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }

            if (manifest == null || manifest.files == null || manifest.files.Length == 0)
            {
                Report(BootStage.LoadingAotMetadata, 1f, AotBase + AotWeight, "AOT 清单为空（跳过）");
                Debug.Log("[Boot] AOT 元数据清单为空或解析失败，跳过。" + (error ?? string.Empty));
                yield break;
            }

            for (var index = 0; index < manifest.files.Length; index++)
            {
                var fileName = manifest.files[index];
                var stageProgress = (index + 1f) / manifest.files.Length;
                Report(BootStage.LoadingAotMetadata, index / (float)manifest.files.Length,
                    AotBase + AotWeight * stageProgress, $"加载 AOT 补充元数据（{index + 1}/{manifest.files.Length}）");

                byte[] dllBytes = null;
                error = null;
                yield return AotMetadataLoader.ReadBytes(
                    AotMetadataLoader.GetDllUrl(folderName, targetFolder, fileName),
                    data => dllBytes = data,
                    e => error = e);

                if (error != null || dllBytes == null || dllBytes.Length == 0)
                {
                    AddWarning(result, $"AOT 补充元数据读取失败（{fileName}）：{error ?? "空文件"}");
                    continue;
                }

                try
                {
                    var code = RuntimeApi.LoadMetadataForAOTAssembly(dllBytes, HomologousImageMode.SuperSet);
                    if (code == LoadImageErrorCode.OK)
                        result.AotMetadataCount++;
                    else
                        AddWarning(result, $"AOT 补充元数据加载失败（{fileName}）：{code}");
                }
                catch (Exception exception)
                {
                    AddWarning(result, $"AOT 补充元数据加载失败（{fileName}）：{exception.Message}");
                }
            }

            Report(BootStage.LoadingAotMetadata, 1f, AotBase + AotWeight,
                result.AotMetadataCount > 0 ? $"AOT 元数据就绪（{result.AotMetadataCount} 个）" : "AOT 元数据为空");
            if (result.AotMetadataCount > 0)
                Debug.Log($"[Boot] AOT 补充元数据已加载 {result.AotMetadataCount}/{manifest.files.Length} 个（StreamingAssets/{folderName}/{targetFolder}）。");
        }


        /// <summary>检查并更新远端 catalog（不下载资源；早退只结束本阶段）。</summary>
        private static IEnumerator CheckAndUpdateCatalog(BootOptions options, BootResult result)
        {
            // 6) 手动检查远端 catalog 是否有更新。
            var checkAttempts = Math.Max(1, options.catalogUpdateMaxAttempts);
            var catalogsToUpdate = new List<string>();
            var checkSucceeded = false;
            for (var attempt = 1; attempt <= checkAttempts; attempt++)
            {
                Report(BootStage.CheckingCatalogUpdates, 0f, CheckBase, $"检查远端 catalog（第 {attempt}/{checkAttempts} 次）");

                AsyncOperationHandle<List<string>> checkHandle = default;
                string failure = null;
                try
                {
                    checkHandle = Addressables.CheckForCatalogUpdates(false);
                }
                catch (Exception exception)
                {
                    failure = exception.Message;
                }

                if (failure == null)
                {
                    yield return Wait(checkHandle, BootStage.CheckingCatalogUpdates, CheckBase, CheckWeight, "检查远端 catalog");
                    if (checkHandle.Status == AsyncOperationStatus.Succeeded)
                    {
                        if (checkHandle.Result != null)
                            catalogsToUpdate.AddRange(checkHandle.Result);
                        checkSucceeded = true;
                    }
                    else
                    {
                        failure = DescribeError(checkHandle.OperationException);
                    }
                    Release(checkHandle);
                }

                if (checkSucceeded)
                    break;

                AddWarning(result, $"检查远端 catalog 失败（第 {attempt}/{checkAttempts} 次）：{failure}");
                if (attempt < checkAttempts)
                    yield return RetryWait(options);
            }

            if (!checkSucceeded)
            {
                result.CatalogCheckFailed = true;
                result.MustDownloadSkipped = true;
                AddWarning(result, "远端 catalog 检查失败，已沿用本地 catalog 继续启动，并跳过 mustDownload 下载。");
                yield break;
            }

            // 7) 有更新时更新 catalog（原地替换 locator；之后的 label location 才来自新 catalog）。
            if (catalogsToUpdate.Count > 0)
            {
                var updateAttempts = Math.Max(1, options.catalogUpdateMaxAttempts);
                var updateSucceeded = false;
                for (var attempt = 1; attempt <= updateAttempts; attempt++)
                {
                    Report(BootStage.UpdatingCatalogs, 0f, UpdateBase, $"更新远端 catalog（第 {attempt}/{updateAttempts} 次）");

                    AsyncOperationHandle<List<IResourceLocator>> updateHandle = default;
                    string failure = null;
                    try
                    {
                        updateHandle = Addressables.UpdateCatalogs(catalogsToUpdate, false);
                    }
                    catch (Exception exception)
                    {
                        failure = exception.Message;
                    }

                    if (failure == null)
                    {
                        yield return Wait(updateHandle, BootStage.UpdatingCatalogs, UpdateBase, UpdateWeight, "更新远端 catalog");
                        if (updateHandle.Status == AsyncOperationStatus.Succeeded)
                            updateSucceeded = true;
                        else
                            failure = DescribeError(updateHandle.OperationException);
                        Release(updateHandle);
                    }

                    if (updateSucceeded)
                        break;

                    AddWarning(result, $"更新远端 catalog 失败（第 {attempt}/{updateAttempts} 次）：{failure}");
                    if (attempt < updateAttempts)
                        yield return RetryWait(options);
                }

                if (!updateSucceeded)
                {
                    // 远端 bundle 按固定文件名原地覆盖，旧 catalog 里的 CRC/Hash 与新文件不一致，
                    // 继续下载只会得到 CRC mismatch，所以这里直接跳过下载。
                    result.CatalogUpdateFailed = true;
                    result.MustDownloadSkipped = true;
                    AddWarning(result, "远端 catalog 更新失败，已沿用本地 catalog 继续启动，并跳过 mustDownload 下载（避免用旧 catalog 下载不一致的 bundle）。");
                    yield break;
                }

                result.CatalogUpdated = true;
                Debug.Log($"[Boot] 远端 catalog 已更新（{catalogsToUpdate.Count} 个 catalog）。");
            }
            else
            {
                Report(BootStage.UpdatingCatalogs, 1f, UpdateBase + UpdateWeight, "远端 catalog 无更新");
                Debug.Log("[Boot] 远端 catalog 无更新。");
            }

        }

        /// <summary>按 mustDownload 标签下载（catalog 同步失败的场景直接跳过，避免用旧 catalog 下载不一致的包）。</summary>
        /// <summary>
        /// 首启导入：此时 bundle 地址已被改写成 StreamingAssets URL，DownloadDependencies 会走
        /// UnityWebRequest + CachedAssetBundle，把包从包内读取并写入引擎缓存。成功后写完成标记。
        /// </summary>
        private static IEnumerator ImportSeedResources(SeedInstallResult seed, BootOptions options, BootResult result)
        {
            Report(BootStage.ImportingSeedResources, 0f, ImportSeedBase, "导入首包资源到缓存");

            AsyncOperationHandle<IList<IResourceLocation>> locationsHandle = default;
            try
            {
                locationsHandle = Addressables.LoadResourceLocationsAsync(AddressableLabels.MustDownload, typeof(object));
            }
            catch (Exception exception)
            {
                AddWarning(result, "查询首包资源失败，改用远端下载：" + exception.Message);
                yield break;
            }

            yield return Wait(locationsHandle, BootStage.ImportingSeedResources, ImportSeedBase, 0f, "查询首包资源");
            if (locationsHandle.Status != AsyncOperationStatus.Succeeded)
            {
                AddWarning(result, "查询首包资源失败，改用远端下载：" + DescribeError(locationsHandle.OperationException));
                Release(locationsHandle);
                yield break;
            }

            var locations = locationsHandle.Result;
            if (locations == null || locations.Count == 0)
            {
                Debug.Log("[Boot] 没有 mustDownload 资源，跳过首包导入。");
                Release(locationsHandle);
                SeedInstaller.MarkImported(seed);
                Report(BootStage.ImportingSeedResources, 1f, ImportSeedBase + ImportSeedWeight, "首包导入完成");
                yield break;
            }

            var attempts = Math.Max(1, options.mustDownloadMaxAttempts);
            var succeeded = false;
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                AsyncOperationHandle downloadHandle = default;
                string failure = null;
                try
                {
                    downloadHandle = Addressables.DownloadDependenciesAsync(locations, false);
                }
                catch (Exception exception)
                {
                    failure = exception.Message;
                }

                if (failure == null)
                {
                    while (!downloadHandle.IsDone)
                    {
                        var percent = downloadHandle.PercentComplete;
                        Report(BootStage.ImportingSeedResources, percent,
                            ImportSeedBase + ImportSeedWeight * percent,
                            $"导入首包资源到缓存（第 {attempt}/{attempts} 次，{percent * 100f:F0}%）");
                        yield return null;
                    }

                    if (downloadHandle.Status == AsyncOperationStatus.Succeeded)
                        succeeded = true;
                    else
                        failure = DescribeError(downloadHandle.OperationException);
                    Release(downloadHandle);
                }

                if (succeeded)
                    break;

                AddWarning(result, $"首包资源导入缓存失败（第 {attempt}/{attempts} 次）：{failure}");
                if (attempt < attempts)
                    yield return RetryWait(options);
            }

            Release(locationsHandle);

            Report(BootStage.ImportingSeedResources, 1f, ImportSeedBase + ImportSeedWeight,
                succeeded ? "首包资源导入缓存完成" : "首包导入失败（回退远端）");
            if (succeeded)
            {
                SeedInstaller.MarkImported(seed);
                result.SeedInstalled = true;
                result.SeedBundleCount = seed.BundleCount;
                Debug.Log($"[Boot] 首包资源已从 StreamingAssets 导入缓存：{seed.BundleCount} 个 bundle。");
            }
            else
            {
                result.SeedBundleCount = 0;
                AddWarning(result, "首包资源导入缓存失败，本次改用远端下载。");
            }
        }

        private static IEnumerator DownloadMustDownload(BootOptions options, BootResult result)
        {
            if (result.CatalogCheckFailed || result.CatalogUpdateFailed)
            {
                AddWarning(result, "catalog 未同步成功，跳过 mustDownload 下载。");
                yield break;
            }

            // 8) 只下载 mustDownload 标签的资源组。
            Report(BootStage.DownloadingMustDownload, 0f, DownloadBase, "查询 mustDownload 资源");
            AsyncOperationHandle<IList<IResourceLocation>> locationsHandle = default;
            try
            {
                locationsHandle = Addressables.LoadResourceLocationsAsync(AddressableLabels.MustDownload, typeof(object));
            }
            catch (Exception exception)
            {
                result.MustDownloadFailed = true;
                AddWarning(result, "查询 mustDownload 资源失败：" + exception.Message);
                yield break;
            }

            yield return Wait(locationsHandle, BootStage.DownloadingMustDownload, DownloadBase, 0f, "查询 mustDownload 资源");
            if (locationsHandle.Status != AsyncOperationStatus.Succeeded)
            {
                result.MustDownloadFailed = true;
                AddWarning(result, "查询 mustDownload 资源失败：" + DescribeError(locationsHandle.OperationException));
                Release(locationsHandle);
                yield break;
            }

            var locations = locationsHandle.Result;
            if (locations == null || locations.Count == 0)
            {
                result.MustDownloadSkipped = true;
                Debug.Log("[Boot] 没有 mustDownload 资源，跳过下载。");
                Release(locationsHandle);
                yield break;
            }

            var sizeKnown = false;
            var downloadSize = 0L;
            AsyncOperationHandle<long> sizeHandle = default;
            try
            {
                sizeHandle = Addressables.GetDownloadSizeAsync(locations);
            }
            catch (Exception exception)
            {
                AddWarning(result, "统计 mustDownload 下载大小失败：" + exception.Message);
            }

            if (sizeHandle.IsValid())
            {
                yield return Wait(sizeHandle, BootStage.DownloadingMustDownload, DownloadBase, 0f, "统计 mustDownload 下载大小");
                if (sizeHandle.Status == AsyncOperationStatus.Succeeded)
                {
                    downloadSize = sizeHandle.Result;
                    sizeKnown = true;
                }
                else
                {
                    AddWarning(result, "统计 mustDownload 下载大小失败：" + DescribeError(sizeHandle.OperationException));
                }
                Release(sizeHandle);
            }

            result.DownloadSizeBytes = downloadSize;
            if (sizeKnown && downloadSize <= 0)
            {
                result.MustDownloadSkipped = true;
                Debug.Log("[Boot] mustDownload 资源已全部命中缓存，无需下载。");
                Release(locationsHandle);
                yield break;
            }

            var downloadAttempts = Math.Max(1, options.mustDownloadMaxAttempts);
            var downloadSucceeded = false;
            for (var attempt = 1; attempt <= downloadAttempts; attempt++)
            {
                AsyncOperationHandle downloadHandle = default;
                string failure = null;
                try
                {
                    downloadHandle = Addressables.DownloadDependenciesAsync(locations, false);
                }
                catch (Exception exception)
                {
                    failure = exception.Message;
                }

                if (failure == null)
                {
                    while (!downloadHandle.IsDone)
                    {
                        var status = downloadHandle.GetDownloadStatus();
                        result.DownloadedBytes = status.DownloadedBytes;
                        Report(BootStage.DownloadingMustDownload, status.Percent,
                            DownloadBase + DownloadWeight * status.Percent,
                            $"下载 mustDownload 资源（第 {attempt}/{downloadAttempts} 次，{FormatBytes(status.DownloadedBytes)}/{FormatBytes(status.TotalBytes)}）");
                        yield return null;
                    }

                    if (downloadHandle.Status == AsyncOperationStatus.Succeeded)
                        downloadSucceeded = true;
                    else
                        failure = DescribeError(downloadHandle.OperationException);
                    Release(downloadHandle);
                }

                if (downloadSucceeded)
                    break;

                AddWarning(result, $"下载 mustDownload 资源失败（第 {attempt}/{downloadAttempts} 次）：{failure}");
                if (attempt < downloadAttempts)
                {
                    Report(BootStage.DownloadingMustDownload, 0f, DownloadBase, "等待重试 mustDownload 下载");
                    yield return RetryWait(options);
                }
            }

            Release(locationsHandle);

            if (downloadSucceeded)
            {
                Report(BootStage.DownloadingMustDownload, 1f, 1f, "mustDownload 资源下载完成");
                Debug.Log($"[Boot] mustDownload 资源下载完成，共 {FormatBytes(result.DownloadedBytes)}。");
            }
            else
            {
                result.MustDownloadFailed = true;
                AddWarning(result, "mustDownload 下载失败，已跳过并继续启动；可由后续 Loading UI/重试入口决定是否重新下载。");
            }
        }

        private static void InstallAddressTransform(Func<string, string> seedTransform, Func<string, string> remoteTransform)
        {
            var combined = CombineIdTransforms(seedTransform, remoteTransform);

            // 没有任何改写时也要显式清空：首启导入完成后要从"种子映射"切回纯远端。
            Addressables.InternalIdTransformFunc = combined == null
                ? null
                : (Func<IResourceLocation, string>)(location => combined(location != null ? location.InternalId : null));
        }

        private static Func<string, string> CombineIdTransforms(params Func<string, string>[] transforms)
        {
            var active = transforms.Where(transform => transform != null).ToArray();
            if (active.Length == 0)
                return null;

            return internalId =>
            {
                foreach (var transform in active)
                    internalId = transform(internalId);
                return internalId;
            };
        }

        private static IEnumerator Wait(AsyncOperationHandle handle, BootStage stage, float baseProgress, float weight, string message)
        {
            while (!handle.IsDone)
            {
                var percent = Mathf.Clamp01(handle.PercentComplete);
                Report(stage, percent, baseProgress + weight * percent, message);
                yield return null;
            }

            Report(stage, 1f, baseProgress + weight, message);
        }

        private static IEnumerator RetryWait(BootOptions options)
        {
            if (options.retryDelaySeconds > 0f)
                yield return new WaitForSecondsRealtime(options.retryDelaySeconds);
        }

        private static void Release(AsyncOperationHandle handle)
        {
            if (handle.IsValid())
                Addressables.Release(handle);
        }

        private static void Report(BootStage stage, float stageProgress, float overallProgress, string message)
        {
            Stage = stage;
            CurrentProgress = new BootProgress
            {
                Stage = stage,
                StageProgress = Mathf.Clamp01(stageProgress),
                OverallProgress = Mathf.Clamp01(overallProgress),
                Message = message,
            };

            var handler = ProgressChanged;
            if (handler == null)
                return;

            try
            {
                handler(CurrentProgress);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static void InvokeCompleted(BootResult result)
        {
            var handler = Completed;
            if (handler == null)
                return;

            try
            {
                handler(result);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static void AddWarning(BootResult result, string message)
        {
            result.Warnings.Add(message);
            Debug.LogWarning("[Boot] " + message);
        }

        private static string DescribeError(Exception exception)
        {
            return exception != null ? exception.Message : "未知错误";
        }

        private static string FormatBytes(long bytes)
        {
            return (bytes / 1024f / 1024f).ToString("F2") + " MB";
        }
    }
}
