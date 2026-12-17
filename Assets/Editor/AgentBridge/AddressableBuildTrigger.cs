using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Game.AOT.Boot;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build.DataBuilders;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Scripting;
using UniversalArchitectureDesign.Editor.AddressableAutoBuild;

namespace UniversalArchitectureDesign.AgentBridge
{
    /// <summary>
    /// 临时桥接脚本（可随时删除）。两种任务，靠 Library/AgentBridge/request.json 触发：
    ///   {"task":"sync-groups-and-build"}   同步 Group + 构建 Addressables
    ///   {"task":"play-download-verify"}    进入 Play 跑一次启动流程，核对 catalog/AB 资源是否落在沙盒目录
    /// 没有请求文件时完全静默。
    /// </summary>
    [InitializeOnLoad]
    public static class AddressableBuildTrigger
    {
        private const string BridgeDirectory = "Library/AgentBridge";
        private const string RequestPath = BridgeDirectory + "/request.json";
        private const string StatePath = BridgeDirectory + "/state.json";
        private const string ResultPath = BridgeDirectory + "/result.json";
        private const string RefreshFlagPath = BridgeDirectory + "/refresh.flag";
        private const string VerifyObjectName = "[AgentPlayVerify]";
        private const double CheckIntervalSeconds = 2.0;

        /// <summary>
        /// 桥接版本闸门：请求里的 bridgeVersion 必须与当前已编译的脚本一致，否则拒绝执行并保留请求。
        /// 避免"我改了桥接代码但 Unity 还没重编译，就先把请求消费掉"这类问题。
        /// </summary>
        private const string BridgeVersion = "2026-12-17-mcp2";

        private static double nextCheckTime;
        private static string lastRejectedVersion;

        static AddressableBuildTrigger()
        {
            EditorApplication.update += Tick;
        }

        /// <summary>Play 模式启动时最先执行：在 Addressables 初始化前装好远端地址重写。</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void OnPlayModeInit()
        {
            if (File.Exists(StatePath))
                AgentPlayVerifyBehaviour.InstallAddressRewrite();
        }

        private static void Tick()
        {
            if (EditorApplication.timeSinceStartup < nextCheckTime)
                return;
            nextCheckTime = EditorApplication.timeSinceStartup + CheckIntervalSeconds;

            if (File.Exists(RefreshFlagPath))
            {
                TryRefreshUnity();
                return;
            }

            // 刷新/编译期间不要消费请求：此时跑的仍是旧程序集，可能用旧代码处理新请求。
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;

            if (File.Exists(RequestPath))
            {
                HandleRequest();
                return;
            }

            if (File.Exists(StatePath))
                PlayVerifyTick();
        }

        /// <summary>
        /// 自刷新：收到 refresh.flag 时让 Unity 自己重新导入/编译（无需用户聚焦窗口）。
        /// 编译会触发域重载，重载后新代码会接手处理保留的请求。
        /// </summary>
        private static void TryRefreshUnity()
        {
            try
            {
                File.Delete(RefreshFlagPath);
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    Debug.LogWarning("[AgentBridge] 处于 Play 模式，暂不刷新；退出 Play 后会再次检查请求。");
                    return;
                }

                Debug.Log("[AgentBridge] 检测到刷新标记：请求 Unity 重新导入并编译脚本。");
                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                if (!EditorApplication.isCompiling && !EditorApplication.isUpdating)
                    UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static void HandleRequest()
        {
            var request = SafeRead(RequestPath);
            var requestedVersion = ReadField(request, "bridgeVersion");
            if (!string.Equals(requestedVersion, BridgeVersion, StringComparison.Ordinal))
            {
                if (!string.Equals(lastRejectedVersion, requestedVersion, StringComparison.Ordinal))
                {
                    lastRejectedVersion = requestedVersion;
                    Debug.LogWarning(
                    $"[AgentBridge] 请求的 bridgeVersion={requestedVersion}，当前已编译版本={BridgeVersion}；" +
                        "说明桥接代码尚未重编译，本次不执行（请求已保留）。");
                }
                return;
            }

            var task = ReadField(request, "task");
            switch (task)
            {
                case "play-download-verify":
                    StartPlayVerify();
                    break;
                case "configure-hybridclr":
                    RunConfigureHybridClr();
                    break;
                case "aot-setup":
                    RunAotSetup();
                    break;
                case "mcp-autostart":
                    RunMcpAutoStart();
                    break;
                default:
                    RunBuild(string.Equals(ReadField(request, "thenPlayVerify"), "true", StringComparison.OrdinalIgnoreCase));
                    break;
            }
        }

        // ---------------- 构建任务 ----------------

        /// <summary>
        /// 打开 MCP for Unity 的 HTTP 自动启动开关并触发一次域重载：
        /// 重载后 HttpAutoStartHandler 会自动拉起本地 MCP 服务并连接 Unity 桥。
        /// </summary>
        private static void RunMcpAutoStart()
        {
            try
            {
                EditorPrefs.SetBool("MCPForUnity.UseHttpTransport", true);
                EditorPrefs.SetBool("MCPForUnity.AutoStartOnLoad", true);
                EditorPrefs.SetString("MCPForUnity.HttpUrl", "http://127.0.0.1:8080");
                Debug.Log("[AgentBridge] 已开启 MCP for Unity 自动启动（UseHttpTransport=true，AutoStartOnLoad=true，HttpUrl=http://127.0.0.1:8080），即将触发域重载。");
                WriteResult("{\n  \"task\": \"mcp-autostart\",\n  \"succeeded\": true,\n  \"httpUrl\": \"http://127.0.0.1:8080\"\n}\n");
                File.Delete(RequestPath);
                EditorUtility.RequestScriptReload();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                WriteResult("{\n  \"task\": \"mcp-autostart\",\n  \"succeeded\": false,\n  \"error\": " + Quote(exception.Message) + "\n}\n");
                File.Delete(RequestPath);
            }
        }

        private static void RunBuild(bool thenPlayVerify)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogWarning("[AgentBridge] 编辑器处于 Play 模式，本次不执行构建；退出 Play 后重新刷新即可。");
                return;
            }

            Debug.Log("[AgentBridge] 检测到构建请求：同步 Group + 构建 Addressables（Android）。");
            var json = new StringBuilder();
            var buildSucceeded = false;
            try
            {
                var config = AddressableAutoBuildConfig.LoadDefault();
                var result = AddressableBuildService.Build(config);
                buildSucceeded = result.succeeded;
                var settings = AddressableAssetSettingsDefaultObject.Settings;

                json.Append("{\n");
                json.Append("  \"task\": \"sync-groups-and-build\",\n");
                json.Append("  \"playerVersion\": ").Append(Quote(settings != null ? settings.PlayerBuildVersion : string.Empty)).Append(",\n");
                json.Append("  \"succeeded\": ").Append(result.succeeded ? "true" : "false").Append(",\n");
                json.Append("  \"error\": ").Append(Quote(result.error)).Append(",\n");
                json.Append("  \"reportPath\": ").Append(Quote(result.reportPath)).Append(",\n");
                json.Append("  \"analyzeReportPath\": ").Append(Quote(result.analyzeReportPath)).Append(",\n");
                json.Append("  \"duplicateDependencyCount\": ").Append(result.duplicateDependencyCount).Append(",\n");
                json.Append("  \"seedManifestPath\": ").Append(Quote(result.seedManifestPath)).Append(",\n");
                json.Append("  \"stagedRemoteBundleCount\": ").Append(result.stagedRemoteBundleCount).Append(",\n");
                json.Append("  \"stagedRemoteCatalogFileCount\": ").Append(result.stagedRemoteCatalogFileCount).Append(",\n");
                json.Append("  \"stagedRemoteFileCount\": ").Append(result.stagedRemoteFileCount).Append(",\n");
                json.Append("  \"groups\": [");

                if (settings != null)
                {
                    var first = true;
                    foreach (var group in settings.groups)
                    {
                        if (group == null)
                            continue;

                        var bundled = group.GetSchema<BundledAssetGroupSchema>();
                        var managed = group.GetSchema<ManagedGroupSchema>();
                        var mustDownloadEntries = group.entries.Count(entry =>
                            entry.labels != null && entry.labels.Contains("mustDownload"));
                        var loadOnBootEntries = group.entries.Count(entry =>
                            entry.labels != null && entry.labels.Contains("loadOnBoot"));

                        json.Append(first ? "\n" : ",\n");
                        first = false;
                        json.Append("    {\"name\": ").Append(Quote(group.Name))
                            .Append(", \"managed\": ").Append(managed != null ? "true" : "false")
                            .Append(", \"entryCount\": ").Append(group.entries.Count)
                            .Append(", \"mustDownloadEntries\": ").Append(mustDownloadEntries)
                            .Append(", \"loadOnBootEntries\": ").Append(loadOnBootEntries)
                            .Append(", \"loadPath\": ").Append(Quote(bundled != null ? bundled.LoadPath.GetValue(settings) : string.Empty))
                            .Append("}");
                    }
                }

                json.Append("\n  ]\n}\n");
                Debug.Log($"[AgentBridge] 构建结束：succeeded={result.succeeded}，重复依赖={result.duplicateDependencyCount}，报告={result.reportPath}");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                json.Clear();
                json.Append("{\n  \"task\": \"sync-groups-and-build\",\n  \"succeeded\": false,\n  \"error\": ")
                    .Append(Quote(exception.ToString())).Append("\n}\n");
            }

            WriteResult(json.ToString());
            File.Delete(RequestPath);
            AssetDatabase.Refresh();
            Debug.Log("[AgentBridge] 构建请求处理完毕，结果写入 " + ResultPath);

            if (thenPlayVerify && buildSucceeded)
            {
                Debug.Log("[AgentBridge] 构建成功，继续执行运行验证。");
                StartPlayVerify();
            }
        }

        // ---------------- HybridCLR / AOT 任务 ----------------

        private static void RunConfigureHybridClr()
        {
            var json = new StringBuilder();
            try
            {
                ConfigureHybridClr();
                var settings = HybridCLR.SettingsUtil.HybridCLRSettings;
                json.Append("{\n  \"task\": \"configure-hybridclr\",\n  \"succeeded\": true,\n");
                json.Append("  \"enable\": ").Append(settings.enable ? "true" : "false").Append(",\n");
                json.Append("  \"hotUpdateAssemblies\": [")
                    .Append(string.Join(", ", (settings.hotUpdateAssemblies ?? Array.Empty<string>()).Select(Quote)))
                    .Append("],\n");
                json.Append("  \"hotUpdateAssemblyDefinitionCount\": ")
                    .Append(settings.hotUpdateAssemblyDefinitions == null ? 0 : settings.hotUpdateAssemblyDefinitions.Length)
                    .Append("\n}\n");
                Debug.Log("[AgentBridge] HybridCLR 设置已写入：hotUpdateAssemblies=" +
                          string.Join(",", settings.hotUpdateAssemblies ?? Array.Empty<string>()));
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                json.Clear();
                json.Append("{\n  \"task\": \"configure-hybridclr\",\n  \"succeeded\": false,\n  \"error\": ")
                    .Append(Quote(exception.ToString())).Append("\n}\n");
            }

            WriteResult(json.ToString());
            File.Delete(RequestPath);
            Debug.Log("[AgentBridge] 配置任务结束，结果写入 " + ResultPath);
        }

        /// <summary>把 Game.HotUpdate 写进 HybridCLR 的热更程序集列表（按名字，避免两个列表重复）。</summary>
        private static void ConfigureHybridClr()
        {
            var settings = HybridCLR.SettingsUtil.HybridCLRSettings;
            settings.enable = true;
            settings.useGlobalIl2cpp = false;
            settings.hotUpdateAssemblyDefinitions = null;
            settings.hotUpdateAssemblies = new[] {"Game.HotUpdate"};
            HybridCLR.Settings.HybridCLRSettings.Save();
        }

        /// <summary>
        /// AOT 真机闭环：
        /// 配置热更程序集列表 → 导出裁剪 AOT dll（scripts-only 临时构建）→ 生成 AOTGenericReferences/MethodBridge/Il2CppDef
        /// → 构建 Android IL2CPP 包 → 按真实裁剪 dll 重跑 AOTGenericReference → 构建 Addressables（AotMetadata 入组）。
        /// </summary>
        private static void RunAotSetup()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogWarning("[AgentBridge] 处于 Play 模式，忽略 aot-setup 请求。");
                return;
            }

            var target = EditorUserBuildSettings.activeBuildTarget;
            var stages = new List<string>();
            string error = null;
            BuildReport report = null;
            AddressableBuildExecutionResult addressablesResult = null;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                Debug.Log("[AgentBridge] aot-setup 1/6：配置 HybridCLR 热更程序集列表");
                ConfigureHybridClr();
                stages.Add("configure-hybridclr");

                Debug.Log("[AgentBridge] aot-setup 2/6：导出裁剪 AOT dll（scripts-only 临时构建，可能需要几分钟）");
                HybridCLR.Commands.StripAOTDllCommand.GenerateStripedAOTDlls(target);
                stages.Add("stripped-aot-dlls");

                Debug.Log("[AgentBridge] aot-setup 3/6：生成 AOTGenericReferences / MethodBridge / Il2CppDef");
                HybridCLR.Commands.AOTReferenceGeneratorCommand.GenerateAOTGenericReference(target);
                HybridCLR.Commands.MethodBridgeGeneratorCommand.GenerateMethodBridgeAndReversePInvokeWrapper(target);
                HybridCLR.Commands.Il2CppDefGeneratorCommand.GenerateIl2CppDef();
                stages.Add("generate");

                Debug.Log("[AgentBridge] aot-setup 4/6：构建 Android IL2CPP 包（会比较久，请勿关闭 Unity）");
                report = BuildAndroidPlayer(target);
                stages.Add("build-player");
                if (report == null || report.summary.result != BuildResult.Succeeded)
                {
                    error = "玩家构建失败：" + (report == null ? "无 BuildReport" : report.summary.result.ToString());
                }
                else
                {
                    Debug.Log("[AgentBridge] aot-setup 5/6：构建成功，按真实裁剪 dll 重跑 AOTGenericReference");
                    HybridCLR.Commands.AOTReferenceGeneratorCommand.GenerateAOTGenericReference(target);
                    stages.Add("generate-after-build");

                    Debug.Log("[AgentBridge] aot-setup 6/6：构建 Addressables（AotMetadata 会复制裁剪 dll 进组）");
                    var config = AddressableAutoBuildConfig.LoadDefault();
                    addressablesResult = AddressableBuildService.Build(config);
                    stages.Add("addressables");
                    if (addressablesResult == null || !addressablesResult.succeeded)
                        error = "Addressables 构建失败：" + (addressablesResult != null ? addressablesResult.error : "无结果");
                }
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                error = exception.ToString();
            }

            stopwatch.Stop();

            var sourceDirectory = HybridCLR.SettingsUtil.GetAssembliesPostIl2CppStripDir(target);
            var stagingDirectory = Path.Combine("Assets/Generated/AOTDll", target.ToString());
            var json = new StringBuilder();
            json.Append("{\n  \"task\": \"aot-setup\",\n");
            json.Append("  \"succeeded\": ").Append(string.IsNullOrEmpty(error) ? "true" : "false").Append(",\n");
            json.Append("  \"error\": ").Append(Quote(error)).Append(",\n");
            json.Append("  \"durationSeconds\": ").Append(stopwatch.Elapsed.TotalSeconds.ToString("F1")).Append(",\n");
            json.Append("  \"stages\": [").Append(string.Join(", ", stages.Select(Quote))).Append("],\n");
            json.Append("  \"buildResult\": ").Append(Quote(report == null ? string.Empty : report.summary.result.ToString())).Append(",\n");
            json.Append("  \"buildOutputPath\": ").Append(Quote(report == null ? string.Empty : report.summary.outputPath)).Append(",\n");
            json.Append("  \"buildTotalBytes\": ").Append(report == null ? 0L : (long)report.summary.totalSize).Append(",\n");
            json.Append("  \"aotSourceDirectory\": ").Append(Quote(sourceDirectory)).Append(",\n");
            json.Append("  \"aotSourceDllCount\": ").Append(CountFiles(sourceDirectory, "*.dll")).Append(",\n");
            json.Append("  \"aotStagingDirectory\": ").Append(Quote(stagingDirectory)).Append(",\n");
            json.Append("  \"aotStagingDllCount\": ").Append(CountFiles(stagingDirectory, "*.dll.bytes")).Append(",\n");
            if (addressablesResult == null)
            {
                json.Append("  \"addressables\": null\n");
            }
            else
            {
                json.Append("  \"addressables\": {\n");
                json.Append("    \"succeeded\": ").Append(addressablesResult.succeeded ? "true" : "false").Append(",\n");
                json.Append("    \"error\": ").Append(Quote(addressablesResult.error)).Append(",\n");
                json.Append("    \"reportPath\": ").Append(Quote(addressablesResult.reportPath)).Append(",\n");
                json.Append("    \"duplicateDependencyCount\": ").Append(addressablesResult.duplicateDependencyCount).Append(",\n");
                json.Append("    \"stagedRemoteBundleCount\": ").Append(addressablesResult.stagedRemoteBundleCount).Append(",\n");
                json.Append("    \"seedManifestPath\": ").Append(Quote(addressablesResult.seedManifestPath)).Append("\n");
                json.Append("  }\n");
            }
            json.Append("}\n");

            WriteResult(json.ToString());
            File.Delete(RequestPath);
            Debug.Log("[AgentBridge] aot-setup 结束，结果写入 " + ResultPath);
        }

        private static BuildReport BuildAndroidPlayer(BuildTarget target)
        {
            var scenes = EditorBuildSettings.scenes
                .Where(scene => scene.enabled)
                .Select(scene => scene.path)
                .ToArray();
            if (scenes.Length == 0)
                throw new InvalidOperationException("Build Settings 里没有启用的场景。");

            var outputDirectory = Path.Combine("Builds", target.ToString());
            Directory.CreateDirectory(outputDirectory);
            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = Path.Combine(outputDirectory, "UniversalArchitectureDesign.apk"),
                target = target,
                options = BuildOptions.None,
            };
            return BuildPipeline.BuildPlayer(options);
        }

        private static int CountFiles(string directory, string pattern)
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly).Length
                : 0;
        }

        // ---------------- Play 运行验证任务 ----------------

        private static void StartPlayVerify()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogWarning("[AgentBridge] 已经在 Play 模式，忽略 play-download-verify 请求。");
                return;
            }

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var packed = settings != null
                ? settings.DataBuilders.OfType<BuildScriptPackedPlayMode>().FirstOrDefault()
                : null;
            if (packed == null)
            {
                WriteResult("{\n  \"task\": \"play-download-verify\",\n  \"succeeded\": false,\n  \"error\": \"找不到 Use Existing Build (requires built groups) 数据构建器。\"\n}\n");
                File.Delete(RequestPath);
                return;
            }

            var previousIndex = settings.ActivePlayModeDataBuilderIndex;
            settings.ActivePlayModeDataBuilderIndex = settings.DataBuilders.IndexOf(packed);

            File.WriteAllText(
                StatePath,
                "{\n  \"startedAt\": " + Quote(DateTime.UtcNow.ToString("O")) +
                ",\n  \"previousPlayModeIndex\": " + previousIndex + "\n}\n");
            File.Delete(RequestPath);

            Debug.Log("[AgentBridge] 开始运行验证：切换 Play Mode 脚本为 Use Existing Build，进入 Play 并执行启动流程。");
            EditorApplication.EnterPlaymode();
        }

        private static void PlayVerifyTick()
        {
            if (!EditorApplication.isPlaying)
                return;

            if (GameObject.Find(VerifyObjectName) == null)
            {
                var go = new GameObject(VerifyObjectName);
                go.AddComponent<AgentPlayVerifyBehaviour>();
            }

            var result = AddressablesBootFlow.LastResult;
            var state = SafeRead(StatePath);
            var timedOut = false;
            if (result == null)
            {
                var startedAtText = ReadField(state, "startedAt");
                if (DateTime.TryParse(
                        startedAtText,
                        null,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var startedAt) &&
                    (DateTime.UtcNow - startedAt.ToUniversalTime()).TotalSeconds > 300d)
                {
                    timedOut = true;
                }
                else
                {
                    return;
                }
            }

            WritePlayVerifyResult(result, timedOut);
            RestorePlayModeIndex(state);
            File.Delete(StatePath);
            EditorApplication.ExitPlaymode();
            Debug.Log("[AgentBridge] 运行验证结束，结果写入 " + ResultPath);
        }

        private static void WritePlayVerifyResult(BootResult result, bool timedOut)
        {
            var json = new StringBuilder();
            json.Append("{\n  \"task\": \"play-download-verify\",\n");
            json.Append("  \"timedOut\": ").Append(timedOut ? "true" : "false").Append(",\n");
            json.Append("  \"persistentDataPath\": ").Append(Quote(Application.persistentDataPath)).Append(",\n");

            var cachePath = Caching.currentCacheForWriting.path;
            var files = Directory.Exists(cachePath)
                ? Directory.GetFiles(cachePath, "*", SearchOption.AllDirectories)
                : Array.Empty<string>();
            json.Append("  \"currentCachePath\": ").Append(Quote(cachePath)).Append(",\n");
            json.Append("  \"cacheFileCount\": ").Append(files.Length).Append(",\n");
            json.Append("  \"cacheFiles\": [")
                .Append(string.Join(", ", files.Select(file => Quote(Path.GetFileName(file) + " " + new FileInfo(file).Length + "B"))))
                .Append("],\n");

            var catalogCacheDirectory = Path.Combine(Application.persistentDataPath, "com.unity.addressables");
            var catalogFiles = Directory.Exists(catalogCacheDirectory)
                ? Directory.GetFiles(catalogCacheDirectory)
                : Array.Empty<string>();
            json.Append("  \"catalogCacheDirectory\": ").Append(Quote(catalogCacheDirectory)).Append(",\n");
            json.Append("  \"catalogCacheFiles\": [")
                .Append(string.Join(", ", catalogFiles.Select(file => Quote(Path.GetFileName(file) + " " + new FileInfo(file).Length + "B"))))
                .Append("],\n");

            if (result == null)
            {
                json.Append("  \"bootResult\": null\n");
            }
            else
            {
                json.Append("  \"bootResult\": {\n");
                json.Append("    \"succeeded\": ").Append(result.Succeeded ? "true" : "false").Append(",\n");
                json.Append("    \"skippedRemoteInEditor\": ").Append(result.SkippedRemoteInEditor ? "true" : "false").Append(",\n");
                json.Append("    \"catalogUpdated\": ").Append(result.CatalogUpdated ? "true" : "false").Append(",\n");
                json.Append("    \"catalogCheckFailed\": ").Append(result.CatalogCheckFailed ? "true" : "false").Append(",\n");
                json.Append("    \"catalogUpdateFailed\": ").Append(result.CatalogUpdateFailed ? "true" : "false").Append(",\n");
                json.Append("    \"mustDownloadSkipped\": ").Append(result.MustDownloadSkipped ? "true" : "false").Append(",\n");
                json.Append("    \"mustDownloadFailed\": ").Append(result.MustDownloadFailed ? "true" : "false").Append(",\n");
                json.Append("    \"localResourcesFailed\": ").Append(result.LocalResourcesFailed ? "true" : "false").Append(",\n");
                json.Append("    \"localResourceCount\": ").Append(result.LocalResourceCount).Append(",\n");
                json.Append("    \"aotMetadataCount\": ").Append(result.AotMetadataCount).Append(",\n");
                json.Append("    \"hotUpdateLoaded\": ").Append(result.HotUpdateLoaded ? "true" : "false").Append(",\n");
                json.Append("    \"hotUpdateAssemblyCount\": ").Append(result.HotUpdateAssemblyCount).Append(",\n");
                json.Append("    \"hotUpdateEntryInvoked\": ").Append(result.HotUpdateEntryInvoked ? "true" : "false").Append(",\n");
                json.Append("    \"hotUpdateEntryResult\": ").Append(Quote(result.HotUpdateEntryResult)).Append(",\n");
                json.Append("    \"seedInstalled\": ").Append(result.SeedInstalled ? "true" : "false").Append(",\n");
                json.Append("    \"seedBundleCount\": ").Append(result.SeedBundleCount).Append(",\n");
                json.Append("    \"seedError\": ").Append(Quote(result.SeedError)).Append(",\n");
                json.Append("    \"remoteAddressApplied\": ").Append(result.RemoteAddressApplied ? "true" : "false").Append(",\n");
                json.Append("    \"remoteAddress\": ").Append(Quote(result.RemoteAddress)).Append(",\n");
                json.Append("    \"remoteAddressError\": ").Append(Quote(result.RemoteAddressError)).Append(",\n");
                json.Append("    \"downloadSizeBytes\": ").Append(result.DownloadSizeBytes).Append(",\n");
                json.Append("    \"downloadedBytes\": ").Append(result.DownloadedBytes).Append(",\n");
                json.Append("    \"error\": ").Append(Quote(result.Error)).Append(",\n");
                json.Append("    \"warnings\": [").Append(string.Join(", ", result.Warnings.Select(Quote))).Append("]\n");
                json.Append("  }\n");
            }

            json.Append("}\n");
            WriteResult(json.ToString());
        }

        private static void RestorePlayModeIndex(string state)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                return;

            var previousIndexText = ReadField(state, "previousPlayModeIndex");
            if (int.TryParse(previousIndexText, out var previousIndex) &&
                previousIndex >= 0 &&
                previousIndex < settings.DataBuilders.Count)
            {
                settings.ActivePlayModeDataBuilderIndex = previousIndex;
            }
        }

        // ---------------- 工具 ----------------

        private static void WriteResult(string content)
        {
            Directory.CreateDirectory(BridgeDirectory);
            File.WriteAllText(ResultPath, content);
        }

        private static string SafeRead(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string ReadField(string json, string key)
        {
            if (string.IsNullOrEmpty(json))
                return string.Empty;

            var marker = "\"" + key + "\":";
            var index = json.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
                return string.Empty;

            index += marker.Length;
            while (index < json.Length && char.IsWhiteSpace(json[index]))
                index++;

            if (index < json.Length && json[index] == '"')
            {
                var builder = new StringBuilder();
                index++;
                while (index < json.Length)
                {
                    var c = json[index];
                    if (c == '\\' && index + 1 < json.Length)
                    {
                        builder.Append(json[index + 1]);
                        index += 2;
                        continue;
                    }
                    if (c == '"')
                        break;
                    builder.Append(c);
                    index++;
                }
                return builder.ToString();
            }

            var start = index;
            while (index < json.Length &&
                   (char.IsLetterOrDigit(json[index]) || json[index] == '-' || json[index] == '.'))
                index++;
            return json.Substring(start, index - start);
        }

        private static string Quote(string value)
        {
            if (value == null)
                return "null";
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
    }

    /// <summary>
    /// Play 验证用的运行时组件（Editor 程序集，仅 Editor 内有效）：
    /// 把构建时未解析的远端占位地址重写到本地 HTTP 服务，然后跑一次启动流程。
    /// </summary>
    [Preserve]
    public sealed class AgentPlayVerifyBehaviour : MonoBehaviour
    {
        private const string HostToken = ":HostingServicePort";
        private const string TestBase = "http://127.0.0.1:8090";

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);
            InstallAddressRewrite();
        }

        private IEnumerator Start()
        {
            yield return AddressablesBootFlow.Run(new BootOptions());
        }

        internal static void InstallAddressRewrite()
        {
            Addressables.InternalIdTransformFunc = RewriteHost;
        }

        private static string RewriteHost(UnityEngine.ResourceManagement.ResourceLocations.IResourceLocation location)
        {
            var internalId = location != null ? location.InternalId : null;
            if (string.IsNullOrEmpty(internalId))
                return internalId;

            var index = internalId.IndexOf(HostToken, StringComparison.Ordinal);
            if (index < 0 || !internalId.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return internalId;

            return TestBase + internalId.Substring(index + HostToken.Length);
        }
    }
}
