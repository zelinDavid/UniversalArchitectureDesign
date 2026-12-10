using System;
using System.Collections;
using System.Collections.Generic;
using Game.AOT.Addressable;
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
        InitializingAddressables = 1,
        CheckingCatalogUpdates = 2,
        UpdatingCatalogs = 3,
        DownloadingMustDownload = 4,
        Completed = 5,
    }

    /// <summary>启动流程参数，由入口组件（BootEntry）在 Inspector 上配置。</summary>
    public sealed class BootOptions
    {
        public int catalogUpdateMaxAttempts = 3;
        public int mustDownloadMaxAttempts = 3;
        public float retryDelaySeconds = 2f;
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
        private const float InitializeWeight = 0.15f;
        private const float CheckWeight = 0.10f;
        private const float UpdateWeight = 0.25f;
        private const float DownloadWeight = 0.50f;

        private const float CheckBase = InitializeWeight;
        private const float UpdateBase = CheckBase + CheckWeight;
        private const float DownloadBase = UpdateBase + UpdateWeight;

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

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            ProgressChanged = null;
            Completed = null;
            Stage = BootStage.None;
            CurrentProgress = default;
            LastResult = null;
            IsRunning = false;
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
                      $"下载 {FormatBytes(result.DownloadedBytes)}，降级={result.HasWarning}");
            InvokeCompleted(result);
        }

        private static IEnumerator RunSteps(BootOptions options, BootResult result)
        {
            // 1) 初始化 Addressables：只读本地 catalog/缓存，不联网。
            Report(BootStage.InitializingAddressables, 0f, 0f, "初始化 Addressables");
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

            yield return Wait(initHandle, BootStage.InitializingAddressables, 0f, InitializeWeight, "初始化 Addressables");
            var initSucceeded = initHandle.Status == AsyncOperationStatus.Succeeded;
            var initError = initHandle.OperationException;
            Release(initHandle);
            if (!initSucceeded)
            {
                result.Error = "Addressables 初始化失败：" + DescribeError(initError);
                yield break;
            }

#if UNITY_EDITOR && !BOOT_REMOTE_UPDATE_IN_EDITOR
            // Editor 默认不联网：Remote.LoadPath 是 Profile 占位地址，需要联调远端流程时在
            // Player Settings → Scripting Define Symbols 添加 BOOT_REMOTE_UPDATE_IN_EDITOR 后重新编译。
            result.SkippedRemoteInEditor = true;
            Debug.Log("[Boot] Editor 模式默认跳过远端 catalog 检查与 mustDownload 下载。" +
                      "需要联调远端流程时，在 Player Settings 的 Scripting Define Symbols 添加 BOOT_REMOTE_UPDATE_IN_EDITOR。");
            yield break;
#endif

            // 2) 手动检查远端 catalog 是否有更新。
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

            // 3) 有更新时更新 catalog（原地替换 locator；之后的 label location 才来自新 catalog）。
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

            // 4) 只下载 mustDownload 标签的资源组。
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
