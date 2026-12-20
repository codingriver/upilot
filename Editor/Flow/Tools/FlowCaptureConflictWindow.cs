using System;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class FlowCaptureConflictWindow : FlowRunnerConfirmationWindow
    {
        internal static FlowCaptureConflictWindow Open(string text, Func<bool> current) =>
            ShowConfirmation<FlowCaptureConflictWindow>("Console Capture 正被占用", text, "保留采集，不运行", "强制终止此采集并继续", current, new Vector2(490, 300));
    }
}
