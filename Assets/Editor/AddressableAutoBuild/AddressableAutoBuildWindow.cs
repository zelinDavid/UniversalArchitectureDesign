using UnityEditor;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class AddressableAutoBuildWindow : EditorWindow
    {
        private AddressableAutoBuildConfig config;
        private UnityEditor.Editor configEditor;
        private AddressableBuildPlan previewPlan;
        private Vector2 scrollPosition;
        private bool showConfig = true;

        [MenuItem("Tools/Addressables/Auto Build", priority = 100)]
        public static void Open()
        {
            var window = GetWindow<AddressableAutoBuildWindow>("Addressables Auto Build");
            window.minSize = new Vector2(640f, 480f);
            window.Show();
        }

        private void OnEnable()
        {
            config = AddressableAutoBuildConfig.LoadDefault();
            RebuildConfigEditor();
        }

        private void OnDisable()
        {
            if (configEditor != null)
                DestroyImmediate(configEditor);
        }

        private void OnGUI()
        {
            DrawHeader();
            DrawConfigSelection();
            DrawActions();

            scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);
            try
            {
                DrawConfigInspector();
                DrawPreview();
            }
            finally
            {
                EditorGUILayout.EndScrollView();
            }
        }

        private void DrawHeader()
        {
            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("Addressables 自动构建", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "按 Type_资源目录名生成 Group。Group 同步与重复依赖 Analyze 可分别执行；自动构建会依次调用两者。Remote Bundle、Catalog 和 Hash 构建成功后同步为 StreamingAssets 首包种子。",
                MessageType.Info);
        }

        private void DrawConfigSelection()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                var selected = (AddressableAutoBuildConfig)EditorGUILayout.ObjectField("配置", config, typeof(AddressableAutoBuildConfig), false);
                if (EditorGUI.EndChangeCheck())
                {
                    config = selected;
                    previewPlan = null;
                    RebuildConfigEditor();
                }

                if (GUILayout.Button("创建默认配置", GUILayout.Width(110f)))
                {
                    config = AddressableAutoBuildConfig.CreateDefault();
                    Selection.activeObject = config;
                    RebuildConfigEditor();
                }
            }
        }

        private void DrawActions()
        {
            using (new EditorGUI.DisabledScope(config == null))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("预览", GUILayout.Height(28f)))
                {
                    previewPlan = AddressableBuildPlanner.CreatePlan(config);
                    Repaint();
                }

                if (GUILayout.Button("同步并构建", GUILayout.Height(28f)))
                {
                    previewPlan = AddressableBuildPlanner.CreatePlan(config);
                    if (!previewPlan.IsValid)
                    {
                        EditorUtility.DisplayDialog("无法构建", "请先解决预览中的错误。", "确定");
                    }
                    else if (EditorUtility.DisplayDialog(
                                 "构建 Addressables",
                                 $"将同步 {previewPlan.groups.Count} 个 Group、{previewPlan.EntryCount} 个 Entry，然后构建当前平台内容。是否继续？",
                                 "构建",
                                 "取消"))
                    {
                        var result = AddressableBuildService.Build(config);
                        previewPlan = result.plan ?? previewPlan;
                        var successMessage =
                            "构建报告：" + result.reportPath +
                            "\n重复依赖：" + result.duplicateDependencyCount + " 条" +
                            "\nAnalyze 报告：" + result.analyzeReportPath +
                            "\nStreamingAssets Remote Bundle：" + result.stagedRemoteBundleCount + " 个" +
                            "\nRemote Catalog/Hash：" + result.stagedRemoteCatalogFileCount + " 个" +
                            "\n首包种子文件：" + result.stagedRemoteFileCount + " 个" +
                            "\n种子目录：" + result.remoteStreamingAssetsPath +
                            "\n种子清单：" + result.seedManifestPath;
                        EditorUtility.DisplayDialog(
                            result.succeeded ? "构建完成" : "构建失败",
                            result.succeeded ? successMessage : result.error,
                            "确定");
                    }
                }
            }
        }

        private void DrawConfigInspector()
        {
            if (configEditor == null)
                return;

            EditorGUILayout.Space(8f);
            showConfig = EditorGUILayout.Foldout(showConfig, "配置内容", true);
            if (!showConfig)
                return;

            EditorGUI.indentLevel++;
            configEditor.OnInspectorGUI();
            EditorGUI.indentLevel--;
        }

        private void DrawPreview()
        {
            if (previewPlan == null)
                return;

            EditorGUILayout.Space(12f);
            EditorGUILayout.LabelField($"预览：{previewPlan.groups.Count} Groups / {previewPlan.EntryCount} Entries", EditorStyles.boldLabel);
            foreach (var error in previewPlan.errors)
                EditorGUILayout.HelpBox(error, MessageType.Error);
            foreach (var warning in previewPlan.warnings)
                EditorGUILayout.HelpBox(warning, MessageType.Warning);

            foreach (var group in previewPlan.groups)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    EditorGUILayout.LabelField(group.name, EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("来源", group.sourcePath);
                    EditorGUILayout.LabelField("策略", (group.remote ? "Remote" : "Local") +
                                              (group.mustDownload ? " / mustDownload" : string.Empty));
                    EditorGUILayout.LabelField("大小", (group.sourceSizeBytes / 1024d / 1024d).ToString("0.##") + " MB");
                    foreach (var entry in group.entries)
                    {
                        if (entry.publicAddress)
                            EditorGUILayout.LabelField(entry.address, entry.assetPath);
                    }
                }
            }
        }

        private void RebuildConfigEditor()
        {
            if (configEditor != null)
                DestroyImmediate(configEditor);
            configEditor = config != null ? UnityEditor.Editor.CreateEditor(config) : null;
        }
    }
}
