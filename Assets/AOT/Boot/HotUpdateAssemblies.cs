using System;
using System.Collections.Generic;
using System.Reflection;

namespace Game.AOT.Boot
{
    /// <summary>
    /// 热更程序集的加载与入口调用。
    /// AOT 侧不引用热更程序集（Game.HotUpdate），只通过 dll 字节 + 反射访问。
    /// HybridCLR 支持 <see cref="Assembly.Load(byte[])"/>，Editor（Mono）下同样可用。
    /// </summary>
    public static class HotUpdateAssemblies
    {
        private static readonly List<Assembly> LoadedAssemblies = new List<Assembly>();

        /// <summary>已加载的热更程序集数量。</summary>
        public static int Count => LoadedAssemblies.Count;

        /// <summary>清空已加载记录（进入 Play 且关闭域重载时避免重复加载）。</summary>
        public static void Reset()
        {
            LoadedAssemblies.Clear();
        }

        /// <summary>已加载的热更程序集名称，便于日志与排查。</summary>
        public static IEnumerable<string> LoadedNames
        {
            get
            {
                foreach (var assembly in LoadedAssemblies)
                    yield return assembly.GetName().Name;
            }
        }

        /// <summary>
        /// 用 dll 字节加载热更程序集。
        /// Editor 下不再 Assembly.Load（域里已经加载了该程序集，重复加载会造成类型身份不一致），
        /// 改为按资源名推导程序集名，从 AppDomain 里取已加载的那一个。
        /// </summary>
        public static bool TryLoad(string assetName, byte[] dllBytes, out string assemblyName, out string error)
        {
            assemblyName = string.Empty;
            error = null;

#if UNITY_EDITOR
            var expectedName = DeriveAssemblyName(assetName);
            if (!string.IsNullOrEmpty(expectedName))
            {
                var editorAssembly = FindLoaded(expectedName);
                if (editorAssembly != null)
                {
                    LoadedAssemblies.Add(editorAssembly);
                    assemblyName = editorAssembly.GetName().Name;
                    return true;
                }
            }
#endif

            if (dllBytes == null || dllBytes.Length == 0)
            {
                error = "dll 字节为空。";
                return false;
            }

            try
            {
                var assembly = Assembly.Load(dllBytes);
                LoadedAssemblies.Add(assembly);
                assemblyName = assembly.GetName().Name;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        /// <summary>从资源名推导程序集名（例如 "Game.HotUpdate.dll" → "Game.HotUpdate"）。</summary>
        private static string DeriveAssemblyName(string assetName)
        {
            if (string.IsNullOrEmpty(assetName))
                return string.Empty;

            return assetName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? assetName.Substring(0, assetName.Length - 4)
                : assetName;
        }

        private static Assembly FindLoaded(string assemblyName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(assembly.GetName().Name, assemblyName, StringComparison.Ordinal))
                    return assembly;
            }

            return null;
        }

        /// <summary>反射调用热更入口（无参静态方法），返回其字符串结果。</summary>
        public static bool TryInvokeEntry(string typeName, string methodName, out string result, out string error)
        {
            result = null;
            error = null;
            if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(methodName))
            {
                error = "入口类型或方法名为空。";
                return false;
            }

            foreach (var assembly in LoadedAssemblies)
            {
                var type = assembly.GetType(typeName);
                if (type == null)
                    continue;

                var method = type.GetMethod(
                    methodName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (method == null)
                {
                    error = $"类型 {typeName} 中没有找到静态方法 {methodName}。";
                    return false;
                }

                try
                {
                    var value = method.Invoke(null, null);
                    result = value as string ?? (value != null ? value.ToString() : string.Empty);
                    return true;
                }
                catch (Exception exception)
                {
                    error = (exception.InnerException ?? exception).Message;
                    return false;
                }
            }

            error = $"已加载的热更程序集里找不到类型 {typeName}。";
            return false;
        }
    }
}
