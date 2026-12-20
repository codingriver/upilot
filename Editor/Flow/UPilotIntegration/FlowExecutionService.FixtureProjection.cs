using System;
using System.Linq;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] internal sealed class FixtureSnapshotResult
        {
            public string suiteRunId, operationId, commitId;
            public long revision, deadlineUtcMs;
            public FixtureGroupResult[] groups;
        }
        [Serializable] internal sealed class FixtureGroupResult
        {
            public string groupId, state, activationId, sharedStateJson, cleanupOutcome, errorCode;
            public long sharedStateRevision, acquireDeadlineUtcMs, releaseDeadlineUtcMs;
            public string[] unverifiedResourceIds;
            public FixtureResourceResult[] resources;
        }
        [Serializable] internal sealed class FixtureResourceResult
        {
            public string resourceId, kind, state, ownedFactsJson, errorCode;
            public long deadlineUtcMs;
            public bool terminal, verified;
        }
        private static SuiteStateResult AttachFixtureSnapshot(SuiteStateResult result)
        {
            var snapshot = s_executor.ReadFixtureSnapshot(result.suiteRunId, result.operationId);
            if (snapshot == null) return result;
            result.fixtures = new FixtureSnapshotResult { suiteRunId = snapshot.SuiteRunId, operationId = snapshot.OperationId,
                commitId = snapshot.CommitId, revision = snapshot.Revision, deadlineUtcMs = snapshot.DeadlineUtcMs,
                groups = snapshot.Groups.Select(group => new FixtureGroupResult { groupId = group.GroupId, state = group.State,
                    activationId = group.ActivationId, sharedStateJson = group.SharedStateJson, sharedStateRevision = group.SharedStateRevision,
                    cleanupOutcome = group.CleanupOutcome, errorCode = group.ErrorCode, acquireDeadlineUtcMs = group.AcquireDeadlineUtcMs,
                    releaseDeadlineUtcMs = group.ReleaseDeadlineUtcMs, unverifiedResourceIds = group.UnverifiedResourceIds.ToArray(),
                    resources = group.Resources.Select(resource => new FixtureResourceResult { resourceId = resource.ResourceId, kind = resource.Kind,
                        state = resource.State, ownedFactsJson = resource.OwnedFactsJson, errorCode = resource.ErrorCode,
                        deadlineUtcMs = resource.DeadlineUtcMs, terminal = resource.Terminal, verified = resource.Verified }).ToArray() }).ToArray() };
            result.unresolvedResources = result.unresolvedResources.Concat(snapshot.Groups.SelectMany(group => group.UnverifiedResourceIds))
                .Distinct(StringComparer.Ordinal).ToArray();
            return result;
        }
    }
}
