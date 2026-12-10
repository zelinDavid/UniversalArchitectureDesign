namespace Game.AOT.Addressable
{
    /// <summary>
    /// Addressables 标签约定。编辑器构建工具与运行时代码共用，避免标签字符串散落在各处。
    /// </summary>
    public static class AddressableLabels
    {
        /// <summary>
        /// 启动阶段必须下载完成的资源组。
        /// 1.21.21 的 Group 本身不支持组级标签，构建期由 AutoBuild 工具把该标签写到组内所有 Entry 上，
        /// 运行时按该标签取 location 下载。
        /// </summary>
        public const string MustDownload = "mustDownload";
    }
}
