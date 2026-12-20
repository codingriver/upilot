// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public static partial class UPilotAgentSetup
    {
        private static long _configurationInspectionRevision;
        internal static readonly ConfigurationInspectionTasks SharedConfigurationInspections = new();

        internal sealed class ConfigurationInspectionSnapshot
        {
            internal readonly ConfigurationInspectionInput Input;
            internal readonly ConfigurationInspectionResult Result;

            internal ConfigurationInspectionSnapshot(ConfigurationInspectionInput input, ConfigurationInspectionResult result)
            { Input = input; Result = result; }
        }

        // Requests and continuations belong to the main thread in this Editor domain.
        // Only read-only inspection uses the pool. No window or completed-result cache.
        internal sealed class ConfigurationInspectionTasks
        {
            private Task<ConfigurationInspectionSnapshot> _task;
            private ConfigurationInspectionInput _latestInput;
            private Func<ConfigurationInspectionInput, Task<ConfigurationInspectionResult>> _latestInspector;

            internal Task<ConfigurationInspectionSnapshot> Request(ConfigurationInspectionInput input,
                Func<ConfigurationInspectionInput, Task<ConfigurationInspectionResult>> inspector = null)
            {
                if (input == null) throw new ArgumentNullException(nameof(input));
                _latestInput = input;
                _latestInspector = inspector ?? InspectConfigurationsAsync;
                if (_task != null && !_task.IsCompleted) return _task;
                _task = InspectLatestAsync();
                // Observe faults independently of subscribers, including when all windows close.
                _ = _task.ContinueWith(done => { var observed = done.Exception; },
                    System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return _task;
            }

            private async Task<ConfigurationInspectionSnapshot> InspectLatestAsync()
            {
                while (true)
                {
                    var input = _latestInput;
                    var inspector = _latestInspector;
                    ConfigurationInspectionResult result;
                    try { result = await inspector(input); }
                    catch (OperationCanceledException)
                    {
                        if (!input.Matches(_latestInput)) continue;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.ReportFailure("AGENTS", "[UPilot] Agent 配置后台检查失败；project=" + input.ProjectRoot, ex);
                        if (!input.Matches(_latestInput)) continue;
                        throw;
                    }
                    // Keep only the latest pending input, without overlapping scans.
                    if (!input.Matches(_latestInput)) continue;
                    return new ConfigurationInspectionSnapshot(input, result);
                }
            }
        }
    }
}
