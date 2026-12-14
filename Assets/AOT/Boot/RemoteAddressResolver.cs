using System;
using UnityEngine;

namespace Game.AOT.Boot
{
    /// <summary>
    /// 远端地址拼接：前缀来自服务端（当前为测试实现），后缀（文件名）来自 location 的 InternalId。
    /// <para>
    /// 只处理 http(s) 的 location；本地 StreamingAssets / jar / 沙盒路径一律原样返回。
    /// 只支持"根下平铺"的发布布局：如果 InternalId 在根之下还有子目录，则不改写并告警
    /// （宁可回退到构建时烘死的地址，也不静默拼错）。
    /// </para>
    /// </summary>
    public static class RemoteAddressResolver
    {
        private static bool warnedSubdirectory;

        /// <summary>校验前缀并生成改写函数；失败时给出原因，调用方回退到烘死地址。</summary>
        public static bool TryCreateTransform(
            string targetRoot,
            out Func<string, string> transform,
            out string error)
        {
            transform = null;
            targetRoot = NormalizeRoot(targetRoot);

            if (string.IsNullOrEmpty(targetRoot))
            {
                error = "远端前缀为空。";
                return false;
            }

            if (!IsHttpUrl(targetRoot))
            {
                error = $"远端前缀必须是 http(s) 绝对地址：{targetRoot}";
                return false;
            }

            if (targetRoot.IndexOf('[') >= 0 || targetRoot.IndexOf('{') >= 0)
            {
                error = $"远端前缀不能包含变量标记（[ ] / {{ }}）：{targetRoot}";
                return false;
            }

            var root = targetRoot;
            transform = internalId => Rewrite(internalId, root);
            error = null;
            return true;
        }

        private static string Rewrite(string internalId, string root)
        {
            if (string.IsNullOrEmpty(internalId) || !IsHttpUrl(internalId))
                return internalId;

            var schemeEnd = internalId.IndexOf("://", StringComparison.Ordinal) + 3;
            var pathStart = internalId.IndexOf('/', schemeEnd);
            if (pathStart < 0 || pathStart == internalId.Length - 1)
                return internalId; // 只有 host、没有文件段，不改

            var relative = internalId.Substring(pathStart + 1);
            if (relative.IndexOf('/') >= 0)
            {
                // 根之下还有子目录：当前"前缀 + 文件名"的拼法不安全，保持原地址并告警一次。
                if (!warnedSubdirectory)
                {
                    warnedSubdirectory = true;
                    Debug.LogWarning($"[Boot] 远端地址在根之下含子目录，已跳过重写（只支持根下平铺）：{internalId}");
                }

                return internalId;
            }

            return root + "/" + relative;
        }

        private static string NormalizeRoot(string url)
        {
            return url == null ? string.Empty : url.Trim().TrimEnd('/');
        }

        private static bool IsHttpUrl(string value)
        {
            return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }
    }
}