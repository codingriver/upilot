#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.finally_budget_contract", Subtitle = "验证收尾流程预算", Description = "验证 Finally 预算优先级、冻结计划、旧版兼容和原始关闭截止时间。")]
    public sealed class FinallyBudgetContractStep : FlowObjectStepBase
    {
        private sealed class Host : IFlowPlanValidationHost, IFlowFinallyTimeoutDefaults
        {
            public long FinallyTimeoutMs { get; set; } = FlowCase.DefaultFinallyTimeoutMs;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> create) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string id, int index) => throw error;
        }
        private static void Check(bool pass, string message)
        { if (!pass) throw new InvalidOperationException("FLOW_FINALLY_BUDGET_CONTRACT: " + message); }
        private static object Call(Type type, string method, params object[] args) =>
            type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var host = new Host();
            var compiler = new FlowPlanCompiler(new FlowStepRegistry(Array.Empty<FlowStepRegistrationCandidate>(), e => { throw e; }), host);
            string normal = FlowPlanBuilder.Sequence("normal"), final = FlowPlanBuilder.Sequence("finally");
            FlowPlanRequest Request(long total = 600000, long? finalMs = null, long? caseMs = null) =>
                FlowPlanBuilder.SingleCase("budget", normal, final, total, finallyTimeoutMs: finalMs, caseTimeoutMs: caseMs);
            FlowPlan Compile(FlowPlanRequest r)
            {
                var result = compiler.Compile(r);
                Check(result.Ok, string.Join(";", result.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                return result.Plan;
            }
            var defaults = Compile(Request());
            Check(defaults.Cases[0].FinallyTimeoutMs == 120000, "built-in two minutes");
            Check(defaults.Cases[0].CaseTimeoutMs == 60000 && defaults.WorstCaseMs == 210000, "one Normal dispatch reserve, one Finally total, Case evidence, Suite report");
            host.FinallyTimeoutMs = 4500;
            Check(Compile(Request()).Cases[0].FinallyTimeoutMs == 4500, "project default");
            var configured = Compile(Request(finalMs: 2500, caseMs: 1000));
            Check(configured.Cases[0].FinallyTimeoutMs == 2500 && configured.Cases[0].CaseTimeoutMs == 1000, "Case override");
            Check(configured.WorstCaseMs == 33500, "no duplicate Finally Step reserve");
            Check(!compiler.Compile(Request(total: 33499, finalMs: 2500, caseMs: 1000)).Ok, "insufficient outer total rejected");
            foreach (long invalid in new long[] { 0, -1, (long)int.MaxValue + 1 })
                Check(!compiler.Compile(Request(finalMs: invalid)).Ok, "invalid Finally total rejected");
            host.FinallyTimeoutMs = 7777;
            var restored = new FlowCompiledPlanReader().Read(configured.CanonicalJson, configured.HashFormat, configured.PlanHash);
            Check(restored.Ok && restored.Plan.Cases[0].FinallyTimeoutMs == 2500, "accepted plan does not reread project defaults");
            var legacy = (FlowCompileResult)typeof(FlowPlanCompiler).GetMethod("CompileSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(compiler, new object[] { Request(), true /* pre-console-policy snapshot */ });
            Check(legacy.Ok && legacy.Plan.Cases[0].FinallyTimeoutMs == 0, "legacy missing field keeps legacy budget");
            Check(new FlowCompiledPlanReader().Read(legacy.Plan.CanonicalJson, legacy.Plan.HashFormat, legacy.Plan.PlanHash).Ok, "historical plan exact hash/semantics retained");
            var timing = typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowCaseTiming", true);
            var selection = configured.Suite.Selection[0];
            var run = new FlowStepRun { startedAtUtcMs = 10000, caseDeadlineUtcMs = 28500 };
            Check((long)Call(timing, "NormalDeadline", run, configured.Cases[0], selection) == 11000, "separate Normal deadline");
            Call(timing, "BeginShutdown", run, configured.Cases[0], selection, 17000L);
            Check(run.finallyDeadlineUtcMs == 13500, "late observation starts from expired original deadline");
            var copy = UnityEngine.JsonUtility.FromJson<FlowStepRun>(UnityEngine.JsonUtility.ToJson(run));
            Call(timing, "BeginShutdown", copy, configured.Cases[0], selection, 25000L);
            Check(copy.finallyDeadlineUtcMs == 13500, "restore and repeated entry never renew");
            run.finallyDeadlineUtcMs = 0;
            Call(timing, "BeginShutdown", run, configured.Cases[0], selection, 10200L);
            Check(run.finallyDeadlineUtcMs == 12700, "early stop gets one extra budget from stop origin");
            var pair = FlowJsonCodec.ParseObject(Request(finalMs: 2500, caseMs: 1000).Json);
            pair.Element("selection").Remove();
            FlowJsonCodec.SetProperty(pair, "suite", FlowJsonCodec.ParseObject(
                "{\"skipIntermediateFinally\":true,\"items\":[{\"selectionId\":\"a\",\"caseId\":\"case\",\"inputs\":{}},{\"selectionId\":\"b\",\"caseId\":\"case\",\"inputs\":{}}]}"));
            var pairRequest = new FlowPlanRequest(FlowJsonCodec.WriteJson(pair));
            var compact = Compile(pairRequest);
            var first = compact.Suite.Selection[0];
            Check(first.WorstCaseMs == 16000 && compact.Suite.Selection[1].WorstCaseMs == 18500
                && compact.WorstCaseMs == 49500, "only the last selected item reserves business Finally");
            Check(new FlowCompiledPlanReader().Read(compact.CanonicalJson, compact.HashFormat, compact.PlanHash).Ok, "compact selection snapshot round trip");
            var artifact = new FlowAcceptedPlanCheckpoint { hashFormat = compact.HashFormat, sourceJson = "{}", sourceMapJson = "{}" };
            var fitted = (FlowAcceptedPlanCheckpoint)Call(typeof(FlowStepExecutor), "FitSourceBatchPlanBudget", artifact, compact, compact.WorstCaseMs);
            var accepted = new FlowCompiledPlanReader().Read(fitted.canonicalJson, fitted.hashFormat, fitted.sha256);
            Check(accepted.Ok && accepted.Plan.TotalBudgetMs == compact.WorstCaseMs, "Runner accepts the exact selected budget");
            try
            {
                Call(typeof(FlowStepExecutor), "FitSourceBatchPlanBudget", artifact, compact, compact.WorstCaseMs - 1);
                throw new InvalidOperationException("Runner admitted a selection one millisecond over its remaining budget");
            }
            catch (TargetInvocationException error) when (error.InnerException is ArgumentOutOfRangeException) { }
            var shortRun = new FlowStepRun { startedAtUtcMs = 10000, caseDeadlineUtcMs = 26000 };
            Check((long)Call(timing, "NormalDeadline", shortRun, compact.Cases[0], first) == 11000, "skipping Finally preserves the whole Normal window");
            Call(timing, "BeginShutdown", shortRun, compact.Cases[0], first, 17000L);
            Check(shortRun.finallyDeadlineUtcMs == 26000, "late shutdown shares the original framework reserve");
            var oldPair = (FlowCompileResult)typeof(FlowPlanCompiler).GetMethod("CompileSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(compiler, new object[] { pairRequest, false });
            Check(oldPair.Ok && oldPair.Plan.Suite.Selection[0].WorstCaseMs == oldPair.Plan.Cases[0].WorstCaseMs
                && new FlowCompiledPlanReader().Read(oldPair.Plan.CanonicalJson, oldPair.Plan.HashFormat, oldPair.Plan.PlanHash).Ok,
                "old skipped-Finally snapshot retains its accepted row budgets and hash");
            Call(typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowV2CheckpointSchema", true), "Validate");
            var fence = new FlowV2SessionFence { commitId = "suite/4", predecessorCommitId = "suite/3", revision = 4,
                storageFailed = true, prepareDispatched = true, storageWorkId = "work", workerIdentity = "worker",
                terminationReceiptId = "terminated", predecessorSha256 = "", deadlineUtcMs = 50000 };
            var abort = new FlowStorageAbortReceipt { code = "FLOW_FINALLY_TIMEOUT", observedCommitId = "suite/3", observedRevision = 3,
                observedSha256 = "", observedByteCount = 100, requestedAtUtcMs = 11000, releaseDeadlineUtcMs = 10500,
                reportDeadlineUtcMs = 16000, terminatedAtUtcMs = 11500 };
            Call(typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowStorageAbortSessionCodec", true), "Validate", fence, abort);
            var terminal = new FlowTaskTerminationReceipt { scope = "Case", status = "TimedOut", code = "FLOW_FINALLY_TIMEOUT",
                detail = "controlled", observedCommitId = "suite/3", observedRevision = 3, observedSha256 = "",
                observedByteCount = 100, finishedAtUtcMs = 17000, writerIsolation = "Terminated" };
            Call(typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowTaskTerminationSessionCodec", true), "Validate", fence, terminal);
            Succeed();
        }
    }

    [FlowStep("acceptance.finally_cleanup_wait", Subtitle = "等待收尾清理", Description = "提供受控且未完成的清理操作，用于验收总预算和 Step 清理截止时间。")]
    public sealed class FinallyCleanupWaitStep : FlowObjectStepBase
    {
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context) => Succeed();
        public override string Cleanup(FlowStepContext context) => "{\"status\":\"Running\"}";
    }
}
#endif
