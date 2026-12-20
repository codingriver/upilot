using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowWindowSnapshotArguments
    {
        [Serializable] private sealed class Options
        {
            public SnapshotCapturePayload capture;
            public bool required = true;
        }
        internal static EditorWindow ExactFixtureHost(string runId, string instanceId, string contextJson)
        {
            return FlowStepServices.Current.ResolveReadyFlowUiHost(runId, instanceId, contextJson);
        }
        internal static string Create(EditorWindow window, string targetId)
        {
            if (window == null) throw new InvalidOperationException("FLOW_SCREENSHOT_TARGET_UNAVAILABLE");
            return JsonUtility.ToJson(new Options { capture = new SnapshotCapturePayload {
                targets = new[] { new SnapshotTargetRequestPayload { targetId = targetId, kind = "editorWindow",
                    instanceId = UPilotEntityIds.ToWireId(window).ToString(CultureInfo.InvariantCulture), fullTypeName = window.GetType().FullName } },
                channels = new[] { "color" }, syncMode = "sameFrame", completionPolicy = "allOrNothing",
                capturePolicy = new SnapshotCapturePolicyPayload { requireVerifiedPixels = true, allowFallback = false,
                    allowOcclusionSensitive = false, allowStaleFrame = false }
            } });
        }
    }
}
