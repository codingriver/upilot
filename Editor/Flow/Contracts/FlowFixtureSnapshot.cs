using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional read-only projection from the original accepted parent or its verified historical read.</summary>
    public interface IFlowFixtureSnapshotSource
    {
        FlowFixtureSnapshot ReadFixtureSnapshot(string suiteRunId, string operationId);
    }
    public sealed class FlowFixtureSnapshot
    {
        public string SuiteRunId { get; }
        public string OperationId { get; }
        public string CommitId { get; }
        public long Revision { get; }
        public long DeadlineUtcMs { get; }
        public IReadOnlyList<FlowFixtureGroupSnapshot> Groups { get; }
        public FlowFixtureSnapshot(FlowSuiteCheckpointV2 parent)
        {
            if (parent == null || parent.phaseProtocolVersion != FlowFixtureGroup.RuntimeParentProtocolVersion)
                throw new ArgumentException("FLOW_FIXTURE_SNAPSHOT_PARENT_REQUIRED", nameof(parent));
            SuiteRunId = parent.suite.suiteRunId; OperationId = parent.suite.operationId;
            CommitId = parent.commitId; Revision = parent.revision; DeadlineUtcMs = parent.suite.deadlineUtcMs;
            Groups = Array.AsReadOnly(parent.fixtureGroups.Select(group => new FlowFixtureGroupSnapshot(group)).ToArray());
        }
    }
    public sealed class FlowFixtureGroupSnapshot
    {
        public string GroupId { get; }
        public string State { get; }
        public string ActivationId { get; }
        public string SharedStateJson { get; }
        public long SharedStateRevision { get; }
        public string CleanupOutcome { get; }
        public string ErrorCode { get; }
        public long AcquireDeadlineUtcMs { get; }
        public long ReleaseDeadlineUtcMs { get; }
        public IReadOnlyList<string> UnverifiedResourceIds { get; }
        public IReadOnlyList<FlowFixtureResourceSnapshot> Resources { get; }
        public FlowFixtureGroupSnapshot(FlowFixtureGroupCheckpoint group)
        {
            GroupId = group.groupId; State = group.state; SharedStateJson = group.sharedStateJson; SharedStateRevision = group.sharedStateRevision;
            ActivationId = group.runtime.activationId; CleanupOutcome = group.runtime.cleanupOutcome; ErrorCode = group.runtime.errorCode;
            AcquireDeadlineUtcMs = group.runtime.acquireDeadlineUtcMs; ReleaseDeadlineUtcMs = group.runtime.releaseDeadlineUtcMs;
            UnverifiedResourceIds = Array.AsReadOnly(group.runtime.unverifiedResourceIds.ToArray());
            Resources = Array.AsReadOnly(group.runtime.resources.Select(resource => new FlowFixtureResourceSnapshot(resource)).ToArray());
        }
    }
    public sealed class FlowFixtureResourceSnapshot
    {
        public string ResourceId { get; }
        public string Kind { get; }
        public string State { get; }
        public string OwnedFactsJson { get; }
        public string ErrorCode { get; }
        public long DeadlineUtcMs { get; }
        public bool Terminal { get; }
        public bool Verified { get; }
        public FlowFixtureResourceSnapshot(FlowResourceCheckpoint resource)
        {
            ResourceId = resource.resourceId; Kind = resource.kind; State = resource.state; OwnedFactsJson = resource.ownedFactsJson;
            ErrorCode = resource.errorCode; DeadlineUtcMs = resource.deadlineUtcMs; Terminal = resource.terminal; Verified = resource.verified;
        }
    }
}
