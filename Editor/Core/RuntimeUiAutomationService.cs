using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot
{
    /// <summary>Bounded main-thread runtime UI operations. No polling loop, scene creation or mode switching.</summary>
    public static partial class RuntimeUiAutomationService
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileRuntimeUiTick = new("UPilot.Flow.RuntimeUI.Tick");

        internal static readonly string Domain = Guid.NewGuid().ToString("N");
        private static readonly Dictionary<string, IRuntimeUiAutomationAdapter> Adapters =
            new Dictionary<string, IRuntimeUiAutomationAdapter>(StringComparer.Ordinal)
            { { "uitoolkit", new RuntimeUiToolkitAdapter() } };
        private static readonly Dictionary<string, RuntimeUiInputJob> InputJobs = new Dictionary<string, RuntimeUiInputJob>();
        private static long _tick;
        private static RuntimeUiInputJob _dispatchingInput;

        public static RuntimeUiInputJob StartInput(string runId, string instanceId, RuntimeUiBinding binding,
            string text, string mode, long deadlineUtcMs)
        {
            if (string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(instanceId)) throw new ArgumentException("An owned run/item identity is required.");
            if (text == null || text.Length > 4096) throw new ArgumentException("text must contain at most 4096 characters.");
            if (mode != "replace" && mode != "append") throw new ArgumentException("mode must be replace or append.");
            if (deadlineUtcMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                throw Error("RUNTIME_UI_DEADLINE_EXPIRED", "The original input deadline has expired.");
            string key = runId + ":" + instanceId;
            if (InputJobs.ContainsKey(key)) throw Error("RUNTIME_UI_INPUT_ALREADY_STARTED", "The owned input was already started; observe its original job.");
            RequireAction(binding);
            if (!(Adapter(binding.Backend) is IRuntimeUiInputAdapter focus))
                throw Error("RUNTIME_UI_NOT_TEXT_INPUT", "The backend does not support event-based text input.");
            var before = Adapter(binding.Backend).Observe(binding);
            if (!before.hasValue || before.valueType != "string" || !before.hasText)
                throw Error("RUNTIME_UI_NOT_TEXT_INPUT", "The original text input value cannot be observed as a string.");
            var job = new RuntimeUiInputJob { jobId = key, runId = runId, instanceId = instanceId,
                binding = binding, text = text, mode = mode, deadlineUtcMs = deadlineUtcMs, acceptedTick = _tick,
                beforeValue = before.text ?? "", expectedValue = mode == "append" ? (before.text ?? "") + text : text,
                beforeObservation = before, diagnostics = FlowStepDiagnostics.Capture(instanceId),
                executorOwned = FlowEditorModules.Current.ObserveActivity()?.run?.runId == runId };
            InputJobs.Add(key, job); // Own the deferred action before dispatching focus callbacks.
            try { focus.PrepareInput(binding); }
            catch { InputJobs.Remove(key); throw; }
            return job;
        }

        /// <summary>Called by the existing Step service update; this is not another Step scheduler.</summary>
        public static void TickOwnedJobs()
        {
            using var profile = ProfileRuntimeUiTick.Auto();
            _tick++;
            foreach (var job in InputJobs.Values.ToArray())
            {
                if (job.Terminal || job.dispatchStarted || job.acceptedTick >= _tick) continue;
                try
                {
                    if (!HasCurrentExecutorOwner(job)) { CancelInput(job); continue; }
                    CheckInputContinuation(job.binding, job);
                    if (!((IRuntimeUiInputAdapter)Adapter(job.binding.Backend)).IsInputFocused(job.binding)) continue;
                    job.dispatchStarted = true;
                    job.status = "dispatching";
                    _dispatchingInput = job;
                    job.receipt = Adapter(job.binding.Backend).Input(job.binding, job.text, job.mode);
                    // Keep the dispatch receipt even if native length/validation rules reject or rewrite characters.
                    CheckInputContinuation(job.binding, job);
                    var after = Adapter(job.binding.Backend).Observe(job.binding);
                    job.observation = after;
                    job.observedValue = after.text;
                    job.valueVerified = after.hasText && string.Equals(after.text, job.expectedValue, StringComparison.Ordinal);
                    if (!job.valueVerified)
                        throw Error("RUNTIME_UI_INPUT_VALUE_MISMATCH", "The original input's actual value did not match the frozen replacement or append result; events were not replayed.");
                    if (!job.Terminal) job.status = "succeeded";
                }
                catch (Exception ex)
                {
                    job.failure = ex;
                    job.errorCode = ex is RuntimeUiAutomationException failure ? failure.Code : "RUNTIME_UI_INPUT_EXCEPTION";
                    job.errorMessage = ex.Message;
                    job.status = "failed";
                    job.diagnostics.Rethrowing(ex, "Owned runtime UI input failed: " + job.jobId);
                }
                finally { _dispatchingInput = null; }
            }
        }

        public static void CheckInputContinuation(RuntimeUiBinding binding)
        { CheckCommittedPhaseContinuation(); CheckInputContinuation(binding, _dispatchingInput); }
        private static void CheckInputContinuation(RuntimeUiBinding binding, RuntimeUiInputJob job)
        {
            if (job != null && (job.Terminal || !InputJobs.TryGetValue(job.jobId, out var current) || !ReferenceEquals(current, job)))
                throw Error("RUNTIME_UI_INPUT_CANCELED", "The original runtime UI input was canceled.");
            if (job != null && !HasCurrentExecutorOwner(job))
                throw Error("RUNTIME_UI_INPUT_CANCELED", "The owning Step is canceled or no longer executing; further input was stopped.");
            if (job != null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= job.deadlineUtcMs)
                throw Error("RUNTIME_UI_DEADLINE_EXPIRED", "The original runtime UI input deadline expired before further input.");
            RequireAction(binding);
        }

        private static bool HasCurrentExecutorOwner(RuntimeUiInputJob job)
        {
            if (!job.executorOwned) return true;
            var run = FlowEditorModules.Current.ObserveActivity()?.run;
            return run != null && run.runId == job.runId && !run.terminal && run.cursor >= 0 && run.cursor < run.steps.Count
                && run.steps[run.cursor].instanceId == job.instanceId && run.steps[run.cursor].stage == "Executing"
                && !(run.cancelRequested && run.plan.steps[run.cursor].phase == "Normal");
        }

        public static void CancelInput(RuntimeUiInputJob job)
        {
            if (job == null || !InputJobs.TryGetValue(job.jobId, out var current) || !ReferenceEquals(current, job)) return;
            if (!job.Terminal) job.status = "canceled";
            InputJobs.Remove(job.jobId);
            job.text = null;
        }

        public static void ReleaseInput(RuntimeUiInputJob job)
        {
            if (job == null || !InputJobs.TryGetValue(job.jobId, out var current) || !ReferenceEquals(current, job)) return;
            if (!job.Terminal) job.status = "canceled";
            InputJobs.Remove(job.jobId);
            job.text = null;
        }

        public static void InterruptOwnedJobs()
        {
            foreach (var job in InputJobs.Values)
            {
                if (!job.Terminal)
                { job.status = "interrupted"; job.errorCode = "RUNTIME_UI_RELOAD_INTERRUPTED"; }
                job.text = null;
            }
            InputJobs.Clear();
        }

        public static void RegisterAdapter(IRuntimeUiAutomationAdapter adapter)
        {
            if (adapter == null) throw new ArgumentNullException(nameof(adapter));
            if (adapter.Backend != "ugui" && adapter.Backend != "tmp")
                throw new ArgumentException("Optional adapters must declare ugui or tmp.");
            if (Adapters.TryGetValue(adapter.Backend, out var previous) && previous.GetType() != adapter.GetType())
                throw new InvalidOperationException("A different adapter already owns backend " + adapter.Backend + ".");
            Adapters[adapter.Backend] = adapter;
        }

        public static bool IsBackendAvailable(string backend) => backend != null && Adapters.ContainsKey(backend);

        internal static void RequireBackendAvailable(string backend, Func<string, bool> availability = null)
        {
            if (!(availability ?? IsBackendAvailable)(backend))
                throw Error("RUNTIME_UI_BACKEND_UNAVAILABLE", "The requested runtime UI backend is not installed: " + backend + ".");
        }

        public static RuntimeUiBinding Bind(GameObject owner, string backend, string elementName = "")
        {
            RequirePlayMode();
            RequireBackendAvailable(backend);
            if (owner == null || !owner.scene.IsValid() || !owner.scene.isLoaded)
                throw Error("RUNTIME_UI_TARGET_MISSING", "Expected a GameObject in a loaded runtime scene.");
            return Adapter(backend).Bind(owner, elementName ?? "");
        }

        public static RuntimeUiObservation Observe(RuntimeUiBinding binding)
        {
            RequirePlayMode();
            RequireBinding(binding);
            return Adapter(binding.Backend).Observe(binding);
        }

        public static RuntimeUiActionReceipt Click(RuntimeUiBinding binding) => Click(binding, null);

        private static RuntimeUiActionReceipt Click(RuntimeUiBinding binding, Action<RuntimeUiHitSample> deferBeforePointer)
        {
            if (binding == null) RequireAction(binding);
            var previous = binding.ClickEvidence;
            var trace = new RuntimeUiClickEvidence { backend = binding.Backend };
            binding.ClickEvidence = trace;
            try
            {
                var current = ObserveActionTarget(binding);
                if (deferBeforePointer != null && current.CanvasFramePending && trace.admission != null)
                {
                    // Only a committed Flow caller can continue later. No pointer event has run.
                    deferBeforePointer(trace.admission);
                    return null;
                }
                RequireInteractable(current);
                trace.stage = "dispatch";
                return Adapter(binding.Backend).Click(binding);
            }
            catch (RuntimeUiAutomationException error)
            {
                trace.errorCode = error.Code;
                error.ClickEvidence ??= trace;
                throw;
            }
            finally { binding.ClickEvidence = previous; }
        }

        public static RuntimeUiActionReceipt Input(RuntimeUiBinding binding, string text, string mode = "replace")
        {
            if (text == null || text.Length > 4096) throw new ArgumentException("text must contain at most 4096 characters.");
            if (mode != "replace" && mode != "append") throw new ArgumentException("mode must be replace or append.");
            RequireAction(binding);
            return Adapter(binding.Backend).Input(binding, text, mode);
        }

        public static void RequirePlayMode()
        {
            if (!Application.isPlaying || !EditorApplication.isPlaying || EditorApplication.isPaused
                || EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode)
                throw Error("RUNTIME_UI_PLAY_MODE_REQUIRED", "Runtime UI requires stable PlayMode; enter it through an explicit plan Step.");
        }

        internal static void RequireAction(RuntimeUiBinding binding, Action<RuntimeUiObservation> recordObservation = null)
        {
            var observed = ObserveActionTarget(binding);
            recordObservation?.Invoke(observed);
            RequireInteractable(observed);
        }

        private static RuntimeUiObservation ObserveActionTarget(RuntimeUiBinding binding)
        {
            RequirePlayMode();
            UPilotEditorAutomationService.RequireMutationAllowed();
            RequireBinding(binding);
            return Adapter(binding.Backend).Observe(binding);
        }

        private static void RequireInteractable(RuntimeUiObservation observed)
        {
            if (!observed.exists) throw Error("RUNTIME_UI_TARGET_STALE", "The original UI control no longer exists.");
            if (!observed.interactable)
                throw Error("RUNTIME_UI_NOT_INTERACTABLE", "The bound UI control is disabled, hidden, clipped or occluded.");
        }

        private static void RequireBinding(RuntimeUiBinding binding)
        {
            if (binding == null || binding.Domain != Domain)
                throw Error("RUNTIME_UI_TARGET_STALE", "The binding belongs to a different domain or is missing.");
            if (binding.Owner == null || !binding.Owner.scene.IsValid() || !binding.Owner.scene.isLoaded)
                throw Error("RUNTIME_UI_TARGET_STALE", "The bound runtime object was destroyed or unloaded.");
        }

        private static IRuntimeUiAutomationAdapter Adapter(string backend)
        {
            if (backend == null || !Adapters.TryGetValue(backend, out var adapter))
                throw Error("RUNTIME_UI_BACKEND_UNAVAILABLE", "The requested runtime UI backend is not installed: " + backend + ".");
            return adapter;
        }

        public static RuntimeUiAutomationException Error(string code, string message) => new RuntimeUiAutomationException(code, message);
    }
}
