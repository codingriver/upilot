#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_source_compile_diagnostics", Subtitle = "批次编译诊断与历史回读")]
    public sealed class FlowCompileDiagnosticContractStep : FlowObjectStepBase
    {
        private Task _checks;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context) => _checks = Verify();
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (!_checks.IsCompleted) return;
            _checks.GetAwaiter().GetResult();
            Succeed();
        }

        private static void Check(bool value, string detail)
        {
            if (!value) throw new InvalidOperationException("FLOW_COMPILE_DIAGNOSTIC_CONTRACT: " + detail);
        }

        // Live negative acceptance starts in a healthy canonical Editor. The ordinary Runner preflight
        // submits once after the compiler has reported the two errors from this invocation's marker.
        public static async Task<string> SubmitLiveFixture(string fixtureId)
        {
            if (!Guid.TryParseExact(fixtureId, "N", out _)) throw new ArgumentException(nameof(fixtureId));
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/io.github.codingriver.upilot/package.json");
            string canonical = Path.GetFullPath(Path.Combine(package.resolvedPath, "Tests~", "UPilotTest"));
            if (!string.Equals(canonical, UPilotProjectConfig.ProjectRoot, Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || UStatusService.Current != UStatus.EditModeIdle)
                throw new InvalidOperationException("Live compiler fixture requires the idle canonical Editor.");
            const string cases = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/Cases/Core/";
            var files = new[] { "runner-compile-diagnostics.flow.json", "runner-batch-reload.flow.json" }
                .Select(name => new FlowSourceCatalogFile { sourcePath = cases + name, sourceFormat = "json" }).ToArray();
            string marker = "FlowCompileMarker_" + fixtureId + ".cs";
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            async Task BeforeSubmit(FlowSourceBatchCheckpoint batch, CancellationToken token)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var compile = UPilotBridge.Instance.CompileService.BuildLastCompileErrorsPayload();
                    if (compile.terminal && compile.errorsVerified && compile.phase == "failed"
                        && compile.errors.Count(e => Path.GetFileName(e.file) == marker) == 2) break;
                    await Task.Delay(150, token);
                }
                await FlowManagementWindow.RunnerCaptureAdmissionAsync(batch, token, (_, __) => Task.FromResult(false));
            }
            var receipt = await FlowExecutionService.StartRunnerSourceBatchAsync("compile-fixture-" + fixtureId, files,
                new[] { new[] { "source-compile-diagnostic/contract" }, new[] { "runner-batch-reload/contract" } },
                null, budget.Token, beforeSubmit: BeforeSubmit);
            return receipt.batchId;
        }

        private static async Task Verify()
        {
            string project = Path.Combine(Path.GetTempPath(), "UPilot-CompileDiagnostic-" + Guid.NewGuid().ToString("N"));
            string output = Path.Combine(project, "runs"); Directory.CreateDirectory(output);
            try
            {
                var paths = new FlowSourcePaths(project);
                var state = new UStatusSnapshot { projectPath = project, processId = 42, processCreatedAt = 100,
                    scriptCompilationFailed = true, compileCycleId = "cycleA", failedCompileCycleId = "cycleA" };
                var compile = new CompileErrorsPayload { phase = "failed", terminal = true, errorsVerified = true,
                    unityCompileCycleId = "cycleA", compileOperationId = "operationA", compileEvidence = new CompileEvidencePayload {
                        processId = 42, processCreatedAt = 100, projectPath = project, compileOperationId = "operationA", persistenceVerified = true } };
                const string file = "Assets/Editor/CompileMarker.cs";
                CompileErrorItemPayload Error(int line) => new CompileErrorItemPayload { file = file, line = line, severity = "error",
                    message = "error CS1061: marker" };
                compile.errors.Add(new CompileErrorItemPayload { severity = "warning", message = "warning CS0168" });
                compile.errors.Add(Error(154)); compile.errors.Add(Error(435));
                var longMessage = Error(77); longMessage.message = new string('x', 511) + "😀tail";
                compile.errors.Add(longMessage);
                compile.errors.Add(new CompileErrorItemPayload { severity = "error", message = "error CS0006: missing metadata" });
                var external = Error(1); external.file = Path.Combine(Path.GetDirectoryName(project), "external", "Outside.cs");
                compile.errors.Add(external); compile.errors.Add(Error(6)); compile.total = compile.errors.Count;
                FlowSourceCompileDiagnostic Capture() => FlowCompilerFailure.Capture(state, compile, paths);
                var first = Capture();
                Check(first.compileOperationId == "operationA" && first.errorCount == 6 && first.errors.Length == 5 && first.errorsTruncated
                    && first.errors[0].line == 154 && first.errors[1].line == 435 && first.errors[0].code == "CS1061", "error order and bounds");
                Check(first.errors[2].messageTruncated && first.errors[2].message.EndsWith("😀", StringComparison.Ordinal)
                    && first.errors[3].file == null && first.errors[4].file == "Outside.cs", "Unicode boundary and optional or external locations");

                compile.errors.Reverse();
                var noPosition = compile.errors.Single(item => item.file == null && item.severity == "error");
                compile.errors.Remove(noPosition);
                compile.errors.Insert(0, noPosition);
                var withoutLocation = Capture();
                Check(withoutLocation.errors[0].code == "CS0006" && withoutLocation.errors[0].file == null,
                    "first compiler error may have no source location");
                compile.errors.RemoveAll(item => item.severity == "error");
                compile.total = compile.errors.Count;
                var onlyWarning = Capture();
                Check(onlyWarning.hasErrorCount && onlyWarning.errorCount == 0 && onlyWarning.errors.Length == 0,
                    "a warning cannot supply an error preview");

                var batch = new FlowSourceBatchCheckpoint { batchId = "batch", operationId = "flow", serviceLifecycleId = "service",
                    startedAtUtcMs = 10, outputLayoutVersion = 8, outputDirectory = output,
                    items = Enumerable.Range(0, 3).Select(i => new FlowSourceBatchItem { id = "item" + i, displayName = "source" + i }).ToArray() };
                var cache = new FlowRunSessionCache(project);
                await cache.SaveAsync(FlowManagementWindow.BuildRunSession(new FlowExecutionService.CurrentSnapshot {
                    initialized = true, busy = true, sourceBatch = batch }, null, project));
                FlowStepExecutor.RecordSourceCompileRefusal(batch, batch.items[0], first);
                FlowStepExecutor.RecordSourceCompileRefusal(batch, batch.items[1], first);
                Check(batch.compileDiagnostics.Length == 1 && batch.items[0].compileDiagnosticRef == batch.items[1].compileDiagnosticRef, "shared source references");
                state.compileCycleId = state.failedCompileCycleId = "cycleB";
                var cycleOnly = Capture();
                Check(cycleOnly.compileOperationId == null && cycleOnly.unavailableReason == "errorDetailsUnavailable", "cycle B must not borrow operation A");
                FlowStepExecutor.RecordSourceCompileRefusal(batch, batch.items[2], cycleOnly);
                Check(batch.compileDiagnostics.Length == 2, "different cycles stay separate");
                state.failedCompileCycleId = "";
                Check(Capture() == null, "a failure flag and previous cycle alone cannot identify a compiler");
                var missing = new FlowSourceBatchItem();
                FlowStepExecutor.RecordSourceCompileRefusal(batch, missing, null);
                Check(missing.compileDiagnosticUnavailableReason == "compileIdentityUnavailable", "identity missing");

                foreach (var item in batch.items) { item.status = "Failed"; item.errorCode = "FLOW_SOURCE_PREPARATION_FAILED"; item.detail = FlowSourceCompileDiagnostic.FailureCode; }
                batch.status = "Failed"; batch.finishedAtUtcMs = 30;
                var projected = FlowStepExecutor.ProjectSourceBatch(batch);
                Check(!ReferenceEquals(projected.compileDiagnostics[0], first)
                    && projected.items[0].compileDiagnosticRef == projected.items[1].compileDiagnosticRef
                    && FlowManagementWindow.SourceCompileReason(projected, projected.items[0]).Contains("CompileMarker.cs:154"),
                    "Runner snapshot carries the same frozen error and source references as the report");
                Check(FlowManagementWindow.SourceCompileReason(projected, missing).Contains("无法关联")
                    && FlowManagementWindow.SourceCompileReason(projected, projected.items[2]).Contains("错误明细暂不可用")
                    && FlowManagementWindow.SourceCompileReason(projected, new FlowSourceBatchItem { detail = "independent failure" }) == null,
                    "unavailable evidence and unrelated failures stay distinct");
                string value = FlowRunOutput.BatchSummary(projected);
                string report = Path.Combine(output, "report-batch.jsonl");
                string Footer(string json) => "{\"recordVersion\":1,\"recordType\":\"batchResult\",\"batchId\":\"batch\",\"executionCommit\":\"batch\",\"recordId\":\"batch:batchResult:\",\"runId\":\"\",\"suiteRunId\":\"\",\"value\":" + json + "}\n";
                await File.WriteAllTextAsync(report, Footer(value));
                Check(FlowRunnerRecentReports.Locate(project, output, output, report).file, "existing report reader accepts extended v3");
                var reopened = await cache.LoadAsync(default);
                var reason = FlowManagementWindow.SourceCompileReason(reopened.batch, reopened.batch.items[0]);
                Check(reopened.terminal && reopened.batch.compileDiagnostics.Length == 2 && reason.Contains("operationA")
                    && reason.Contains("CS1061") && reason.Contains("CompileMarker.cs:154"), "original batch reopens after B");
                Check(!value.Contains("\"column\":0") && !value.Contains(Path.GetDirectoryName(project).Replace('\\', '/')
                    + "/external", StringComparison.OrdinalIgnoreCase), "absent positions and external paths are omitted");
                batch.compileDiagnostics = null;
                foreach (var item in batch.items) item.compileDiagnosticRef = null;
                await File.WriteAllTextAsync(report, Footer(FlowRunOutput.BatchSummary(batch)));
                var legacy = await cache.LoadAsync(default);
                Check(legacy.terminal && legacy.batch.compileDiagnostics == null, "old v3 footer without optional fields");
            }
            finally { Directory.Delete(project, true); }
        }
    }
}
#endif
