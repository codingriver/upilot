// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot
{
    public sealed class EditorWorkSnapshot
    {
        public readonly bool Known, Busy;
        public readonly string Reason;
        public EditorWorkSnapshot(bool known, bool busy, string reason)
        { Known = known; Busy = busy; Reason = reason ?? ""; }
    }

    /// <summary>Read existing business owners only. The caller accepts work in the same main-thread turn.</summary>
    public static class UPilotEditorWorkAdmission
    {
        /// <summary>Immutable proof captured by the original executing callback; never serialized from a request.</summary>
        public sealed class FlowWorkAuthorization
        {
            private readonly string _runId;
            private readonly Action _guard;
            private readonly long _acceptedTimestamp, _remainingMilliseconds;
            internal FlowWorkAuthorization(string runId, Action guard, long remainingMilliseconds)
            {
                _runId = runId; _guard = guard; _remainingMilliseconds = remainingMilliseconds;
                _acceptedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            public long RemainingMilliseconds
            {
                get
                {
                    UPilotEditorExtensions.RequireMainThread(); _guard();
                    return Math.Max(0, _remainingMilliseconds - (long)((System.Diagnostics.Stopwatch.GetTimestamp()
                        - _acceptedTimestamp) * 1000d / System.Diagnostics.Stopwatch.Frequency));
                }
            }
            public EditorWorkSnapshot ObserveHostWork()
            {
                UPilotEditorExtensions.RequireMainThread();
                _guard();
                return UPilotBridge.ObserveExistingBusinessWork(_runId);
            }
            public void RequireNoOtherHostWork()
            {
                var work = ObserveHostWork();
                if (!work.Known || work.Busy) throw new InvalidOperationException("FLOW_PLUGIN_HOST_BUSY: " + work.Reason);
            }
        }

        public static FlowWorkAuthorization CaptureFlowAuthorization(string runId, string instanceId)
        {
            var work = ObserveHostWorkForFlow(runId, instanceId);
            if (!work.Known || work.Busy) throw new InvalidOperationException("FLOW_PLUGIN_HOST_BUSY: " + work.Reason);
            var source = (Flow.IFlowPluginAdmissionSource)Flow.FlowEditorModules.Current;
            return new FlowWorkAuthorization(runId, CaptureFlowOwner(runId, instanceId),
                source.RemainingPluginMilliseconds(runId, instanceId));
        }

        /// <summary>Only an accepted executing Step may exclude its own Flow occupancy. Wire IDs alone cannot authorize it.</summary>
        public static EditorWorkSnapshot ObserveHostWorkForFlow(string runId, string instanceId)
        {
            UPilotEditorExtensions.RequireMainThread();
            if (!(Flow.FlowEditorModules.Current is Flow.IFlowPluginAdmissionSource source))
                return new EditorWorkSnapshot(false, true, "flow-plugin:admission-unavailable");
            string authorizedRun = source.RequirePluginCallback(runId, instanceId);
            return UPilotBridge.ObserveExistingBusinessWork(authorizedRun);
        }

        public static Action CaptureFlowOwner(string runId, string instanceId)
        {
            UPilotEditorExtensions.RequireMainThread();
            if (!(Flow.FlowEditorModules.Current is Flow.IFlowPluginAdmissionSource source))
                throw new InvalidOperationException("FLOW_PLUGIN_ADMISSION_UNAVAILABLE");
            return source.CapturePluginOwner(runId, instanceId);
        }

        /// <summary>Capture only inside the original executing callback; use solely for its already owned resources.</summary>
        public static Action CaptureFlowResourceRelease(string runId, string instanceId)
        {
            UPilotEditorExtensions.RequireMainThread();
            if (!(Flow.FlowEditorModules.Current is Flow.IFlowPluginAdmissionSource source))
                throw new InvalidOperationException("FLOW_PLUGIN_ADMISSION_UNAVAILABLE");
            return source.CapturePluginResourceRelease(runId, instanceId);
        }

        public static EditorWorkSnapshot ObserveHostWork()
        {
            UPilotEditorExtensions.RequireMainThread();
            try { return UPilotBridge.ObserveExistingBusinessWork(); }
            catch (Exception error)
            {
                Logger.ReportFailure("EditorExtension", "观察现有 Editor 业务占用失败。", error, "editor-extension-host-observe");
                return new EditorWorkSnapshot(false, true, "host-work:unknown");
            }
        }
    }
}
