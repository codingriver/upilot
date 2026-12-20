using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Parses UPilot Flow command-line parameters.
    /// </summary>
    public sealed class CommandLineOptionsParser
    {

        /// <summary>
        /// Parses current process args.
        /// </summary>
        public CliOptions Parse(string[] args = null, IDictionary<string, string> environmentVariables = null)
        {
            args ??= Environment.GetCommandLineArgs();
            var raw = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string> environment = CreateEnvironmentSnapshot(environmentVariables);

            for (int index = 0; index < args.Length; index++)
            {
                string current = args[index];
                if (!current.StartsWith("-upilotFlow.", StringComparison.Ordinal))
                {
                    continue;
                }

                if (index == args.Length - 1)
                {
                    throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, $"命令行参数非法：{current}");
                }

                string key = current.Substring(1);
                if (raw.ContainsKey(key))
                {
                    throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, $"命令行参数非法：重复参数 {key}");
                }

                raw[key] = args[index + 1];
                index++;
            }

            var allowed = new HashSet<string>(new[] {
                "yamlPath", "yamlDirectory", "headed", "reportPath", "screenshotOnFailure", "screenshotPath", "testFilter",
                "stopOnFirstFailure", "continueOnStepFailure", "defaultTimeoutMs", "preStepDelayMs", "requireOfficialHost",
                "requireOfficialPointerDriver", "requireInputSystemKeyboardDriver", "verbose", "logLevel"
            }.Select(name => "upilotFlow." + name), StringComparer.Ordinal);
            foreach (string key in raw.Keys)
                if (!allowed.Contains(key)) throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, "Unknown Flow argument: " + key);

            var options = new CliOptions
            {
                YamlPath = ReadString(raw, environment, "upilotFlow.yamlPath", "yamlPath", null),
                YamlDirectory = ReadString(raw, environment, "upilotFlow.yamlDirectory", "yamlDirectory", null),
                Headed = ReadBool(raw, environment, "upilotFlow.headed", "headed", true),
                ReportPath = ReadString(raw, environment, "upilotFlow.reportPath", "reportPath", UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, UPilotProjectConfig.ProjectRoot)),
                ScreenshotOnFailure = ReadBool(raw, environment, "upilotFlow.screenshotOnFailure", "screenshotOnFailure", true),
                ScreenshotPath = ReadString(raw, environment, "upilotFlow.screenshotPath", "screenshotPath", null),
                TestFilter = ReadString(raw, environment, "upilotFlow.testFilter", "testFilter", null),
                StopOnFirstFailure = ReadBool(raw, environment, "upilotFlow.stopOnFirstFailure", "stopOnFirstFailure", false),
                ContinueOnStepFailure = ReadBool(raw, environment, "upilotFlow.continueOnStepFailure", "continueOnStepFailure", false),
                DefaultTimeoutOverride = ReadString(raw, environment, "upilotFlow.defaultTimeoutMs", "defaultTimeoutMs", null) == null ? (int?)null
                    : ReadInt(raw, environment, "upilotFlow.defaultTimeoutMs", "defaultTimeoutMs", UPilotFlowSchema.DefaultStepTimeoutMs),
                PreStepDelayMs = ReadInt(raw, environment, "upilotFlow.preStepDelayMs", "preStepDelayMs", 0),
                RequireOfficialHost = ReadBool(raw, environment, "upilotFlow.requireOfficialHost", "requireOfficialHost", false),
                RequireOfficialPointerDriver = ReadBool(raw, environment, "upilotFlow.requireOfficialPointerDriver", "requireOfficialPointerDriver", false),
                RequireInputSystemKeyboardDriver = ReadBool(raw, environment, "upilotFlow.requireInputSystemKeyboardDriver", "requireInputSystemKeyboardDriver", false),
                EnableVerboseLog = ReadBool(raw, environment, "upilotFlow.verbose", "verbose", false),
                LogLevel = ReadString(raw, environment, "upilotFlow.logLevel", "logLevel", null),
                Nographics = HasFlag(args, "-nographics"),
                ParsedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            };

            if (HasFlag(args, "-batchmode"))
            {
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, "-batchmode 模式已被禁用，请使用带窗口的编辑器模式执行测试。");
            }

            if (string.IsNullOrWhiteSpace(options.ScreenshotPath))
            {
                options.ScreenshotPath = "";
            }

            if (!string.IsNullOrWhiteSpace(options.TestFilter) && options.TestFilter.Length > 256)
            {
                throw new UPilotFlowException(ErrorCodes.CliFilterInvalid, "测试过滤表达式过长");
            }

            if (!string.IsNullOrWhiteSpace(options.YamlPath) && !string.IsNullOrWhiteSpace(options.YamlDirectory))
            {
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, "yamlPath 与 yamlDirectory 不能同时指定");
            }

            if (options.DefaultTimeoutMs <= 0)
            {
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, "defaultTimeoutMs 超出允许范围");
            }

            return options;
        }

        /// <summary>
        /// Converts CLI options into runtime options.
        /// </summary>
        public FlowRunOptions ToFlowRunOptions(CliOptions cliOptions)
        {
            FlowRunOptions options = UPilotFlowConfigurationService.Resolve(new UPilotFlowExecutionSettings
            {
                Headed = cliOptions.Headed,
                DebugOnFailure = true,
                ScreenshotOnFailure = cliOptions.ScreenshotOnFailure,
                StopOnFirstFailure = cliOptions.StopOnFirstFailure,
                ContinueOnStepFailure = cliOptions.ContinueOnStepFailure,
                DefaultTimeoutOverride = cliOptions.DefaultTimeoutOverride,
                EnableVerboseLog = cliOptions.EnableVerboseLog,
                LogLevel = cliOptions.LogLevel,
                PreStepDelayMs = cliOptions.PreStepDelayMs,
                RequireOfficialHost = cliOptions.RequireOfficialHost,
                RequireOfficialPointerDriver = cliOptions.RequireOfficialPointerDriver,
                RequireInputSystemKeyboardDriver = cliOptions.RequireInputSystemKeyboardDriver,
                ReportOutputPath = cliOptions.ReportPath,
                ScreenshotPath = cliOptions.ScreenshotPath,
            });
            options.ExecutionSource = "cli";
            options.Unattended = true;
            options.PauseTimeoutMs = 30000;
            options.PauseTimeoutPolicy = "auto_abort";
            return options;
        }

        private static Dictionary<string, string> CreateEnvironmentSnapshot(IDictionary<string, string> source)
        {
            if (source != null)
            {
                return new Dictionary<string, string>(source, StringComparer.OrdinalIgnoreCase);
            }

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                result[key] = entry.Value?.ToString();
            }

            return result;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string arg in args)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string ReadString(
            Dictionary<string, string> cli,
            Dictionary<string, string> environment,
            string cliKey,
            string configKey,
            string defaultValue)
        {
            if (cli.TryGetValue(cliKey, out string cliValue))
            {
                return cliValue;
            }

            if (TryReadEnvironmentValue(environment, configKey, out string environmentValue))
            {
                return environmentValue;
            }


            return defaultValue;
        }

        private static bool ReadBool(
            Dictionary<string, string> cli,
            Dictionary<string, string> environment,
            string cliKey,
            string configKey,
            bool defaultValue)
        {
            if (cli.TryGetValue(cliKey, out string cliValue))
            {
                return ParseBool(cliKey, cliValue);
            }

            if (TryReadEnvironmentValue(environment, configKey, out string environmentValue))
            {
                return ParseBool(ToEnvironmentKey(configKey), environmentValue);
            }


            return defaultValue;
        }

        private static int ReadInt(
            Dictionary<string, string> cli,
            Dictionary<string, string> environment,
            string cliKey,
            string configKey,
            int defaultValue)
        {
            if (cli.TryGetValue(cliKey, out string cliValue))
            {
                return ParseInt(cliKey, cliValue);
            }

            if (TryReadEnvironmentValue(environment, configKey, out string environmentValue))
            {
                return ParseInt(ToEnvironmentKey(configKey), environmentValue);
            }


            return defaultValue;
        }

        private static bool TryReadEnvironmentValue(Dictionary<string, string> environment, string configKey, out string value)
        {
            if (environment != null && environment.TryGetValue(ToEnvironmentKey(configKey), out value))
            {
                return !string.IsNullOrWhiteSpace(value);
            }

            value = null;
            return false;
        }

        private static string ToEnvironmentKey(string configKey)
        {
            return "UPILOT_FLOW_" + Regex.Replace(configKey ?? string.Empty, "(?<!^)([A-Z])", "_$1").ToUpperInvariant();
        }

        private static bool ParseBool(string name, string value)
        {
            if (!bool.TryParse(value, out bool parsed))
            {
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, $"参数 {name} 的布尔值非法：{value}");
            }

            return parsed;
        }

        private static int ParseInt(string name, string value)
        {
            if (!int.TryParse(value, out int parsed))
            {
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, $"参数 {name} 的数值非法：{value}");
            }

            return parsed;
        }
    }

    /// <summary>
    /// Applies wildcard-based YAML filtering.
    /// </summary>
    public static class YamlTestCaseFilter
    {
        /// <summary>
        /// Returns true when the file or case name matches the filter.
        /// </summary>
        public static bool Match(string filter, string yamlPath, string caseName = null)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                return true;
            }

            string regexPattern = "^" + Regex.Escape(filter).Replace("\\*", ".*") + "$";
            string fileName = Path.GetFileNameWithoutExtension(yamlPath) ?? string.Empty;
            return Regex.IsMatch(fileName, regexPattern, RegexOptions.IgnoreCase)
                || (!string.IsNullOrWhiteSpace(caseName) && Regex.IsMatch(caseName, regexPattern, RegexOptions.IgnoreCase));
        }
    }

    /// <summary>YAML CLI compatibility facade over the aggregate public Flow owner.</summary>

}
