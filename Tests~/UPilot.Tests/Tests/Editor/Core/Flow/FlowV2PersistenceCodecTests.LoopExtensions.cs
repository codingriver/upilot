using System;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2PersistenceCodecTests
    {
        private static FlowSuiteCheckpointV2 LoopDocument(int format)
        {
            var value = Document(); var control = value.activeChild.control;
            control.storageFormatVersion = format;
            control.frames = new[] { new FlowControlFrameCheckpoint {
                nodeId = "loop", activationId = "original-loop", parentActivationId = "original-case", stage = "LoopPredicate",
                selectedBranch = -1, loopStartedAtUtcMs = format == 2 ? 1000 : 0,
                loopDeadlineUtcMs = format == 2 ? 2000 : 0,
            } };
            if (format == 2) control.loopTimings = new[] { new FlowLoopTimingCheckpoint {
                nodeId = "loop", activationId = "original-loop", parentLoopActivationId = "", startedAtUtcMs = 1000, deadlineUtcMs = 2000,
            } };
            return value;
        }












    }
}
