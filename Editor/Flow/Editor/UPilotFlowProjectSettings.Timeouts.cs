using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class UPilotFlowProjectSettings
    {
        [Serializable] private sealed class SpecialStepTimeout { public string stepId; public int timeoutMs; }
        [SerializeField] private FlowRuntimeTimeouts _runtimeTimeouts = new();
        [SerializeField] private List<SpecialStepTimeout> _specialStepTimeouts = new();
        public FlowRuntimeTimeouts RuntimeTimeouts
        {
            get => (_runtimeTimeouts ?? new FlowRuntimeTimeouts()).Copy();
            set => _runtimeTimeouts = (value ?? throw new ArgumentNullException(nameof(value))).Copy();
        }
        public Dictionary<string, int> CaptureStepTimeoutOverrides() => (_specialStepTimeouts ?? new())
            .ToDictionary(item => item.stepId, item => item.timeoutMs, StringComparer.Ordinal);
        public void SetStepTimeoutOverride(string id, int milliseconds, int registeredDefaultMs)
        {
            if (string.IsNullOrWhiteSpace(id) || milliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
            _specialStepTimeouts ??= new();
            _specialStepTimeouts.RemoveAll(item => item.stepId == id);
            if (milliseconds != registeredDefaultMs) _specialStepTimeouts.Add(new SpecialStepTimeout { stepId = id, timeoutMs = milliseconds });
        }
    }
}
