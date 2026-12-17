using System;

namespace Game.AOT.Boot
{
    /// <summary>远端地址提供者：返回"远端资源前缀"，由启动流程与 location 里的文件名拼接。</summary>
    public interface IRemoteAddressProvider
    {
        bool TryResolve(out string remoteLoadPath, out string error);
    }

    /// <summary>
    /// 测试实现：直接返回写死的前缀。
    /// 后续对接服务端时，实现一个新的 IRemoteAddressProvider（把版本号/平台/渠道发上去，返回前缀），
    /// 在启动前替换 <see cref="RemoteAddressProvider.Provider"/> 即可，流程无需改动。
    /// </summary>
    public sealed class HardcodedRemoteAddressProvider : IRemoteAddressProvider
    {
        /// <summary>写死的远端前缀（测试用，发布前必须替换）。</summary>
        public string RemoteLoadPath = "http://127.0.0.1:8090/";

        public bool TryResolve(out string remoteLoadPath, out string error)
        {
            remoteLoadPath = RemoteLoadPath;
            error = null;
            if (string.IsNullOrWhiteSpace(remoteLoadPath))
            {
                error = "写死的远端前缀为空。";
                return false;
            }

            return true;
        }
    }

    /// <summary>远端地址提供者的全局入口（测试阶段默认使用写死前缀的实现）。</summary>
    public static class RemoteAddressProvider
    {
        public static IRemoteAddressProvider Provider { get; set; } = new HardcodedRemoteAddressProvider();
    }
}