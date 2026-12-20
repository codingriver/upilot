using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace CodingRiver.UPilot
{
    /// <summary>Schedules file maintenance only; execution owners supply read-only protection facts.</summary>
    [InitializeOnLoad]
    public static class UPilotOutputMaintenance
    {
        // Unknown Flow initialization must preserve its current predecessor and all referenced evidence.
        public static Func<string[]> FlowProtectedPaths { private get; set; }
        public static event Func<string[]> AdditionalProtectedPaths;
        private static Task _sweep;
        private static CancellationTokenSource _sweepLifetime;
        private static bool _stopping;
        private static double _nextSweep;

        static UPilotOutputMaintenance()
        {
            UPilotOutputRetention.ReportFailure = (operation, error) =>
                Logger.ReportFailure("OUTPUT", operation, error, scope: operation);
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            EditorApplication.update += Update;
        }

        private static void Stop()
        {
            _stopping = true;
            EditorApplication.update -= Update;
            _sweepLifetime?.Cancel(); // Never join a disk worker during domain teardown.
        }

        public static void Complete(string owner, long completedAtUtcMs, string[] directories = null, string[] files = null)
        {
            string project = UPilotProjectConfig.ProjectRoot;
            // Take detached inventories before dispatch. No Unity access or main-thread waits in the worker.
            string[] ownedDirectories = directories?.ToArray();
            string[] ownedFiles = files?.ToArray();
            _ = Task.Run(() => UPilotOutputRetention.Complete(project, owner, completedAtUtcMs, ownedDirectories, ownedFiles));
        }

        internal static string[] ProtectionSnapshot()
        {
            string project = UPilotProjectConfig.ProjectRoot;
            var paths = new List<string>();
            paths.AddRange(FlowProtectedPaths == null ? new[] { UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project) } : FlowProtectedPaths());
            if (AdditionalProtectedPaths != null)
                foreach (Func<string[]> provider in AdditionalProtectedPaths.GetInvocationList()) paths.AddRange(provider());
            return paths.Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => UPilotOutputPaths.Resolve(path, project)).Distinct().ToArray();
        }

        private static void Update()
        {
            if (_stopping || EditorApplication.timeSinceStartup < _nextSweep || _sweep != null && !_sweep.IsCompleted) return;
            _nextSweep = EditorApplication.timeSinceStartup + UPilotOutputPaths.SweepIntervalSeconds;
            try
            {
                string project = UPilotProjectConfig.ProjectRoot;
                int days = UPilotOutputsConfig.Normalize(UPilotProjectConfig.Current.outputs?.retentionDays ?? UPilotOutputPaths.DefaultRetentionDays);
                string[] snapshot = ProtectionSnapshot();
                _sweepLifetime?.Dispose(); // The previous task has already finished.
                _sweepLifetime = new CancellationTokenSource();
                var token = _sweepLifetime.Token;
                _sweep = Task.Run(() => {
                    try
                    {
                        UPilotOutputRetention.Sweep(project, DateTimeOffset.Now, days, snapshot,
                            UPilotOutputPaths.ExpirableRoots, UPilotOutputPaths.SweepBudgetSeconds, token);
                    }
                    catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
                    { throw; } // Preserve the canceled task state.
                    catch (Exception error) when (!(error is ThreadAbortException && token.IsCancellationRequested))
                    { Logger.ReportFailure("OUTPUT", "Sweep completed outputs", error, scope: "output-sweep"); }
                }, token);
            }
            catch (Exception error) { Logger.ReportFailure("OUTPUT", "Read output protection snapshot", error, scope: "output-snapshot"); }
        }
    }
}
