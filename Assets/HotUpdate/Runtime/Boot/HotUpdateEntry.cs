using System;
using UnityEngine;

namespace Game.HotUpdate.Boot
{
    /// <summary>
    /// 热更 dll 的业务入口（当前为测试实现，后续业务从 Run 展开）。
    /// 由 AOT 侧启动流程通过反射调用，用于验证
    /// “HybridCLR 编译 dll → Addressables 下发 → 运行时 Assembly.Load → 执行业务”整条链路。
    /// </summary>
    public static class HotUpdateEntry
    {
        public const string Version = "0.1.0-hotfix";

        /// <summary>热更业务入口（无参静态方法，由 AOT 反射调用）。</summary>
        public static string Run()
        {
            var assemblyName = typeof(HotUpdateEntry).Assembly.GetName().Name;
            var message = $"[HotUpdate] 热更业务已启动：version={Version}，assembly={assemblyName}，time={DateTime.Now:HH:mm:ss}";
            Debug.Log(message);
            return message;
        }

        /// <summary>用于确认热更程序集里的代码确实可执行（AOT 侧会把返回值写进启动报告）。</summary>
        public static string Ping()
        {
            return $"pong from hot update dll, version={Version}";
        }
    }
}
