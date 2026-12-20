// SPDX-License-Identifier: MIT
using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // This is an update-task schedule. Service readiness and lifetime remain Manager-owned facts.
    [Serializable]
    internal sealed class UPilotAutoUpdateSchedule
    {
        public bool Enabled;
        public int IntervalMinutes = 60;
        public string ServiceLifetime = "";
        public bool FirstCheckConsumed;
        public long StableSinceMs = -1;
        public long NextCheckAtMs = -1;
        public long Round;

        // Read expensive task/window inventories only at a possible dispatch boundary.
        internal bool MayDispatchAt(long now, int intervalMinutes, string serviceLifetime)
        {
            if (!Enabled || (!string.IsNullOrEmpty(serviceLifetime) && ServiceLifetime != serviceLifetime)) return false;
            return FirstCheckConsumed
                ? IntervalMinutes == intervalMinutes && now >= NextCheckAtMs
                : StableSinceMs >= 0 && now - StableSinceMs >= 10000;
        }

        internal bool Tick(long now, bool enabled, int intervalMinutes, string serviceLifetime,
            bool editorEligible, bool idle, bool running)
        {
            intervalMinutes = Math.Max(1, intervalMinutes);
            if (enabled != Enabled)
            {
                Enabled = enabled;
                FirstCheckConsumed = false;
                StableSinceMs = NextCheckAtMs = -1;
            }
            if (IntervalMinutes != intervalMinutes)
            {
                IntervalMinutes = intervalMinutes;
                if (FirstCheckConsumed) NextCheckAtMs = now + IntervalMs;
            }
            // Empty means authority has not supplied an identity yet, never a new lifetime.
            if (!string.IsNullOrEmpty(serviceLifetime) && ServiceLifetime != serviceLifetime)
            {
                ServiceLifetime = serviceLifetime;
                FirstCheckConsumed = false;
                StableSinceMs = NextCheckAtMs = -1;
            }
            if (!Enabled) return false;
            if (!FirstCheckConsumed)
            {
                if (!editorEligible) { StableSinceMs = -1; return false; }
                if (StableSinceMs < 0) StableSinceMs = now;
                if (now - StableSinceMs < 10000) return false;
                FirstCheckConsumed = true;
                NextCheckAtMs = now + IntervalMs;
            }
            else
            {
                if (now < NextCheckAtMs) return false;
                // Consume every elapsed slot in one step. No catch-up checks after play or a stall.
                NextCheckAtMs += ((now - NextCheckAtMs) / IntervalMs + 1) * IntervalMs;
            }
            ++Round;
            return editorEligible && idle && !running;
        }

        private long IntervalMs => IntervalMinutes * 60000L;
    }

    internal readonly struct UPilotAutoUpdateInputs
    {
        internal readonly bool Enabled, EditorEligible, Idle, Installing;
        internal readonly int IntervalMinutes;
        internal readonly string ServiceLifetime;
        internal UPilotAutoUpdateInputs(bool enabled, int intervalMinutes, string lifetime,
            bool editorEligible, bool idle, bool installing = false)
        {
            Enabled = enabled; IntervalMinutes = intervalMinutes; ServiceLifetime = lifetime ?? "";
            EditorEligible = editorEligible; Idle = idle; Installing = installing;
        }
    }

    // Injectable asynchronous boundary: tests suspend the actual dispatched check, not a stand-in caller.
    internal sealed class UPilotAutoUpdateRunner : IDisposable
    {
        internal readonly UPilotAutoUpdateSchedule Schedule;
        private readonly Func<UPilotAutoUpdateInputs> _read;
        private readonly Func<Func<bool>, CancellationToken, Task> _check;
        private readonly Action<Exception> _failure;
        private readonly Action _scheduleChanged;
        private CancellationTokenSource _cancellation;
        private long _generation;
        private bool _disposed;
        internal Task RunningTask { get; private set; } = Task.CompletedTask;

        internal UPilotAutoUpdateRunner(UPilotAutoUpdateSchedule schedule, Func<UPilotAutoUpdateInputs> read,
            Func<Func<bool>, CancellationToken, Task> check, Action<Exception> failure, Action scheduleChanged = null)
        { Schedule = schedule; _read = read; _check = check; _failure = failure; _scheduleChanged = scheduleChanged; }

        internal void Tick(long now)
        {
            if (_disposed) return;
            var input = _read();
            if (!input.Installing && (!input.Enabled || !input.EditorEligible ||
                (!string.IsNullOrEmpty(input.ServiceLifetime) && input.ServiceLifetime != Schedule.ServiceLifetime)))
                Invalidate();
            var dispatch = Schedule.Tick(now, input.Enabled, input.IntervalMinutes, input.ServiceLifetime,
                input.EditorEligible, input.Idle, !RunningTask.IsCompleted || input.Installing);
            // Save the consumed round before any external callback can request a Domain Reload.
            _scheduleChanged?.Invoke();
            if (!dispatch) return;
            var generation = ++_generation;
            var lifetime = Schedule.ServiceLifetime;
            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            RunningTask = ExecuteAsync(generation, lifetime, cancellation);
        }

        private bool IsCurrent(long generation, string lifetime, CancellationToken token)
        {
            var input = _read();
            // Once admitted, the operation owns its original budget and cleanup, including service stop.
            if (input.Installing) return generation == _generation && !token.IsCancellationRequested;
            return !_disposed && generation == _generation && !token.IsCancellationRequested &&
                input.Enabled && input.EditorEligible && input.ServiceLifetime == lifetime;
        }

        private async Task ExecuteAsync(long generation, string lifetime, CancellationTokenSource cancellation)
        {
            try { await _check(() => IsCurrent(generation, lifetime, cancellation.Token), cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception exception) { _failure(exception); }
            finally
            {
                if (ReferenceEquals(_cancellation, cancellation)) _cancellation = null;
                cancellation.Dispose();
            }
        }

        private void Invalidate()
        {
            if (_cancellation == null || _cancellation.IsCancellationRequested) return;
            ++_generation;
            _cancellation.Cancel();
        }

        // Mode events may enter and leave PlayMode entirely between two Editor updates.
        internal void InvalidateEligibility()
        {
            if (_disposed || _read().Installing) return;
            Invalidate();
            Schedule.StableSinceMs = -1;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_read().Installing) Invalidate();
        }
    }

    [InitializeOnLoad]
    internal static class UPilotAutoUpdateScheduler
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileAutoUpdate = new("UPilot.AutoUpdate.Tick");

        private const string StateKey = "CodingRiver.UPilot.AutoUpdate.Schedule.v1";
        private static UPilotAutoUpdateRunner _runner;
        private static string _saved = "";
        private static (bool, int, string, bool, long, long, long) _savedState;
        private static bool _hasSavedState;
        private static bool _failurePending;

        static UPilotAutoUpdateScheduler()
        {
            if (Application.isBatchMode || !UPilotBridge.IsMainEditorProcess(UPilotBridge.DetermineProcessRole())) return;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            UPilotTimingSettings.Changed += OnSavedPreferenceChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Suspend;
            EditorApplication.quitting += Suspend;
        }

        private static UPilotAutoUpdateInputs Read()
        {
            var settings = UPilotUserPreferences.Current;
            var installing = UPilotAutomaticUpdateOperation.IsInstalling;
            var enabled = settings.AutoUpdateEnabled && UPilotUserPreferences.PathOverride == null;
            if (!enabled || installing)
                return new UPilotAutoUpdateInputs(enabled, settings.AutoUpdateCheckIntervalMinutes,
                    _runner?.Schedule.ServiceLifetime, false, false, installing);
            var lifecycle = UPilotMcpServerManager.Instance.ReadServiceAvailability();
            var eligible = lifecycle.IsReady && UPilotUpdateService.IsAutomaticUpdateEditorEligible();
            var inspectIdle = eligible && _runner != null && _runner.RunningTask.IsCompleted &&
                _runner.Schedule.MayDispatchAt((long)(EditorApplication.timeSinceStartup * 1000),
                    settings.AutoUpdateCheckIntervalMinutes, lifecycle.ServiceLifetime);
            return new UPilotAutoUpdateInputs(enabled, settings.AutoUpdateCheckIntervalMinutes,
                lifecycle.ServiceLifetime, eligible, inspectIdle && UPilotUpdateService.IsAutomaticUpdateIdle());
        }

        private static void Tick()
        {
            using var profile = ProfileAutoUpdate.Auto();
            try
            {
                TickCore();
                if (_failurePending)
                {
                    Logger.CloseDiagnostics(StateKey);
                    _failurePending = false;
                }
            }
            catch (Exception exception) { ReportFailure(exception); }
        }

        private static void TickCore()
        {
            // Test preference scopes never enable production networking or installation.
            if (UPilotUserPreferences.PathOverride != null) return;
            if (_runner != null && !UPilotUserPreferences.Current.AutoUpdateEnabled &&
                !UPilotAutomaticUpdateOperation.IsInstalling && !_runner.Schedule.Enabled && _runner.RunningTask.IsCompleted) return;
            if (_runner == null)
            {
                UPilotAutoUpdateSchedule schedule = null;
                _saved = SessionState.GetString(StateKey, "");
                if (!string.IsNullOrEmpty(_saved))
                {
                    try { schedule = JsonUtility.FromJson<UPilotAutoUpdateSchedule>(_saved); }
                    catch (Exception exception) { ReportFailure(exception); }
                }
                _runner = new UPilotAutoUpdateRunner(schedule ?? new UPilotAutoUpdateSchedule(), Read,
                    (current, token) => UPilotUpdateService.Instance.CheckAndApplyAutomaticUpdateAsync(current, token),
                    ReportFailure, Save);
            }
            _runner.Tick((long)(EditorApplication.timeSinceStartup * 1000));
        }

        private static void Save()
        {
            if (_runner == null) return;
            var schedule = _runner.Schedule;
            var state = (schedule.Enabled, schedule.IntervalMinutes, schedule.ServiceLifetime,
                schedule.FirstCheckConsumed, schedule.StableSinceMs, schedule.NextCheckAtMs, schedule.Round);
            if (_hasSavedState && state.Equals(_savedState)) return;
            var serialized = JsonUtility.ToJson(schedule);
            if (_saved != serialized) SessionState.SetString(StateKey, serialized);
            _savedState = state;
            _hasSavedState = true;
            _saved = serialized;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (_runner == null || UPilotUserPreferences.PathOverride != null) return;
            try { _runner.InvalidateEligibility(); Save(); }
            catch (Exception exception) { ReportFailure(exception); }
        }

        private static void OnSavedPreferenceChanged(string name)
        {
            if (!string.IsNullOrEmpty(name) && name != nameof(UPilotUserPreferences.Snapshot.AutoUpdateEnabled)) return;
            if (_runner == null || UPilotUserPreferences.PathOverride != null || UPilotUserPreferences.Current.AutoUpdateEnabled) return;
            try
            {
                // A saved disable is consumed immediately, even if enabled again before the next update.
                // With disabled input Tick cannot dispatch; an admitted installation keeps its owner.
                _runner.Tick((long)(EditorApplication.timeSinceStartup * 1000));
                Save();
            }
            catch (Exception exception) { ReportFailure(exception); }
        }

        private static void Suspend()
        {
            if (_runner == null) return;
            // Compilation/reload interrupts continuous stability, but never renews the periodic deadline.
            _runner.Schedule.StableSinceMs = -1;
            _runner.Dispose();
            Save();
        }

        private static void ReportFailure(Exception exception)
        {
            _failurePending = true;
            Logger.ReportFailure("AUTOUPDATE", "自动更新调度或检查失败。", exception, StateKey);
        }
    }
}
