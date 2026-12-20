using System.Collections.Generic;
namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only immutable accepted plan from the existing execution owner.</summary>
    public interface IFlowPlanSnapshotSource
    {
        FlowPlan ReadAcceptedPlan();
    }
    /// <summary>Immutable coordinates of actually dispatched occurrences in one current Case.</summary>
    public sealed class FlowOccurrenceSnapshot
    {
        public string NodeId { get; }
        public string InstanceId { get; }
        public int RecordIndex { get; }
        public FlowOccurrenceSnapshot(string nodeId, string instanceId, int recordIndex)
        { NodeId = nodeId; InstanceId = instanceId; RecordIndex = recordIndex; }
    }
    public interface IFlowOccurrenceSnapshotSource
    {
        IReadOnlyList<FlowOccurrenceSnapshot> ReadCurrentCaseOccurrences(string runId, string operationId);
    }

    internal sealed class FlowActiveStepDisplay
    {
        internal readonly string RunId, InstanceId, SuiteTitle, TestTitle, StepTitle;
        internal readonly int SuiteNumber, SuiteCount, TestNumber, TestCount, StepNumber;
        internal readonly long SuiteStartedAtUtcMs, StepStartedAtUtcMs;

        internal FlowActiveStepDisplay(string runId, string instanceId, string suiteTitle, int suiteNumber,
            int suiteCount, string testTitle, int testNumber, int testCount, string stepTitle, int stepNumber,
            long suiteStartedAtUtcMs, long stepStartedAtUtcMs)
        {
            RunId = runId;
            InstanceId = instanceId;
            SuiteTitle = suiteTitle;
            SuiteNumber = suiteNumber;
            SuiteCount = suiteCount;
            TestTitle = testTitle;
            TestNumber = testNumber;
            TestCount = testCount;
            StepTitle = stepTitle;
            StepNumber = stepNumber;
            SuiteStartedAtUtcMs = suiteStartedAtUtcMs;
            StepStartedAtUtcMs = stepStartedAtUtcMs;
        }
    }

    internal interface IFlowActiveStepDisplaySource
    {
        // Null means idle. Return the same snapshot while the same Case occurrence is active.
        FlowActiveStepDisplay ReadActiveStepForDisplay(FlowActiveStepDisplay previous);
    }
}
