using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build.AnalyzeRules;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild
{
    public sealed class AddressableDuplicateAnalyzeExecutionResult
    {
        public bool succeeded;
        public int duplicateCount;
        public string error;
        public string reportPath;
    }

    [Serializable]
    internal sealed class AddressableDuplicateAnalyzeReport
    {
        public string generatedAt;
        public string buildTarget;
        public string ruleName;
        public string error;
        public int duplicateCount;
        public List<AddressableDuplicateAnalyzeReportItem> results =
            new List<AddressableDuplicateAnalyzeReportItem>();
    }

    [Serializable]
    internal sealed class AddressableDuplicateAnalyzeReportItem
    {
        public string resultName;
        public string severity;
    }

    public static class AddressableDuplicateAnalyzeService
    {
        private const string NoIssuesFound = "No issues found";
        private const string AnalyzeReportDirectory = "Library/AddressableAutoBuild/AnalyzeReports";

        public static AddressableDuplicateAnalyzeExecutionResult Analyze(AddressableAssetSettings settings)
        {
            var execution = new AddressableDuplicateAnalyzeExecutionResult();
            if (settings == null)
            {
                execution.error = "AddressableAssetSettings 不存在。";
                return execution;
            }

            var report = new AddressableDuplicateAnalyzeReport
            {
                generatedAt = DateTimeOffset.Now.ToString("O"),
                buildTarget = EditorUserBuildSettings.activeBuildTarget.ToString()
            };

            try
            {
                var rule = new CheckBundleDupeDependencies();
                report.ruleName = rule.ruleName;
                var results = rule.RefreshAnalysis(settings) ?? new List<AnalyzeRule.AnalyzeResult>();
                foreach (var result in results)
                {
                    if (result == null)
                        continue;

                    report.results.Add(new AddressableDuplicateAnalyzeReportItem
                    {
                        resultName = result.resultName ?? string.Empty,
                        severity = result.severity.ToString()
                    });
                }

                var operationalError = report.results
                    .Select(item => item.resultName)
                    .FirstOrDefault(IsOperationalError);
                if (!string.IsNullOrEmpty(operationalError))
                    report.error = operationalError;

                report.duplicateCount = report.results.Count(item =>
                    !string.Equals(item.resultName, NoIssuesFound, StringComparison.Ordinal) &&
                    !IsOperationalError(item.resultName));

                execution.duplicateCount = report.duplicateCount;
                execution.error = report.error ?? string.Empty;
                execution.succeeded = string.IsNullOrEmpty(execution.error);
            }
            catch (Exception exception)
            {
                report.error = exception.ToString();
                execution.error = report.error;
                execution.succeeded = false;
            }

            execution.reportPath = WriteReport(report);
            if (!execution.succeeded)
            {
                Debug.LogError($"Addressables 重复依赖 Analyze 失败：{execution.error}\n报告：{execution.reportPath}");
            }
            else if (execution.duplicateCount > 0)
            {
                Debug.LogWarning(
                    $"Addressables Analyze 发现 {execution.duplicateCount} 条重复 Bundle 依赖。" +
                    $"\n报告：{execution.reportPath}");
            }
            else
            {
                Debug.Log($"Addressables Analyze 未发现重复 Bundle 依赖。报告：{execution.reportPath}");
            }

            return execution;
        }

        [MenuItem("Tools/Addressables/Analyze Duplicate Dependencies", priority = 102)]
        public static void AnalyzeDuplicateDependencies()
        {
            try
            {
                var result = Analyze(AddressableAssetSettingsDefaultObject.Settings);
                var message = result.succeeded
                    ? $"重复依赖：{result.duplicateCount} 条\n报告：{result.reportPath}"
                    : result.error + "\n报告：" + result.reportPath;
                EditorUtility.DisplayDialog(result.succeeded ? "Analyze 完成" : "Analyze 失败", message, "确定");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                EditorUtility.DisplayDialog("Analyze 失败", exception.Message, "确定");
            }
        }

        private static bool IsOperationalError(string resultName)
        {
            if (string.IsNullOrEmpty(resultName))
                return false;

            return resultName.IndexOf("Cannot run Analyze", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   resultName.IndexOf("Analyze build failed", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string WriteReport(AddressableDuplicateAnalyzeReport report)
        {
            Directory.CreateDirectory(AnalyzeReportDirectory);
            var reportPath = Path.Combine(
                AnalyzeReportDirectory,
                DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
            return reportPath.Replace('\\', '/');
        }
    }
}
