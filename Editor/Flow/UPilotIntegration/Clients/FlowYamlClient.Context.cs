using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed class FlowFixtureContext : IDisposable
    {
        public VisualElement Root;
        public EditorWindow ManagedWindow;
        public ElementFinder Finder;
        public FlowRunOptions Options;
        public ScreenshotManager ScreenshotManager;
        public FlowYamlAliasCatalog FlowYamlAliasCatalog;
        public FlowRunController FlowRunController;
        public Dictionary<string, object> SharedBag = new Dictionary<string, object>(StringComparer.Ordinal);
        public CancellationToken CancellationToken;
        public string CaseName;

        public void Dispose()
        {
            // This compatibility context borrows the original owner's resources.
            // Disposing a projection cannot close its Host or dispose its UiSession.
            FlowRunController?.Dispose();
        }
    }
    public sealed class FlowRunController : IDisposable
    {
        private FlowClientBinding _original;

        internal void BindOriginal(FlowClientBinding owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (_original != null && (_original.RunId != owner.RunId || _original.OperationId != owner.OperationId))
                throw new InvalidOperationException("FLOW_CONTROLLER_ORIGINAL_OWNER_CONFLICT");
            if (_original == null) _original = owner;
        }

        private FlowClientBinding Original => _original ?? throw Retired("FlowRunController requires an original accepted Flow owner");
        private static Exception Retired(string entry)
        {
            string message = "FLOW_LEGACY_CONTROL_RETIRED: " + entry + ". Configure and execute a complete Flow plan through its original owner.";
            CodingRiver.UPilot.Logger.LogError("UPilot.Flow", message);
            return new InvalidOperationException(message);
        }

        private FlowClientState ReadState()
        {
            var state = Original.Read();
            if (state?.domain == null) throw Retired("Original state is unavailable; cancellation/pause remain unknown");
            return state;
        }
        private FlowClientControl ReadControl()
        {
            if (ReadState().terminal) return null;
            return Original.ReadControl() ?? throw Retired("Original control snapshot is unavailable");
        }

        public bool IsPaused
        {
            get { var control = ReadControl(); return control?.mode == "Paused" || control?.mode == "PauseRequested"; }
        }
        public bool IsStopped => ReadState().domain.cancelRequested;
        public bool IsPausedForFailure
        {
            get
            {
                var control = ReadControl();
                return (control?.mode == "Paused" || control?.mode == "PauseRequested")
                    && control.lastCommandId?.StartsWith("flow-policy/failure/", StringComparison.Ordinal) == true;
            }
        }
        public string PauseReason => ReadControl()?.mode;
        public string PauseOwner => ReadControl() == null ? null : "original-flow-owner";
        public long PausedAt => ReadControl()?.pausedAtUtcMs ?? 0;
        public long PauseDeadline => ReadControl()?.pauseDeadlineUtcMs ?? 0;
        public string PauseTimeoutPolicy => ReadControl()?.pauseTimeoutPolicy;
        public string PauseToken => ReadControl()?.grantId;
        public void Pause() => Original.Control("Pause");
        public void Pause(string owner, string reason) => Original.Control("Pause");
        public void Resume() => Original.Control("Resume");
        public void StepOnce() => Original.Control("SingleStep");
        public void Stop() => Original.Stop();
        public void Dispose() { /* The read projection owns no execution or resource lease. */ }
    }
}
