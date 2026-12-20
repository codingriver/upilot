using System;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowFixtureSnapshotSource
    {
        private FlowFixtureSnapshot _suiteHistoryFixtureSnapshot;
        private Func<FlowFixtureSnapshot> _suiteHistoryFixtureRead;
        public FlowFixtureSnapshot ReadFixtureSnapshot(string suiteRunId, string operationId)
        {
            RequireOwnerThread();
            if (string.IsNullOrEmpty(suiteRunId) || string.IsNullOrEmpty(operationId)) return null;
            if (_acceptedV2?.suite.suiteRunId == suiteRunId && _acceptedV2.suite.operationId == operationId)
                return ProjectFixtureSnapshot(_acceptedV2);
            var history = _suiteHistoryFixtureSnapshot;
            return history?.SuiteRunId == suiteRunId && history.OperationId == operationId
                && _suiteHistory?.suiteRunId == suiteRunId && _suiteHistory.operationId == operationId
                && _suiteHistory.stage != "LoadingHistory" && _suiteHistory.errorCode != "SUITE_HISTORY_FAILED" ? history : null;
        }
        private static FlowFixtureSnapshot ProjectFixtureSnapshot(FlowSuiteCheckpointV2 parent) =>
            parent?.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion ? new FlowFixtureSnapshot(parent) : null;
    }
}
