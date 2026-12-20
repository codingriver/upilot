using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public static class UPilotFlowProjectSettingsUtility
    {
        public const string SettingsPath = "Project/UPilot Flow";
        public const int MaxPreStepDelayMs = 60000;

        public static bool IsVerboseLoggingEnabled(bool runtimeEnabled)
        {
            return FlowJournal.EffectiveLevel == FlowDiagnosticLevel.Debug;
        }

        public static FlowRunOptions ApplyOverrides(FlowRunOptions options)
        {
            FlowRunOptions resolved = options?.Clone() ?? new FlowRunOptions();
            UPilotFlowProjectSettings settings = UPilotFlowProjectSettings.instance;

            if (!resolved.DefaultTimeoutOverride.HasValue) resolved.DefaultTimeoutMs = settings.StepTimeoutMs;
            resolved.LogLevel = FlowJournal.ProjectLevel.ToString();
            resolved.EnableVerboseLog = resolved.LogLevel == "Debug";
            if (settings.PreStepDelayMs > 0 && resolved.Headed)
            {
                resolved.PreStepDelayMs = settings.PreStepDelayMs;
            }

            resolved.RequireOfficialHost = settings.RequireOfficialHostByDefault || resolved.RequireOfficialHost;
            resolved.RequireOfficialPointerDriver = settings.RequireOfficialPointerDriverByDefault || resolved.RequireOfficialPointerDriver;
            resolved.RequireInputSystemKeyboardDriver = settings.RequireInputSystemKeyboardDriverByDefault || resolved.RequireInputSystemKeyboardDriver;
            return resolved;
        }
    }

    [Serializable]
    public sealed class UPilotFlowExecutionSettings
    {
        public bool Headed = true;
        public bool DebugOnFailure = true;
        public bool StopOnFirstFailure;
        public bool ContinueOnStepFailure;
        public bool ScreenshotOnFailure = true;
        internal int? DefaultTimeoutOverride;
        public int DefaultTimeoutMs { get => DefaultTimeoutOverride ?? UPilotFlowSchema.DefaultStepTimeoutMs; set => DefaultTimeoutOverride = value; }
        public bool EnableVerboseLog;
        public string LogLevel;
        public int PreStepDelayMs;
        public bool RequireOfficialHost;
        public bool RequireOfficialPointerDriver;
        public bool RequireInputSystemKeyboardDriver;
        public string ReportOutputPath = UPilotOutputPaths.FlowReports;
        public string ScreenshotPath;
        public bool GenerateSingleReport;
    }

    public static class UPilotFlowConfigurationService
    {
        public static FlowRunOptions Resolve(UPilotFlowExecutionSettings settings)
        {
            settings ??= new UPilotFlowExecutionSettings();
            string reportPath = string.IsNullOrWhiteSpace(settings.ReportOutputPath)
                ? UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, UPilotProjectConfig.ProjectRoot)
                : settings.ReportOutputPath;
            string screenshotPath = settings.ScreenshotPath ?? "";

            var options = new FlowRunOptions
            {
                Headed = settings.Headed,
                DebugOnFailure = settings.DebugOnFailure,
                StopOnFirstFailure = settings.StopOnFirstFailure,
                ContinueOnStepFailure = settings.ContinueOnStepFailure,
                ScreenshotOnFailure = settings.ScreenshotOnFailure,
                DefaultTimeoutOverride = settings.DefaultTimeoutOverride,
                EnableVerboseLog = settings.EnableVerboseLog,
                LogLevel = settings.LogLevel,
                PreStepDelayMs = settings.PreStepDelayMs,
                RequireOfficialHost = settings.RequireOfficialHost,
                RequireOfficialPointerDriver = settings.RequireOfficialPointerDriver,
                RequireInputSystemKeyboardDriver = settings.RequireInputSystemKeyboardDriver,
                ReportOutputPath = reportPath,
                ScreenshotPath = screenshotPath,
                GenerateSingleReport = settings.GenerateSingleReport,
            };

            options = UPilotFlowProjectSettingsUtility.ApplyOverrides(options);
            options.Validate();
            return options;
        }

        public static FlowRunOptions Resolve(FlowRunOptions options)
        {
            FlowRunOptions resolved = UPilotFlowProjectSettingsUtility.ApplyOverrides(options ?? new FlowRunOptions());
            resolved.Validate();
            return resolved;
        }
    }

    public static class UPilotFlowPathResolver
    {
        public const int DefaultMaxYamlPaths = 1000;

        public static List<string> Resolve(
            IEnumerable<string> yamlPaths,
            string yamlDirectory,
            int maxYamlPaths = DefaultMaxYamlPaths)
        {
            string[] requestedPaths = yamlPaths?
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray() ?? Array.Empty<string>();
            bool hasPaths = requestedPaths.Length > 0;
            bool hasDirectory = !string.IsNullOrWhiteSpace(yamlDirectory);
            if (hasPaths == hasDirectory)
            {
                throw new UPilotFlowException(
                    ErrorCodes.TestCasePathInvalid,
                    "Specify either yamlPaths or yamlDirectory.");
            }

            var resolved = new List<string>();
            if (hasPaths)
            {
                foreach (string rawPath in requestedPaths)
                {
                    string fullPath = Path.GetFullPath(rawPath);
                    if (!File.Exists(fullPath) || !fullPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UPilotFlowException(ErrorCodes.TestCasePathInvalid, $"YAML file not found or invalid: {rawPath}");
                    }

                    resolved.Add(fullPath);
                }
            }
            else
            {
                string directory = Path.GetFullPath(yamlDirectory);
                if (!Directory.Exists(directory))
                {
                    throw new UPilotFlowException(ErrorCodes.TestSuiteDirectoryNotFound, $"YAML directory not found: {yamlDirectory}");
                }

                resolved.AddRange(FlowYamlCaseDiscovery.StandaloneFiles(directory, SearchOption.AllDirectories));
            }

            resolved = resolved
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (resolved.Count == 0)
            {
                throw new UPilotFlowException(ErrorCodes.TestCasePathInvalid, "No YAML files were resolved.");
            }

            if (resolved.Count > maxYamlPaths)
            {
                throw new UPilotFlowException(
                    ErrorCodes.FlowRunOptionsInvalid,
                    $"Too many YAML files. Maximum supported count is {maxYamlPaths}.");
            }

            return resolved;
        }
    }

    public static class ExitCodeResolver
    {
        public static int Resolve(FlowRunResult result) => result?.ExitCode ?? 2;
    }
}
