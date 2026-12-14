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
- 规则只扫 `Assets/` 下目录。跨组共享的包内 shader（`URP/Lit`、`URP/Utils/FallbackError`、`Core/FallbackShader`）放在**手工组** `Shader_Shared`（Local、`PackTogether + NoHash + LZ4`、静态内容），不由 AutoBuild 接管——工具只维护带 `ManagedGroupSchema` 的组，不会删除或改写它。
- **首包种子安装（运行时）**：构建产物里的 `Assets/StreamingAssets/AddressableSeed/<BuildTarget>/Remote/*` 是远端内容的种子。启动流程在 Addressables 初始化之前安装：catalog 的 json/hash 复制到 `persistentDataPath/com.unity.addressables/`（先 json 后 hash，按 manifest 的 SHA-256 校验），bundle 复制到 `persistentDataPath/AddressableSeed/<stamp>/bundle/`，再用 `InternalIdTransformFunc` 把远端 URL 映射到沙盒文件（`AssetBundleProvider` 按本地文件 `LoadFromFile`，CRC 仍校验）；未命中/校验失败则回退下载。stamp 取 catalog hash 的 sha256，换包/换内容自动换目录并清理旧 stamp。
- 存在 Remote Group 时，工具自动启用 `Build Remote Catalog`，并将 Remote Catalog 的 Build/Load Path 绑定到 Profile 的 `Remote.BuildPath` / `Remote.LoadPath`。
- 工具同时把 `Disable Catalog Update On Startup` 固定为 `true`（手动更新模式）：运行时不隐式联网，远端 catalog 的检查/更新由入口场景（`Assets/Scenes/Launch.unity` → `Game.AOT.Boot.BootEntry`）显式驱动。
- 规则的 `mustDownload` 开关表示"启动阶段必须下载完成"。1.21.21 的 Group 不支持组级标签，所以同步时会写到该组内所有 Entry 的 `mustDownload` 标签上；取消勾选会移除该标签。运行时只按这个标签下载，其余资源保持懒加载。该开关只允许用在 Remote 规则上，本地规则勾选会在预览阶段报错。
- 规则的 `loadOnBoot` 开关表示"启动阶段显式加载并持有"，写到组内所有 Entry 的 `loadOnBoot` 标签上，只允许用在 Local 规则上（远端内容请用 mustDownload 或业务懒加载）。启动流程在远端 catalog 比较/更新**之前**按该标签加载并持有这些资源（`AddressablesBootFlow.LoadingLocalResources` 阶段），避免更新后按地址解析本地资源出现内容不一致，也避免首次使用时的加载/编译卡顿。
- **AOT 补充元数据 dll 不走 Addressables**：它们与出包时的 AOT 代码一一对应（跨包不兼容、也不应热更）。构建前会把 HybridCLR 裁剪产物 `Library/HybridCLR/AssembliesPostIl2CppStrip/<BuildTarget>/*.dll` 写到 `Assets/StreamingAssets/AOTDlls/<BuildTarget>/<name>.dll.bytes` 并生成 `aot_manifest.json`（**没有 dll 时跳过并清掉旧文件**；先出一次 IL2CPP 包才会有这些 dll）。启动流程在 Addressables 初始化**之前**直接读 StreamingAssets，逐个调 `RuntimeApi.LoadMetadataForAOTAssembly`。
- Remote 发布源仍保留在 Profile 的 `Remote.BuildPath`。成功构建后，Bundle、`catalog_<OverridePlayerVersion>.json` 与对应 `.hash` 会一并镜像到 `Assets/StreamingAssets/AddressableSeed/<BuildTarget>/Remote`，用于随 APK 分发。`OverridePlayerVersion` 必须是**固定字面量**（当前 `base` → `catalog_base.json`；构建时会校验留空/含变量并报错），版本语义由 CDN 的版本目录承担，catalog 文件名必须长期稳定（旧包会一直请求这个名字）。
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
