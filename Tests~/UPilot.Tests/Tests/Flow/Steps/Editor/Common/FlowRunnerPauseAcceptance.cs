#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    public static class FlowRunnerPauseAcceptance
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        private static readonly Type SnapshotType = typeof(FlowExecutionService).GetNestedType("CurrentSnapshot", Flags);
        private static object _fixture;
        private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Flags).GetValue(target);
        private static void Set(object target, string name, object value) => target.GetType().GetField(name, Flags).SetValue(target, value);
        private static object WindowCall(FlowManagementWindow window, string name, params object[] args) =>
            typeof(FlowManagementWindow).GetMethod(name, Flags).Invoke(window, args);
        private static object Current() => typeof(FlowExecutionService).GetMethod("GetCurrentSnapshot", Flags).Invoke(null, null);
        private static Func<T> FixtureReader<T>() => () => (T)_fixture;
        private static void Require(bool condition, string detail)
        { if (!condition) throw new InvalidOperationException("FLOW_RUNNER_PAUSE_CONTRACT: " + detail); }

        private static object Fixture(string suiteId, string pauseId)
        {
            var snapshot = Activator.CreateInstance(SnapshotType);
            var suite = new FlowStepSuiteRun { suiteRunId = suiteId, operationId = "fixture-operation", status = "Running",
                caseRuns = new[] { new FlowStepSuiteCaseResult { caseId = "pause-case", runId = "fixture-case", status = "Running" } } };
            var run = new FlowStepRun { runId = "fixture-case", operationId = suite.operationId, status = "Running",
                steps = new List<FlowStepRecord> { new FlowStepRecord { instanceId = "fixture-case/0", stage = "Completed",
                    outcome = FlowStepStatus.Failed, error = new FlowStepError { code = "EXPECTED_FAILURE", message = "fixture failure" } } } };
            Set(snapshot, "initialized", true); Set(snapshot, "busy", true); Set(snapshot, "suite", suite); Set(snapshot, "run", run);
            SetControl(snapshot, "Paused", pauseId, "Pause");
            return snapshot;
        }

        private static void SetControl(object snapshot, string mode, string command, string kind)
        {
            Set(snapshot, "control", new FlowControlSnapshot(new FlowSuiteCheckpointV2 {
                suite = Field<FlowStepSuiteRun>(snapshot, "suite"), commitId = "fixture-commit", revision = 1,
                pause = new FlowPauseCheckpoint { mode = mode, commands = new[] {
                    new FlowControlCommandCheckpoint { commandId = command, kind = kind } } }
            }));
        }

        internal static void VerifyContracts()
        {
            var window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            try
            {
                int resumes = 0, cancels = 0;
                string command = "";
                _fixture = Fixture("fixture-suite", "flow-policy/failure/fixture-case/0");
                Set(window, "ReadCurrent", typeof(FlowRunnerPauseAcceptance).GetMethod(nameof(FixtureReader), Flags)
                    .MakeGenericMethod(SnapshotType).Invoke(null, null));
                Set(window, "SubmitControl", new Func<string, string, string, string, string>((id, operation, receipt, kind) => {
                    Require(id == "fixture-suite" && operation == "fixture-operation" && kind == "Resume", "exact original control target");
                    resumes++; command = receipt; return "{\"pendingCommit\":true}";
                }));
                Set(window, "SubmitCancel", new Func<string, string, string>((id, operation) => {
                    Require(id == "fixture-suite" && operation == "fixture-operation", "exact original cancel target");
                    cancels++; return "{}";
                }));
                var status = (GUIContent)WindowCall(null, "ExecutionStatusContent", _fixture);
                Require(status.text.Contains("失败暂停") && status.tooltip.Contains("Finally") && status.tooltip.Contains("EXPECTED_FAILURE"), "visible pause and cause");
                WindowCall(window, "ResumeExecution", _fixture);
                WindowCall(window, "ResumeExecution", _fixture);
                Require(resumes == 1 && (bool)WindowCall(window, "ResumePending", _fixture), "queued receipt prevents double dispatch");
                Require(((GUIContent)WindowCall(null, "ExecutionStatusContent", _fixture)).text.Contains("暂停"), "queued request is not a resumed state");
                SetControl(_fixture, "Running", command, "Resume");
                WindowCall(window, "AcceptSnapshot", _fixture);
                Require(!(bool)WindowCall(window, "ResumePending", _fixture), "committed receipt releases UI pending state");
                var previousPause = Fixture("fixture-suite", "flow-policy/failure/fixture-case/0");
                _fixture = Fixture("fixture-suite", "flow-policy/failure/fixture-case/1");
                WindowCall(window, "ResumeExecution", previousPause);
                Require(resumes == 1, "stale button must not resume a later failure");
                var original = _fixture;
                _fixture = Fixture("replacement-suite", "flow-policy/failure/fixture-case/1");
                WindowCall(window, "ResumeExecution", original); WindowCall(window, "CancelExecution", original);
                Require(resumes == 1 && cancels == 0, "stale menu must not redirect to a new run");
                _fixture = original;
                WindowCall(window, "CancelExecution", original);
                Require(cancels == 1 && resumes == 1, "cancellation bypasses pause without a Resume command");
                Field<FlowStepSuiteRun>(_fixture, "suite").cancelRequested = true;
                Require(!(bool)WindowCall(null, "IsExecutionPaused", _fixture), "canceling takes precedence over stale pause mode");
                Require(((GUIContent)WindowCall(null, "ExecutionStatusContent", _fixture)).text.Contains("取消并清理中"), "canceling presentation");
                Field<FlowStepSuiteRun>(_fixture, "suite").terminal = true;
                Set(_fixture, "busy", false);
                Require(!(bool)WindowCall(null, "CanCancelExecution", _fixture), "terminal task cannot be controlled");
                Set(_fixture, "error", "FLOW_STATE_UNKNOWN");
                Require(!(bool)WindowCall(null, "IsExecutionPaused", _fixture), "unknown state never grants controls");
                var policy = typeof(FlowExecutionService).GetMethod("CaptureFlowRunnerPolicy", Flags).Invoke(null, new object[] { 1 });
                string options = (string)policy.GetType().GetProperty("RunOptionsJson", Flags).GetValue(policy);
                var frozen = JsonUtility.FromJson<PauseOptions>(options);
                var settings = UPilotFlowProjectSettings.instance;
                Require(frozen.PauseTimeoutPolicy == (settings.FailurePauseManual ? "manual" : "auto_abort")
                    && frozen.Unattended == !settings.FailurePauseManual
                    && frozen.PauseTimeoutMs == settings.FailurePauseTimeoutMs, "Runner freezes configured pause policy");
            }
            finally { _fixture = null; UnityEngine.Object.DestroyImmediate(window); }
        }

        // Thin adapters for targeted acceptance; validation/start still use the official MCP APIs.
        public static string PrepareRunnerPlan(string planJson)
        {
            var policy = typeof(FlowExecutionService).GetMethod("CaptureFlowRunnerPolicy", Flags).Invoke(null, new object[] { 1 });
            return (string)policy.GetType().GetMethod("Apply", Flags).Invoke(policy, new object[] { planJson });
        }

        public static string ReadCurrent()
        {
            var current = Current();
            var suite = Field<FlowStepSuiteRun>(current, "suite");
            var status = (GUIContent)WindowCall(null, "ExecutionStatusContent", current);
            return JsonUtility.ToJson(new Observation {
                busy = Field<bool>(current, "busy"), status = status.text, detail = status.tooltip,
                run = Field<FlowStepRun>(current, "run"), suite = suite,
                controlJson = suite == null ? "" : FlowExecutionService.FlowControlStateJson(suite.suiteRunId, suite.operationId)
            });
        }

        public static string ResumeThroughRunner(string runId, string operationId) => ControlThroughRunner(runId, operationId, "ResumeExecution");
        public static string CancelThroughRunner(string runId, string operationId) => ControlThroughRunner(runId, operationId, "CancelExecution");
        private static string ControlThroughRunner(string runId, string operationId, string method)
        {
            var current = Current();
            var suite = Field<FlowStepSuiteRun>(current, "suite");
            Require(suite?.suiteRunId == runId && suite.operationId == operationId && !suite.terminal, "original live owner required");
            var window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            try { WindowCall(window, method, current); }
            finally { UnityEngine.Object.DestroyImmediate(window); }
            return ReadCurrent();
        }

        [Serializable] private sealed class PauseOptions
        { public bool Unattended; public string PauseTimeoutPolicy; public int PauseTimeoutMs; }

        [Serializable] private sealed class Observation
        {
            public bool busy;
            public string status, detail, controlJson;
            public FlowStepRun run;
            public FlowStepSuiteRun suite;
        }
    }

    [FlowStep("acceptance.flow_runner_pause_contract", Subtitle = "验证运行器暂停与恢复", Description = "验证已提交的暂停状态展示、运行器配置策略，以及绑定操作身份的界面控制。")]
    public sealed class FlowRunnerPauseContractStep : FlowJsonStepBase
    {
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        { FlowRunnerPauseAcceptance.VerifyContracts(); Succeed(); }
    }
}
#endif
