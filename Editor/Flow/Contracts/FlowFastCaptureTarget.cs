using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Flow's deliberately small optional color-attachment selector, not a FastCapture target API.</summary>
    public static class FlowFastCaptureTarget
    {
        public static string Normalize(string value)
        {
            if (value == "gameView" || value == "sceneView" || value == "fixtureHost") return value;
            string type = value != null && value.StartsWith("editorWindow:", StringComparison.Ordinal) ? value.Substring(13)
                : value != null && value.StartsWith(":", StringComparison.Ordinal) ? value.Substring(1) : null;
            type = type?.Trim();
            if (string.IsNullOrEmpty(type) || type.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ':'))
                throw new FormatException("FLOW_FASTCAPTURE_TARGET_INVALID: expected gameView, sceneView, fixtureHost or editorWindow:<Full.TypeName>.");
            return "editorWindow:" + type;
        }
        public static bool ExcludedStep(string stepId) => stepId == "upilot.flow.ui.screenshot"
            || stepId == "upilot.flow.failure_snapshot" || stepId == "upilot.capture_snapshot" || stepId == "upilot.fast_capture";
    }

    /// <summary>Optional Unity port. Core owns dispatch intent, identity, deadline and immutable attachment receipts.</summary>
    public interface IFlowOptionalScreenshotHost
    {
        string SubmitOptionalScreenshot(string selector, string path, string runId, string instanceId,
            string contextJson, long deadlineUtcMs, Action requireOriginalOwner);
    }
}
