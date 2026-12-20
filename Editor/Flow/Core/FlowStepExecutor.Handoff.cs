using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowHandoffDiagnostics
    {
        // An input to the original parent transaction, never a runner, lifetime or retry owner.
        private sealed class HandoffPredecessor
        {
            internal string RawFence, ServiceId, EditorId, ProjectRoot;
            internal FlowSuiteCheckpointV2 V2;
            internal FlowCheckpointFileSnapshot AcceptedBytes;
            internal FlowTaskTerminationReceipt Termination;
        }

        private static bool HandoffVerified(string outcome) => outcome == "Verified" || outcome == "NotRequired";

        public FlowHandoffDiagnostic GetHandoffDiagnostic()
        {
            RequireOwnerThread();
            if (_acceptedV2 == null) return null;
            var diagnostic = FlowHandoffTerminalChecks.Assess(_acceptedV2?.suite ?? _suite,
                _acceptedV2?.commitId, _acceptedV2?.revision ?? 0);
            string blocker = _acceptedV2.suite.terminal ? ExecutorOwnsFailure(_acceptedV2.suite.errorCode)
                ? _acceptedV2.suite.errorCode : V2FixtureExecutionBlocker(_acceptedV2) : "";
            if (!string.IsNullOrEmpty(blocker))
            {
                diagnostic.executionSafetySatisfied = false; diagnostic.blocksSuccessor = true;
                diagnostic.terminalChecksSatisfied = false; diagnostic.issueCount++;
                diagnostic.code = ExecutorOwnsFailure(blocker) ? blocker : "FLOW_EXECUTOR_FIXTURE_NOT_ISOLATED";
                diagnostic.issues = diagnostic.issues.Concat(new[] { new FlowHandoffIssue { category = "ExecutionSafety",
                    code = diagnostic.code, field = "fixtureGroups", actual = blocker, expected = "owned resources released or isolated" } }).ToArray();
                diagnostic.detail = FlowHandoffTerminalChecks.Describe(diagnostic);
            }
            return diagnostic;
        }

        private HandoffPredecessor CaptureHandoffPredecessor()
        {
            RequireControlEntry(); RequireExecutionEligibility();
            if (Busy || _callbackActive || _suiteStorageWork != null)
                throw new InvalidOperationException("STEP_EXECUTOR_BUSY");
            string raw = _host.GetSessionString(SuiteFenceKey, "");
            if (_acceptedV2 == null)
            {
                if (!string.IsNullOrEmpty(raw)) throw new InvalidOperationException("FLOW_V2_EXISTING_FENCE_REQUIRES_RESTORE");
                return null;
            }
            if (_storageFailed || _suiteRecoveryFailed || _suiteRecoveryPending || _v2Failure != null
                || _v2UnverifiedNativeWork != null || _v2RestoreReconciliationPending)
                throw new InvalidOperationException("FLOW_HANDOFF_PREDECESSOR_UNVERIFIED");
            var predecessor = new HandoffPredecessor { RawFence = raw, ServiceId = _host.ServiceLifecycleId,
                EditorId = _host.EditorIdentity, ProjectRoot = _host.ProjectRoot,
                V2 = FlowExecutionDraft.Create(_acceptedV2), AcceptedBytes = _v2AcceptedBytes, Termination = _v2LastFence?.taskTermination };
            var suite = predecessor.V2.suite;
            RequireHandoffSuiteTerminal(suite, predecessor.V2?.commitId, predecessor.V2?.revision ?? 0);
            if (suite.serviceLifecycleId != predecessor.ServiceId || suite.editorIdentity != predecessor.EditorId)
                throw new InvalidOperationException("FLOW_HANDOFF_PREDECESSOR_OWNER_CHANGED");
            if (GetHandoffDiagnostic()?.blocksSuccessor == true)
                throw new FlowHandoffRejectedException(GetHandoffDiagnostic());
            bool terminated = _v2LastFence?.taskTermination != null;
            bool isolatedReport = _v2LastFence?.taskTermination?.writerIsolation == "RevokedBeforePermit";
            if (predecessor.V2.activeChild != null || predecessor.AcceptedBytes == null || !predecessor.AcceptedBytes.Exists
                || _v2LastFence == null || !isolatedReport && _v2LastFence.storagePending || !terminated && _v2LastFence.storageFailed
                || !_v2LastFence.prepareDispatched || !terminated && (!_v2LastFence.writePermitted || !_v2LastFence.writeDispatched)
                || string.IsNullOrWhiteSpace(_v2LastFence.workerIdentity) || !isolatedReport && string.IsNullOrWhiteSpace(_v2LastFence.terminationReceiptId)
                || (_v2LastFence.taskTermination?.observedCommitId ?? _v2LastFence.commitId) != predecessor.V2.commitId
                || (_v2LastFence.taskTermination?.observedRevision ?? _v2LastFence.revision) != predecessor.V2.revision
                || _v2LastFence.suiteRunId != suite.suiteRunId || _v2LastFence.operationId != suite.operationId
                || _v2LastFence.serviceLifecycleId != suite.serviceLifecycleId || _v2LastFence.editorIdentity != suite.editorIdentity
                || _v2LastFence.planHash != suite.planHash || _v2LastFence.storePath != Path.GetFullPath(_suiteStoragePath)
                || !predecessor.AcceptedBytes.IsJournal && ((_v2LastFence.taskTermination?.observedSha256 ?? _v2LastFence.preparedSha256) != predecessor.AcceptedBytes.Sha256
                || (_v2LastFence.taskTermination?.observedByteCount ?? _v2LastFence.preparedByteCount) != predecessor.AcceptedBytes.ByteCount)
                || V2Host.EncodeV2SessionFence(_v2LastFence) != raw)
                throw new InvalidOperationException("FLOW_HANDOFF_WRITER_TERMINATION_UNVERIFIED");
            RequireHandoffFenceCurrent(predecessor);
            return predecessor;
        }

        private static void RequireHandoffSuiteTerminal(FlowStepSuiteRun suite, string commitId = null, long revision = 0)
        {
            var diagnostic = FlowHandoffTerminalChecks.Assess(suite, commitId, revision);
            if (diagnostic.blocksSuccessor) throw new FlowHandoffRejectedException(diagnostic);
        }

        private void RequireHandoffFenceCurrent(HandoffPredecessor predecessor)
        {
            if (_host.GetSessionString(SuiteFenceKey, "") != predecessor.RawFence)
                throw new InvalidDataException("FLOW_HANDOFF_SESSION_PREDECESSOR_CHANGED");
        }

        // Invoked by the existing original storage worker before its Prepare/Permit/Write.
        private void VerifyHandoffPredecessor(HandoffPredecessor predecessor, FlowCheckpointFileSnapshot bytes, Action guard)
        {
            guard();
            var suite = predecessor.V2.suite;
            RequireHandoffSuiteTerminal(suite, predecessor.V2?.commitId, predecessor.V2?.revision ?? 0);
            if (!bytes.Exists) throw new InvalidDataException("FLOW_HANDOFF_PARENT_MISSING");
            if (!bytes.IsJournal && !predecessor.AcceptedBytes.Matches(bytes)) throw new InvalidDataException("FLOW_HANDOFF_PARENT_BYTES_CHANGED");
            var actual = bytes.IsJournal ? predecessor.V2 : bytes.Decode(predecessor.ProjectRoot, guard);
            if (actual.commitId != predecessor.V2.commitId || actual.suite.suiteRunId != suite.suiteRunId || !actual.suite.terminal && predecessor.Termination == null)
                throw new InvalidDataException("FLOW_HANDOFF_PARENT_IDENTITY_CHANGED");
            // The current checkpoint and writer fence remain authoritative. Historical
            // report hashes and successful business cleanup are not admission requirements.
            foreach (var row in suite.caseRuns.Take(suite.cursor))
            {
                guard();
                string blocker = row.executionBlocker;
                if (blocker == null)
                {
                    string path = Path.Combine(_suiteStoragePath + ".history", suite.suiteRunId, row.runId + ".json");
                    var archived = new FlowCheckpointFileStore(path).Read(guard).Decode(predecessor.ProjectRoot, guard);
                    if (archived.suite.suiteRunId != suite.suiteRunId || archived.activeChild?.header.runId != row.runId)
                        throw new InvalidDataException("FLOW_HANDOFF_CASE_ARCHIVE_IDENTITY");
                    blocker = V2ChildExecutionBlocker(archived.activeChild);
                }
                if (!string.IsNullOrEmpty(blocker)) throw new InvalidOperationException(blocker);
            }
            // Byte-preserving evidence, including the raw original Session predecessor. No old
            // file is deleted and no historical execution is restored or replayed.
            if (bytes.IsJournal) return; // The original append-only journal is already retained.
            string history = Path.Combine(_suiteStoragePath + ".handoffs", suite.suiteRunId, bytes.Sha256);
            FlowV2ReportFiles.Write(history + ".json", "handoffPredecessor",
                new UTF8Encoding(false, true).GetString(bytes.GetBytes()), predecessor.ProjectRoot, bytes.Sha256, guard);
            FlowV2ReportFiles.Write(history + ".session.json", "handoffSession", predecessor.RawFence,
                predecessor.ProjectRoot, bytes.Sha256, guard);
            guard();
        }

        private bool RequestPendingHandoffCancel()
        {
            var work = _suiteStorageWork;
            var transaction = work?.v2;
            if (transaction == null || _v2StartReceipt?.Status != FlowStartStatus.PendingAcceptance
                || work.phase != "Acceptance") return false;
            // Persist once in the same original operation/Session before acknowledging cancel.
            // The actual Prepare/Permit/Write remains single-dispatch and cannot be recalled.
            try
            {
                RequireV2FenceRaw(transaction.ExpectedFenceRaw);
                if (work.failed || _clock() >= transaction.Deadline || Volatile.Read(ref transaction.Revoked) != 0)
                    throw new InvalidOperationException("FLOW_ACCEPTANCE_CANCEL_OWNER_REVOKED");
                if (transaction.Fence.acceptanceCancel == null)
                {
                    transaction.Fence.acceptanceCancel = new FlowAcceptanceCancelIntent {
                        intentId = Guid.NewGuid().ToString("N"), suiteRunId = transaction.Fence.suiteRunId,
                        operationId = transaction.Fence.operationId, commitId = work.commitId,
                        deadlineUtcMs = transaction.Deadline, requestedAtUtcMs = _clock() };
                    SaveV2Fence(transaction.Fence, transaction.ExpectedFenceRaw);
                    transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                }
                _v2CancelRequested = true;
            }
            catch (Exception error) { if (!work.failed) FailV2Storage(work, error); }
            return true;
        }
    }
}
