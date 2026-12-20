using System;

namespace CodingRiver.UPilot.Flow
{
    // Persistence DTOs only. These public fields never become a second writable control authority.
    // The parent versioned envelope must commit them together with the sole action records.
    [Serializable]
    public sealed class FlowControlCheckpoint
    {
        public int storageFormatVersion;
        public string planHash, runId, selectionId, caseId, caseActivationId;
        public long revision, nextOrdinal;
        public string phase;
        public bool phaseStarted;
        public string pendingOccurrenceId, pendingPredicateId;
        public FlowControlFrameCheckpoint[] frames;
        public FlowControlAbandonmentCheckpoint[] abandonments;
        // Control format 2 only: immutable timing receipts survive frame removal and Domain Reload.
        public FlowLoopTimingCheckpoint[] loopTimings;
    }

    [Serializable]
    public sealed class FlowLoopTimingCheckpoint
    {
        public string nodeId, activationId, parentLoopActivationId;
        public long startedAtUtcMs, deadlineUtcMs;
    }

    [Serializable]
    public sealed class FlowControlFrameCheckpoint
    {
        public string nodeId, activationId, parentActivationId, stage;
        public int nextChild, selectedBranch, iteration;
        // Present on the wire only in control format 2. Fixed at original loop activation acceptance.
        public long loopStartedAtUtcMs, loopDeadlineUtcMs;
        public long prepareDeadlineUtcMs;
    }

    [Serializable]
    public sealed class FlowControlAbandonmentCheckpoint
    {
        public string phase, reason, detail;
        public FlowControlFrameCheckpoint[] frames;
    }
}
