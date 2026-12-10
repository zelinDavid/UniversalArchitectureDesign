using System.Collections;
using UnityEngine;
using UnityEngine.Scripting;

namespace Game.AOT.Boot
{
    /// <summary>
    /// 入口场景（Launch）上的启动组件：初始化 Addressables，手动检查/更新远端 catalog，
    /// 并只下载 mustDownload 标签的资源组。后续阶段（AOT 补充元数据、热更 dll、Start.scene）在此继续扩展。
    /// <para>
    /// Addressables Settings 需保持 Disable Catalog Update On Startup = true（由 AutoBuild 工具保证），
    /// 远端 catalog 的检查与更新完全由本组件显式驱动。
    /// </para>
    /// </summary>
    [Preserve]
    public sealed class BootEntry : MonoBehaviour
    {
        private const string LogPrefix = "[Boot] ";

        [Header("Addressables 远端更新")]
        [Tooltip("远端 catalog 检查/更新的最大尝试次数。")]
        [Min(1)]
        public int catalogUpdateMaxAttempts = 3;

        [Tooltip("mustDownload 资源下载的最大尝试次数。")]
        [Min(1)]
        public int mustDownloadMaxAttempts = 3;

        [Tooltip("每次失败重试前的等待秒数（Realtime，不受 timeScale 影响）。")]
        [Min(0f)]
        public float retryDelaySeconds = 2f;

        [Header("进度日志")]
        [Tooltip("整体进度每推进该比例打一条日志（最小 1%）。")]
        [Range(0.01f, 1f)]
        public float progressLogStep = 0.1f;

        private bool started;
        private BootStage lastLoggedStage = BootStage.None;
        private float nextLogProgress;

        private void Awake()
        {
            // 后续加载 Start.scene / 业务场景时保持存活。
            DontDestroyOnLoad(gameObject);
        }

        private void Start()
        {
            if (started)
                return;
            started = true;

            AddressablesBootFlow.ProgressChanged += OnProgressChanged;
            AddressablesBootFlow.Completed += OnCompleted;

            var options = new BootOptions
            {
                catalogUpdateMaxAttempts = Mathf.Max(1, catalogUpdateMaxAttempts),
                mustDownloadMaxAttempts = Mathf.Max(1, mustDownloadMaxAttempts),
                retryDelaySeconds = Mathf.Max(0f, retryDelaySeconds),
            };
            StartCoroutine(AddressablesBootFlow.Run(options));
        }

        private void OnDestroy()
        {
            AddressablesBootFlow.ProgressChanged -= OnProgressChanged;
            AddressablesBootFlow.Completed -= OnCompleted;
        }

        private void OnProgressChanged(BootProgress progress)
        {
            if (progress.Stage != lastLoggedStage || progress.OverallProgress >= nextLogProgress)
            {
                lastLoggedStage = progress.Stage;
                nextLogProgress = progress.OverallProgress + Mathf.Max(0.01f, progressLogStep);
                Debug.Log($"{LogPrefix}{progress.Stage} {(progress.OverallProgress * 100f):F0}% - {progress.Message}");
            }
        }

        private void OnCompleted(BootResult result)
        {
            if (result.Succeeded)
            {
                Debug.Log($"{LogPrefix}启动流程结束：catalog 更新={result.CatalogUpdated}，" +
                          $"下载 {FormatBytes(result.DownloadedBytes)}，警告 {result.Warnings.Count} 条。");
            }
            else
            {
                Debug.LogError($"{LogPrefix}启动流程失败：{result.Error}");
            }
        }

        private static string FormatBytes(long bytes)
        {
            return (bytes / 1024f / 1024f).ToString("F2") + " MB";
        }
    }
}
