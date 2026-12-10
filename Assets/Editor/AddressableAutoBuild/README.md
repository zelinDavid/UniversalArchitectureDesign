# Addressables 自动构建工具

入口：`Tools/Addressables/Auto Build`。

## 命名与分组

- Group 与主要 Address 统一使用 `<Type>_<资源子目录名>`。
- 不添加 `AUTO_` 前缀，也不生成 `_001` 数字分片。
- 一个资源目录是一个原子打包单元，目录中的 Mesh、Animation、Material、Texture 等跟随主资源进入同一 Group。
- Characters、Monsters、NPC 都使用 `Model` 类型。
- UI Prefab 与 SpriteAtlas 分开，例如 `UI_LoginPanel`、`Atlas_Login`。
- Font、Shader、HotUpdateDll 都是独立类型。
- HotUpdateDll 使用 DLL 所在目录相对暂存根目录的完整路径，例如 `HotUpdateDll_Game_Battle`。同一目录包含多个 DLL 时，Address 会追加程序集名。
- Bundle 文件固定命名为 `<group>.bundle`，不包含 `assets_all` 或内容 Hash。发布端必须按版本目录隔离，并保留仍可能被旧 Catalog 引用的历史版本目录。
- 存在 Remote Group 时，工具自动启用 `Build Remote Catalog`，并将 Remote Catalog 的 Build/Load Path 绑定到 Profile 的 `Remote.BuildPath` / `Remote.LoadPath`。
- 工具同时把 `Disable Catalog Update On Startup` 固定为 `true`（手动更新模式）：运行时不隐式联网，远端 catalog 的检查/更新由入口场景（`Assets/Scenes/Launch.unity` → `Game.AOT.Boot.BootEntry`）显式驱动。
- 规则的 `mustDownload` 开关表示"启动阶段必须下载完成"。1.21.21 的 Group 不支持组级标签，所以同步时会写到该组内所有 Entry 的 `mustDownload` 标签上；取消勾选会移除该标签。运行时只按这个标签下载，其余资源保持懒加载。该开关只允许用在 Remote 规则上，本地规则勾选会在预览阶段报错。
- Remote 发布源仍保留在 Profile 的 `Remote.BuildPath`。成功构建后，Bundle、`catalog_<version>.json` 与对应 `.hash` 会一并镜像到 `Assets/StreamingAssets/AddressableSeed/<BuildTarget>/Remote`，用于随 APK 分发。
- `Assets/StreamingAssets/AddressableSeed/<BuildTarget>/seed_manifest.json` 记录每个种子文件的远程 URL、相对路径、大小和 SHA-256，启动阶段可据此复制并校验到沙盒。`addressables_content_state.bin` 是编辑器增量构建状态文件，不会进入 APK。

## 使用

1. 打开工具窗口并创建默认配置。
2. 按项目实际目录调整 `rules`。
3. 在 `hotUpdateAssemblies` 中配置 HybridCLR 程序集名与目标子目录。
4. 先点击“预览”检查 Group、公开 Address、冲突和大小告警。
5. 点击“同步并构建”。Group 同步完成后，工具先运行 Addressables 的 `Check Duplicate Bundle Dependencies` Analyze 规则；Analyze 无法执行时停止构建，发现重复项时记录警告但继续构建。
6. 工具只维护带 `ManagedGroupSchema` 且属于当前配置的 Group，不会接管手工 Group，也不会自动运行 Analyze 的修复动作。

构建报告写入 `Library/AddressableAutoBuild/Reports`，包含 Group、Entry、Bundle、大小、Hash、StreamingAssets 种子路径、Catalog/Hash 数量，以及 HotUpdateDll 的 SHA-256。

Group 同步和重复依赖 Analyze 是两个独立工具：

```text
Tools/Addressables/Sync Groups
Tools/Addressables/Analyze Duplicate Dependencies
```

`Sync Groups` 只生成并同步 Group/Entry；`Analyze Duplicate Dependencies` 只检查当前 Addressables 设置，不会修改 Group。Analyze 报告写入 `Library/AddressableAutoBuild/AnalyzeReports`。

命令行入口：

```text
-executeMethod UniversalArchitectureDesign.Editor.AddressableAutoBuild.AddressableBuildService.BuildFromCommandLine
```
