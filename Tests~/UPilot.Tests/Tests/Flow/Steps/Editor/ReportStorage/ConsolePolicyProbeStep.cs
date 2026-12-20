using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [FlowStep("acceptance.console_policy_probe", Subtitle = "Console policy: measure height and optionally emit diagnostic records")]
    public sealed class ConsolePolicyProbeStep : FlowObjectStepBase
    {
        protected override string[] AllowedModes => new[] { "edit" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Boolean("emitNoise", true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Number("height", required: true);

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (context.Arguments.Property("emitNoise").Boolean())
            {
                Debug.LogError("UPILOT_CONSOLE_PROBE error");
                Debug.LogException(new InvalidOperationException("UPILOT_CONSOLE_PROBE exception")); // Logged, not thrown.
                Debug.unityLogger.Log(LogType.Assert, "UPILOT_CONSOLE_PROBE assert");
            }
            var target = new GameObject("ConsolePolicyProbe") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                target.transform.position = new Vector3(2, 1.25f, 3);
                context.PublishOutput("height", (double)target.transform.position.y);
            }
            finally { UnityEngine.Object.DestroyImmediate(target); }
            Succeed();
        }
    }
}
