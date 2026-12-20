using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowFinalExitStorage
    {
        private bool _v2CancelRequested;
        private string V2SafetyStatus => _v2SafetyCode == "FLOW_FINALLY_TIMEOUT" ? "TimedOut" : "Aborted";
        private void V2RequestCancel()
        {
            RequireControlEntry();
            if (!V2Active || _acceptedV2?.suite.cancelRequested == true) return;
            if (_v2SafetyStop || _v2Failure != null) throw new InvalidOperationException("FLOW_V2_EXECUTION_FROZEN");
            _v2CancelRequested = true;
            // Accepted in execution-local request state even while the original worker owns
            // the only slot. Its real termination/adoption is observed, never replaced.
            if (_suiteStorageWork != null || _callbackActive || _ticking || _acceptedV2 == null) return;
            V2CommitPendingCancel();
        }
        private bool V2CommitPendingCancel()
        {
            if (!_v2CancelRequested || _acceptedV2 == null || _acceptedV2.suite.terminal) return false;
            if (_acceptedV2.suite.cancelRequested) { _v2CancelRequested = false; return false; }
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            candidate.suite.cancelRequested = true; candidate.suite.errorCode = "SUITE_CANCELED";
            candidate.suite.detail = "Cancellation accepted; no subsequent Case will start.";
            if (candidate.activeChild != null)
            { candidate.activeChild.header.cancelRequested = true; V2BeginShutdown(candidate, _clock()); }
            QueueV2Parent(candidate, "Cancel", V2PersistenceDeadline(candidate), evidenceOnly: true,
                adopted: () => _v2CancelRequested = false);
            return true;
        }

        // The only resumable compilation boundary is the last explicit Finally exit.
        // No remaining business action, loop, Case or shared-fixture callback may be revived.
        private static FlowAction V2FinalEditModeExit(FlowPlan plan, FlowSuiteCheckpointV2 parent)
        {
            var suite = parent?.suite;
            var child = parent?.activeChild;
            var run = child?.header;
            if (plan == null || suite == null || run == null || suite.terminal
                || suite.cursor != plan.Suite.Selection.Count - 1 || parent.fixtureGroups?.Length > 0
                || run.finallyFailureAtUtcMs > 0 || run.compilationStartedAtUtcMs > 0 || run.immediateStopRequestedAtUtcMs > 0
                || run.steps.Count == 0 || run.cursor < 0 || run.cursor > run.steps.Count) return null;
            // Once the reducer consumes the exit, the cursor is one past the last record.
            int index = Math.Min(run.cursor, run.steps.Count - 1);
            var record = run.steps[index];
            if (index != run.cursor && record.stage != "Completed") return null;
            var occurrence = child.occurrences.SingleOrDefault(item => item.recordIndex == index);
            var definition = plan.Cases.Single(item => item.CaseId == plan.Suite.Selection[suite.cursor].CaseId);
            // StepGroups expand into sequences. Only follow the last child at every level:
            // a later sibling, branch or loop must never resume under the exit exception.
            var last = (definition.Finally as FlowSequence)?.Children.LastOrDefault();
            while (last is FlowSequence sequence) last = sequence.Children.LastOrDefault();
            var tail = last as FlowAction;
            if (tail?.StepId != "upilot.enter_edit_mode" || occurrence?.nodeId != tail.NodeId
                || occurrence.occurrenceId != record.instanceId || occurrence.phase != "Finally" || occurrence.loopAncestry?.Length > 0
                || record.startedAtUtcMs <= 0 || record.error != null
                || record.stage != "Executing" && record.stage != "Cleaning" && record.stage != "Completed") return null;
            return child.phaseReceipts.Any(item => item.occurrenceId == record.instanceId
                    && item.operation == "editor.mode.exitPlay" && item.state == "Observed")
                && !child.phaseReceipts.Any(item => item.occurrenceId == record.instanceId && item.state != "Observed")
                ? tail : null;
        }

        private static bool V2OnlySuiteReportRemains(FlowSuiteCheckpointV2 parent) =>
            parent?.activeChild == null && parent?.suite?.caseRuns?.Length > 0
            && !(parent.fixtureGroups?.Length > 0) && parent.suite.cursor == parent.suite.caseRuns.Length;

        private bool V2FinalEvidenceWriter => _suiteStorageWork?.v2 is { EvidenceOnly: true, ActionAdmission: false }
            && (V2OnlySuiteReportRemains(_acceptedV2) || V2FinalEditModeExit(_v2Plan, _acceptedV2) != null);

        bool IFlowFinalExitStorage.WritingFinalEvidence => V2FinalEvidenceWriter && !_suiteStorageWork.failed
            && _clock() < _suiteStorageWork.deadline && _v2Failure == null;

        private bool V2CompilationCanWait() => !_v2SafetyStop && _v2Failure == null
            && (V2FinalEditModeExit(_v2Plan, _acceptedV2) != null || V2OnlySuiteReportRemains(_acceptedV2))
            && _acceptedV2.suite.serviceLifecycleId == _host.ServiceLifecycleId
            && _acceptedV2.suite.editorIdentity == _host.EditorIdentity
            && _clock() < V2CurrentDeadline && _clock() < V2PersistenceDeadline(_acceptedV2)
            && (_suiteStorageWork == null || _suiteStorageWork.v2?.Adopted == true || V2FinalEvidenceWriter);

        private static string V2SafetyReason(string code) => code switch
        {
            "FLOW_FINALLY_TIMEOUT" => "Finally 总预算已到，立即停止全部业务回调并跳过剩余 Finally/Cancel/Cleanup；仅保留有界框架报告。",
            "STEP_COMPILATION_STARTED" => "Flow 测试执行期间 Unity 开始脚本编译，当前运行已中止。后续业务步骤和剩余 Finally 将跳过；请检查是否有其他任务修改 C# 脚本或请求编译，等待编译完成并检查本次清理结果后，再决定是否重新运行。",
            "STEP_STOPPED_IMMEDIATELY" => "收到立即停止请求，后续业务步骤和剩余 Finally 将跳过；资源释放结果以报告为准。",
            "FLOW_V2_OWNER_IDENTITY_CHANGED" => "UPilot 服务生命周期或 Unity Editor 身份与本次接纳记录不一致，原运行已失去执行资格；请检查服务重启或 Editor 进程变化。",
            "FLOW_V2_EXECUTOR_EXCEPTION" => "执行器推进计划时发生异常，已停止业务执行；具体原因见此前记录的原始异常及堆栈。",
            "FLOW_FIXTURE_RESTORE_LEASE_UNVERIFIED" => "恢复后无法确认共享夹具仍持有原资源，已停止业务执行；请检查夹具资源和恢复异常。",
            "FLOW_FIXTURE_ORIGINAL_PHASE_DEADLINE_EXPIRED" => "共享夹具原阶段的截止时间已到，无法继续执行；请检查该阶段的阻塞原因和清理结果。",
            "FLOW_ORIGINAL_INVOCATION_DEADLINE_EXPIRED" => "原调用或当前执行阶段的截止时间已到，无法继续执行；请检查当前步骤、存储工作和清理结果。",
            "FLOW_ORIGINAL_INVOCATION_REVOKED" => "原调用授权已撤销，无法继续执行；请检查调用授权和任务归属。",
            "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED" => "原生测试宿主发生故障，尚未验证 Runner 已释放；后续用例不会启动。请检查原任务的原生宿主回执和异常。",
            "SERVICE_HARD_STOP" => "UPilot 服务生命周期已结束，原运行已失去执行资格；资源释放结果以报告为准。",
            _ => "执行器收到安全中止信号，无法继续业务执行。请结合错误码、触发来源和原始异常排查。"
        };

        private bool V2RequestSafetyStop(string code, [System.Runtime.CompilerServices.CallerMemberName] string triggerSource = "")
        {
            RequireControlEntry();
            // A failed restore may retain an original acceptance receipt without ever
            // adopting an execution graph. It has no business callbacks to freeze again.
            if (_acceptedV2 == null && _suiteRecoveryFailed) return false;
            // An acceptance writer can still belong to the next run while the accepted
            // graph is its terminal predecessor. Preserve that pending transaction fence.
            if (!V2Active && _suiteStorageWork?.v2 == null && _suiteStorageWork?.restoreV2 == null) return false;
            if (V2Child?.header.finallyFailureAtUtcMs > 0) return true; // Preserve the first hard Finally fence.
            V2FreezeSafety(code, triggerSource);
            return true;
        }

        private void V2TickSafetyFrozen()
        {
            // This route never invokes a Step method or phase planner. Failure of the original
            // storage receipt/worker remains frozen; it is not bypassed by a cleanup writer.
            string releaseFailure = _acceptedV2.suite.serviceLifecycleId != _host.ServiceLifecycleId
                ? "UPilot 服务生命周期已变化，原运行不再拥有资源修改资格"
                : _acceptedV2.suite.editorIdentity != _host.EditorIdentity
                    ? "Unity Editor 身份已变化，原运行不再拥有资源修改资格"
                    : _suiteStorageDisposed ? "执行器存储已释放，无法继续提交收尾结果"
                    : _clock() >= _v2SafetyReportDeadline ? "原收尾报告截止时间已到，不能继续释放资源或写入报告" : null;
            if (releaseFailure != null)
            {
                if (!_suiteStorageDisposed && _acceptedV2.suite.serviceLifecycleId == _host.ServiceLifecycleId
                    && _acceptedV2.suite.editorIdentity == _host.EditorIdentity)
                { V2TerminateTask(V2Child == null ? "Suite" : "Case", _v2SafetyCode ?? "FLOW_SAFETY_FINALIZATION_TIMEOUT", releaseFailure, V2SafetyStatus); return; }
                _v2Failure = "FLOW_V2_SAFETY_RELEASE_UNVERIFIED";
                _suiteRecoveryFailed = true; _suiteRecoveryError = _v2Failure;
                V2ReportFailure("Flow", "Flow 中止收尾失败：" + releaseFailure
                    + "；剩余资源释放和报告结果均未验证。 " + V2DiagnosticContext(),
                    new InvalidOperationException(_v2Failure), _acceptedV2.suite.suiteRunId, true, synthetic: true);
                return;
            }
            if (V2Child == null)
            {
                // A matched final Case may finish the test under the original hard-stop
                // report budget. The safety fence stays set: no business work is resumed.
                var suite = _acceptedV2.suite;
                if (_v2SafetyCode == "FLOW_FINALLY_TIMEOUT" && suite.cursor == suite.caseRuns.Length
                    && suite.caseRuns.Last().expectedFailureMatched && suite.caseRuns.All(row => SuitePassed(row.status))
                    && V2FixturesCleanupVerified(_acceptedV2))
                {
                    if (suite.stage == "Finalizing" && SuitePassed(suite.status)) { V2TickSuiteFinalization(); return; }
                    var matched = FlowExecutionDraft.Create(_acceptedV2);
                    matched.suite.stage = "Finalizing";
                    matched.suite.status = matched.suite.businessOutcome = suite.caseRuns.Any(row => row.status == "SucceededWithWarnings") ? "SucceededWithWarnings" : "Succeeded";
                    matched.suite.pendingCompletionStatus = matched.suite.pendingCompletionCode = matched.suite.pendingCompletionDetail = "";
                    matched.suite.errorCode = matched.suite.detail = "";
                    matched.suite.cleanupOutcome = matched.suite.caseRuns.All(row => row.expectedFailureMatched || HandoffVerified(row.cleanupOutcome)) ? "Verified" : "Unverified";
                    matched.suite.evidenceOutcome = matched.suite.caseRuns.All(row => row.expectedFailureMatched || HandoffVerified(row.evidenceOutcome)) ? "Verified" : "Unverified";
                    matched.suite.finishedAtUtcMs = _v2SafetyRequestedAt; matched.suite.reportDeadlineUtcMs = _v2SafetyReportDeadline;
                    QueueV2Parent(matched, "SafetySuiteIntent", _v2SafetyReportDeadline, evidenceOnly: true);
                    return;
                }
                if (_acceptedV2.suite.stage == "Finalizing" && _acceptedV2.suite.status == V2SafetyStatus
                    && _acceptedV2.suite.pendingCompletionCode == _v2SafetyCode) { V2TickSuiteFinalization(); return; }
                var stop = FlowExecutionDraft.Create(_acceptedV2);
                stop.suite.cancelRequested = true; stop.suite.pendingCompletionStatus = V2SafetyStatus;
                stop.suite.pendingCompletionCode = _v2SafetyCode;
                stop.suite.pendingCompletionDetail = V2SafetyReason(_v2SafetyCode);
                stop.suite.errorCode = _v2SafetyCode;
                stop.suite.detail = stop.suite.pendingCompletionDetail;
                stop.suite.stage = "Finalizing"; stop.suite.status = V2SafetyStatus;
                stop.suite.businessOutcome = V2SafetyStatus;
                V2FreezeFixtureGroups(stop, _v2SafetyCode);
                stop.suite.cleanupOutcome = _v2SafetyCode != "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED"
                    && V2FixturesCleanupVerified(stop) && !stop.suite.caseRuns.Any(row => row.cleanupOutcome == "Unverified")
                    ? "NotRequired" : "Unverified";
                stop.suite.evidenceOutcome = "Unverified"; stop.suite.finishedAtUtcMs = _v2SafetyRequestedAt;
                stop.suite.reportDeadlineUtcMs = _v2SafetyReportDeadline;
                QueueV2Parent(stop, "SafetySuiteIntent", _v2SafetyReportDeadline, evidenceOnly: true);
                return;
            }
            var header = V2Child.header;
            if (header.compilationStartedAtUtcMs == 0 && header.immediateStopRequestedAtUtcMs == 0)
            {
                var candidate = FlowExecutionDraft.Create(_acceptedV2); var run = candidate.activeChild.header;
                if (_v2SafetyCode == "STEP_COMPILATION_STARTED")
                {
                    run.compilationStartedAtUtcMs = _v2SafetyRequestedAt;
                    run.compilationPhase = V2Occurrence?.phase ?? "";
                    run.compilationInstanceId = V2Record?.instanceId ?? "";
                    run.compilationReportState = "Pending";
                }
                else run.immediateStopRequestedAtUtcMs = _v2SafetyRequestedAt;
                run.finishedAtUtcMs = _v2SafetyRequestedAt; run.status = _v2SafetyCode == "FLOW_FINALLY_TIMEOUT" ? "TimedOut" : "Aborted"; run.terminal = true;
                run.cleanupPending = true; run.stage = "ResourceReleasing";
                run.finalizationDeadlineUtcMs = _v2SafetyReportDeadline; run.reportCommitJson = "";
                run.error ??= new FlowStepError { code = _v2SafetyCode, message = V2SafetyReason(_v2SafetyCode) };
                run.cleanupOutcome = "Pending"; run.evidenceOutcome = "Unverified";
                V2FreezeFixtureGroups(candidate, _v2SafetyCode);
                candidate.suite.cancelRequested = true;
                candidate.suite.pendingCompletionStatus = _v2SafetyCode == "FLOW_FINALLY_TIMEOUT" ? "TimedOut" : "Aborted"; candidate.suite.pendingCompletionCode = _v2SafetyCode;
                candidate.suite.pendingCompletionDetail = V2SafetyReason(_v2SafetyCode);
                foreach (var record in run.steps.Where(item => item.stage != "Completed"))
                {
                    record.stage = "Completed"; record.finishedAtUtcMs = _v2SafetyRequestedAt;
                    record.outcome = _v2SafetyCode == "FLOW_FINALLY_TIMEOUT" ? FlowStepStatus.TimedOut
                        : record.startedAtUtcMs > 0 ? FlowStepStatus.Canceled : FlowStepStatus.Skipped;
                    if (_v2SafetyCode == "FLOW_FINALLY_TIMEOUT")
                        record.error ??= new FlowStepError { code = _v2SafetyCode, message = V2SafetyReason(_v2SafetyCode) };
                    record.cleanupState = _v2SafetyCode == "FLOW_FINALLY_TIMEOUT" ? "SkippedByFinallyFailure" : _v2SafetyCode == "STEP_COMPILATION_STARTED" ? "SkippedByCompilation" : "SkippedByImmediateStop";
                }
                foreach (var phase in candidate.activeChild.phaseReceipts.Where(item => item.state == "IntentCommitted")) phase.state = "Unknown";
                foreach (var resource in candidate.activeChild.resourceReceipts.Where(item => item.state == "IntentCommitted"
                    && (item.kind == "UnityTestRun" || item.operation != "Release" && item.operation != "Verify" && item.operation != "Observe"))) resource.state = "Unknown";
                if (run.steps.Count > 0) V2CloseLogInterval(candidate, Math.Min(run.cursor, run.steps.Count - 1));
                QueueV2Parent(candidate, "SafetyIntent", _v2SafetyReportDeadline, evidenceOnly: true);
                return;
            }
            if (header.stage == "Completed") { V2ArchiveCase(); return; }
            if (_clock() < _v2SafetyDeadline)
            {
                if (V2QueueOwnedReleases(_v2SafetyDeadline)) return;
                if (V2TickResources()) return;
            }
            V2TickCaseFinalization(safetyFailure: true);
        }
    }
}
