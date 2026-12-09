using System;
using System.Collections.Generic;
using System.IO;
using HybridCLR;
using HybridCLR.Commands;
using UnityEditor;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class HotUpdateDllPreprocessResult
    {
        public readonly List<string> copiedAssets = new List<string>();
        public readonly List<string> errors = new List<string>();
        public bool Succeeded => errors.Count == 0;
    }

    public static class HotUpdateDllPreprocessor
    {
        public static HotUpdateDllPreprocessResult Run(AddressableAutoBuildConfig config)
        {
            var result = new HotUpdateDllPreprocessResult();
            if (config == null || !config.compileHotUpdateDllBeforeBuild)
                return result;

            if (config.hotUpdateAssemblies == null || config.hotUpdateAssemblies.Count == 0)
            {
                result.errors.Add("启用了 HotUpdateDll 编译，但没有配置程序集与子目录映射。");
                return result;
            }

            var target = EditorUserBuildSettings.activeBuildTarget;
            try
            {
                CompileDllCommand.CompileDll(target, config.developmentHotUpdateDll);
            }
            catch (Exception exception)
            {
                result.errors.Add("HybridCLR 热更新 DLL 编译失败：" + exception.Message);
                return result;
            }

            var outputDirectory = SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target);
            foreach (var package in config.hotUpdateAssemblies)
            {
                if (package == null || string.IsNullOrWhiteSpace(package.assemblyName))
                {
                    result.errors.Add("HotUpdateDll 映射包含空程序集名称。");
                    continue;
                }

                var packageFolder = AddressableNamingUtility.NormalizeAssetPath(package.packageSubfolder).Trim('/');
                if (string.IsNullOrEmpty(packageFolder) || packageFolder.StartsWith("..", StringComparison.Ordinal))
                {
                    result.errors.Add($"程序集 {package.assemblyName} 的子目录无效：{package.packageSubfolder}");
                    continue;
                }

                var sourceDll = Path.Combine(outputDirectory, package.assemblyName + ".dll");
                if (!File.Exists(sourceDll))
                {
                    result.errors.Add($"HybridCLR 输出中缺少程序集：{sourceDll}");
                    continue;
                }

                var destinationFolder = AddressableNamingUtility.NormalizeAssetPath(config.hotUpdateDllStagingRoot) + "/" + packageFolder;
                CopyAsBytes(sourceDll, destinationFolder + "/" + package.assemblyName + ".dll.bytes", result);

                if (config.developmentHotUpdateDll && package.includePdbInDevelopmentBuild)
                {
                    var sourcePdb = Path.Combine(outputDirectory, package.assemblyName + ".pdb");
                    if (File.Exists(sourcePdb))
                        CopyAsBytes(sourcePdb, destinationFolder + "/" + package.assemblyName + ".pdb.bytes", result);
                    else
                        result.errors.Add($"配置要求复制 PDB，但文件不存在：{sourcePdb}");
                }
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            return result;
        }

        private static void CopyAsBytes(string sourcePath, string destinationAssetPath, HotUpdateDllPreprocessResult result)
        {
            var projectRoot = Directory.GetParent(UnityEngine.Application.dataPath)?.FullName ?? string.Empty;
            var destinationPath = Path.Combine(projectRoot, destinationAssetPath);
            var directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.Copy(sourcePath, destinationPath, true);
            result.copiedAssets.Add(destinationAssetPath);
        }
    }
}
