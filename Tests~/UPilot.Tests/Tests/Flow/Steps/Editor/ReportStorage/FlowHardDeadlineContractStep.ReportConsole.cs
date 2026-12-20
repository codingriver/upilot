#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.report_console_errors", Subtitle = "报告错误红色日志", Description = "隔离注入真实报告超时和文件写入失败，验证 Unity Error、上下文、去重与原期限。")]
    public sealed class ReportConsoleErrorsContractStep : FlowObjectStepBase
    {
        private Task<int> _checks;
        private CancellationTokenSource _cancel;
        private bool _observed;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("errorLogCount");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _cancel = new CancellationTokenSource();
            _checks = FlowHardDeadlineContractStep.CheckReportConsoleAsync(_cancel.Token);
            Finish(context);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context) => Finish(context);
        private void Finish(FlowStepContext context)
        {
            if (!_checks.IsCompleted) return;
            _observed = true;
            context.PublishOutput("errorLogCount", _checks.GetAwaiter().GetResult());
            Succeed();
        }
        public override void Cancel(FlowStepContext context) => _cancel?.Cancel();
        public override string Cleanup(FlowStepContext context)
        {
            _cancel?.Cancel();
            if (_checks != null && !_checks.IsCompleted) return ResultJson("Running");
            try
            {
                if (_checks != null && !_observed)
                    try { _checks.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                return base.Cleanup(context);
            }
            finally { _cancel?.Dispose(); _cancel = null; }
        }
    }

    public sealed partial class FlowHardDeadlineContractStep
    {
        internal static async Task<int> CheckReportConsoleAsync(CancellationToken token)
        {
            var logs = new List<string>();
            var types = new List<LogType>();
            bool previousConsole = Logger.LogToUnityConsole;
            Application.LogCallback listener = (message, stack, type) => {
                if (!message.Contains("[UPilot][FlowReport]") || !message.Contains("report-console-contract-")) return;
                types.Add(type);
                logs.Add(message);
            };
            Application.logMessageReceived += listener;
            try
            {
                Logger.LogToUnityConsole = false;
                var describe = typeof(FlowStepExecutor).GetMethod("WithReportDiagnostics", BindingFlags.Static | BindingFlags.NonPublic);
                string fallback = (string)describe.Invoke(null, new object[] { new TimeoutException("original report timeout"),
                    "original report context", new Func<string>(() => throw new InvalidDataException("diagnostic formatting fault")) });
                Check(fallback.Contains("[Timeout]") && fallback.Contains("original report context")
                    && fallback.Contains("reportDiagnostics=unavailable") && fallback.Contains("diagnostic formatting fault"),
                    "diagnostic formatting fault preserves original classification and context");
                foreach (string phase in new[] { "ReportIntent", "ReportCommit", "CaseArchive", "SuiteReportCommit" })
                    await ReportConsoleStorage(phase, true, logs, token);
                await ReportConsoleStorage("ReportCommit", false, logs, token);
                await ReportConsoleStorage("SuiteReportCommit", false, logs, token);
                await ReportConsoleBatch(true, logs, token);
                await ReportConsoleBatch(false, logs, token);
                await ReportConsoleNormal(false, logs, token);
                await ReportConsoleNormal(true, logs, token);
                Check(logs.Count == 8, "eight independent real report failures remain visible exactly once");
                Check(types.All(type => type == LogType.Error), "all real Unity Console entries are Error");
                return logs.Count;
            }
            finally
            {
                Logger.LogToUnityConsole = previousConsole;
                Application.logMessageReceived -= listener;
            }
        }

        private static void MirrorReportFailure(Fixture f, List<string> logs)
        {
            var report = typeof(Logger).GetMethod("ReportFailure", BindingFlags.Static | BindingFlags.NonPublic);
            Check(report != null, "production Logger.ReportFailure exists");
            f.Host.FailureObserver = (message, error, scope) => {
                if (!message.Contains("[UPilot][FlowReport]")) return;
                int before = logs.Count;
                object[] args = { "Flow", message, error, scope, true, null };
                report.Invoke(null, args);
                Check(logs.Count == before + 1, "first terminal error immediately reaches Unity Console with ordinary logs disabled");
                report.Invoke(null, args);
                Check(logs.Count == before + 1, "identical terminal diagnostic does not duplicate");
                Check(logs.Last().Contains(error.ToString()), "original exception type, message and stack preserved");
            };
        }

        private static async Task ReportConsoleStorage(string phase, bool timeout, List<string> logs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var f = new Fixture { ObservationGuard = token.ThrowIfCancellationRequested };
            var started = Signal<bool>(); var release = Signal<bool>();
            string activePhase = "", operation = "report-console-contract-" + Guid.NewGuid().ToString("N");
            f.Host.SessionWriteObserver = () => Volatile.Write(ref activePhase,
                f.Host.DecodeV2SessionFence(f.Host.OnlySessionValue).storagePhase);
            f.Storage.StorageStageGate = stage => {
                if (stage == FlowStorageStage.BeforePrepare && Volatile.Read(ref activePhase) == phase)
                { started.TrySetResult(true); return release.Task; }
                return Task.CompletedTask;
            };
            MirrorReportFailure(f, logs);
            int before = logs.Count;
            try
            {
                ((IFlowV2Executor)f.Executor).StartAccepted(f.Plan, operation);
                await f.Until(() => started.Task.IsCompleted, "original report worker suspended");
                Check(!release.Task.IsCompleted && f.Storage.StorageWorkPending, "genuine in-flight report");
                var work = Get(f.Executor, "_suiteStorageWork");
                long deadline = (long)Get(work, "deadline");
                bool suite = phase.StartsWith("Suite", StringComparison.Ordinal);
                string directory = suite ? f.Executor.SuiteState.reportDirectory : f.Executor.State.reportDirectory;
                string caseRun = suite ? "" : f.Executor.State.runId;
                if (timeout) { f.Advance(deadline); f.Deadlines(); }
                else
                {
                    // 占用隔离报告文件路径，让实际生产 writer 抛出文件 IO 异常。
                    await Task.Run(() => {
                        // A Case appends to the existing Suite stream; a standalone Suite also commits JUnit.
                        string target = suite ? Path.Combine(directory, "junit.xml") : Directory.GetFiles(directory, "report-*.jsonl").Single();
                        ObstructReportFile(target);
                    }, token);
                    release.TrySetResult(true);
                    await f.Until(() => logs.Count > before, "real report write failure observed");
                }
                Check(logs.Count == before + 1, "one report failure");
                string message = logs.Last();
                foreach (string expected in new[] { timeout ? "[Timeout]" : "[Exception]", "operationId=" + operation,
                    "storagePhase=" + phase, "scope=" + (suite ? "Suite" : "Case"), "caseRunId=" + caseRun,
                    "reportDirectory=" + directory, "reportTimeoutMs=15000", "deadlineUtcMs=" + deadline,
                    "transactionElapsedMs=", "summaryUtf8Bytes=", "unmeasuredStages=" })
                    Check(message.Contains(expected), "diagnostic contains " + expected);
                if (!timeout) Check(message.Contains(suite ? "FlowV2ReportFiles.Write" : "FlowReportStream.Record"), "original physical writer stack retained");
                int executed = f.Executed;
                release.TrySetResult(true);
                await f.Until(() => !((IFlowExecutorUpdateSource)f.Executor).RequiresTick, "original worker cleanup");
                Check(f.Executed == executed && logs.Count == before + 1, "late completion neither replays business nor repeats report error");
                Check(f.Executor.SuiteState.status != "Succeeded", "report failure remains unsuccessful");
            }
            finally { release.TrySetResult(true); await ReleaseFixture(f); }
        }

        private static void ObstructReportFile(string path)
        {
            // Only test-owned output: retain original bytes while forcing an actual file operation to fail.
            if (File.Exists(path)) File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
        }

        private static async Task ReportConsoleBatch(bool timeout, List<string> logs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var f = new Fixture { ObservationGuard = token.ThrowIfCancellationRequested };
            var started = Signal<bool>(); var release = Signal<bool>();
            MirrorReportFailure(f, logs); int before = logs.Count;
            try
            {
                var request = f.RequestBatch(); request.items[0].preparedPlan = f.Plan;
                request.operationId = "report-console-contract-" + Guid.NewGuid().ToString("N");
                f.Batch.StartSourceBatch(request);
                await f.Until(() => f.Executor.SuiteState?.terminal == true, "business success before batch report");
                Check(f.Executor.SuiteState.status == "Succeeded", "verified business retained");
                f.Storage.StorageStageGate = stage => { started.TrySetResult(true); return release.Task; };
                await f.Until(() => started.Task.IsCompleted, "batch report actually suspended");
                var batch = f.Batch.SourceBatch;
                Check(!release.Task.IsCompleted, "batch worker incomplete");
                if (timeout) { f.Advance(batch.reportDeadlineUtcMs); f.Deadlines(); }
                else
                {
                    await Task.Run(() => ObstructReportFile(batch.reportPath), token);
                    release.TrySetResult(true);
                    await f.Until(() => logs.Count > before, "batch physical writer failure");
                }
                string message = logs.Last();
                Check(logs.Count == before + 1 && message.Contains(timeout ? "[Timeout]" : "[Exception]"), "batch error classification");
                Check(message.Contains("scope=Batch") && message.Contains("operationId=" + request.operationId)
                    && message.Contains("reportPath=" + batch.reportPath) && message.Contains("reportTimeoutMs=200"), "batch identity and frozen budget");
                Check(f.Batch.SourceBatch.reportOutcome == "Unverified" && f.Executor.SuiteState.status == "Succeeded", "report failure preserves prior business success");
                release.TrySetResult(true);
            }
            finally { release.TrySetResult(true); await ReleaseFixture(f); }
        }

        private static async Task ReportConsoleNormal(bool cancel, List<string> logs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var f = new Fixture { ObservationGuard = token.ThrowIfCancellationRequested };
            MirrorReportFailure(f, logs); int before = logs.Count;
            try
            {
                ((IFlowV2Executor)f.Executor).StartAccepted(f.Plan, "report-console-contract-" + Guid.NewGuid().ToString("N"));
                await f.Until(() => f.Executor.SuiteState != null, "ordinary acceptance");
                if (cancel) f.Executor.RequestCancel();
                await f.Until(() => f.Executor.SuiteState.terminal, "ordinary completion");
                Check(logs.Count == before, "success and ordinary cancellation do not emit report errors");
            }
            finally { await ReleaseFixture(f); }
        }
    }
}
#endif
