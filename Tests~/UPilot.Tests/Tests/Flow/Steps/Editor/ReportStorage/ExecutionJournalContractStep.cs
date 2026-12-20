#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.execution_journal_contract", Subtitle = "验证执行日志持久化", Description = "验证检查点仅追加写入且不回读、冻结输出、资源引用，以及 Domain Reload 后的重建。")]
    public sealed class ExecutionJournalContractStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private Task _work;
        private CancellationTokenSource _cancel;
        private bool _observed;
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"properties\":{\"fixture\":{\"type\":\"string\"}},\"required\":[\"fixture\"],\"additionalProperties\":false}",
            inputSchema = "{}", outputSchema = "{}", allowedModes = new[] { "edit" },
            requirements = new[] { "authoritativeEditor" }, recoverySupport = "unsupported"
        };
        public override string Validate(string r, string i, string c, string a) => ValidationOk();
        public override void Execute(string r, string i, string c, string a) => ProposePhase(r, i, "journal", "acceptance.journal", a);
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException("FLOW_JOURNAL_CONTRACT: " + message); }
        private static object Call(Type type, object target, string method, params object[] args)
        {
            try { return type.GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic).Invoke(target, args); }
            catch (TargetInvocationException error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException ?? error).Throw(); throw; }
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "acceptance.journal");
            string root = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
            string fixture = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(phase.PayloadJson), "fixture").Value;
            string directory = Path.Combine(root, "Logs/UPilot/Development/execution-journal", phase.RunId);
            _cancel = new CancellationTokenSource(); var token = _cancel.Token;
            void Guard() { token.ThrowIfCancellationRequested(); if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= phase.DeadlineUtcMs) throw new TimeoutException("Journal contract deadline expired."); }
            _work = Task.Run(() => {
                var original = FlowCheckpointEvidenceStore.Read(File.ReadAllText(Path.Combine(root, fixture)), root, Guard);
                Check(original.activeChild != null && original.activeChild.header.steps.Count > 0, "fixture has real occurrences");
                var type = typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowExecutionJournal", true);
                Check(!(bool)Call(type, null, "IsPointer", "{\"storageFormatVersion\":3,\"data\":{\"journal\":\"business-value\"}}"),
                    "legacy business data cannot be mistaken for a journal pointer");
                var draftType = typeof(FlowStepExecutor).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowExecutionDraft", true);
                var parent = original;
                parent.storageFormatVersion = parent.activeChild.storageFormatVersion = 4;
                parent.suite.reportDirectory = directory;
                parent.suite.artifacts = new[] { new FlowReportArtifact { kind = "contract-report", path = "retained-report" } };
                parent.suite.caseRuns[0].artifacts = parent.suite.artifacts;
                parent.revision = 1; parent.commitId = parent.suite.suiteRunId + "/1";
                var step = parent.activeChild.header.steps.Last();
                step.stage = "Executing"; step.outputsCommitted = false;
                step.checkpointJson = "{\"keep\":1,\"remove\":2}";
                step.pendingOutputsJson = "{\"value\":42}";
                parent.activeChild.header.cursor = parent.activeChild.header.steps.Count - 1;
                object journal = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { directory }, null);
                string routing = Path.Combine(directory, "route.json");
                object first = Call(type, journal, "Prepare", parent, (Action)Guard);
                Call(type, journal, "Append", first, routing, (Action)Guard);
                string path = Path.Combine(directory, "execution-checkpoint.jsonl");
                string plan = Path.Combine(directory, "execution-plan.json");
                var nativeFiles = Directory.GetFiles(Path.Combine(directory, "resources")).ToDictionary(file => file, file => new FileInfo(file).Length);
                // An unrelated accepted commit separates the output draft from Reload.
                parent.revision = 2; parent.commitId = parent.suite.suiteRunId + "/2";
                Call(type, journal, "Append", Call(type, journal, "Prepare", parent, (Action)Guard), routing, (Action)Guard);
                parent = (FlowSuiteCheckpointV2)Call(type, null, "Read", File.ReadAllText(routing), (Action)Guard);
                journal = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { directory }, null);
                Call(type, journal, "Resume", parent, (Action)Guard);
                var next = (FlowSuiteCheckpointV2)Call(draftType, null, "Create", parent);
                Check(!ReferenceEquals(parent.activeChild.header.steps.Last(), next.activeChild.header.steps.Last()), "writable occurrence detached");
                Check(ReferenceEquals(parent.acceptedPlan, next.acceptedPlan), "accepted plan shared");
                if (parent.activeChild.header.steps.Count > 1)
                    Check(ReferenceEquals(parent.activeChild.header.steps[0], next.activeChild.header.steps[0]), "completed occurrence shared");
                next.revision = 3; next.commitId = next.suite.suiteRunId + "/3";
                var changed = next.activeChild.header.steps.Last();
                changed.checkpointJson = "{\"keep\":3}"; changed.stage = "Completed";
                changed.outcome = FlowStepStatus.Succeeded; changed.cleanupState = "Verified";
                changed.outputsJson = changed.pendingOutputsJson; changed.outputsCommitted = true;
                object second = Call(type, journal, "Prepare", next, (Action)Guard);
                // Deny additional readers while allowing the original append writer.
                using (var readLock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Write))
                using (var planLock = new FileStream(plan, FileMode.Open, FileAccess.Read, FileShare.None))
                    Call(type, journal, "Append", second, routing, (Action)Guard);
                var lines = File.ReadAllLines(path);
                Check(lines.Length == 4, "one header and three commits across Reload");
                Check(lines[0].Contains("execution-plan.json"), "renamed plan reference");
                Check(!lines[3].Contains("\"output\":"), "output published by reference without a duplicate value");
                Check(lines[3].Contains("\"outputRef\":1"), "output publication points to original draft across Reload");
                Check(lines[3].Contains("removeData"), "top-level data deletion recorded");
                string all = string.Join("\n", lines);
                foreach (string forbidden in new[] { "previousHash", "\"hash\"", "sha256", "ownedFactsJson", "captureSessionId", "implementationRevision", "typeIdentity" })
                    Check(!all.Contains(forbidden), "removed checkpoint field: " + forbidden);
                foreach (var pair in nativeFiles) Check(new FileInfo(pair.Key).Length == pair.Value, "ordinary checkpoint does not rewrite resource events");
                var restored = (FlowSuiteCheckpointV2)Call(type, null, "Read", File.ReadAllText(routing), (Action)Guard);
                var result = restored.activeChild.header.steps.Last();
                Check(restored.revision == 3 && restored.suite.deadlineUtcMs == parent.suite.deadlineUtcMs, "sequence and original deadline survive recovery");
                Check(result.outputsCommitted && result.outputsJson == "{\"value\":42}", "published output survives recovery");
                Check(restored.suite.artifacts.Single().path == "retained-report"
                    && restored.suite.caseRuns[0].artifacts.Single().path == "retained-report", "terminal report inventory survives recovery");
                Check(result.checkpointJson == "{\"keep\":3}", "data delta and deletion survive recovery");
                Check(restored.activeChild.resourceReceipts.Length == parent.activeChild.resourceReceipts.Length, "resource references resolve after recreation");
                File.WriteAllText(Path.Combine(directory, "contract-result.json"), "{\"passed\":true,\"initialBytes\":" + Encoding.UTF8.GetByteCount(lines[1])
                    + ",\"changeBytes\":" + Encoding.UTF8.GetByteCount(lines[3]) + ",\"checkpointReadbackRequired\":false}", new UTF8Encoding(false));
            }, token);
        }
        public override string Poll(string r, string i, string c, string a)
        {
            if (_work?.IsCompleted == true && !_observed)
            {
                _observed = true;
                try { _work.GetAwaiter().GetResult(); Succeed(); }
                catch (Exception error) { UnityEngine.Debug.LogException(error); Fail("FLOW_JOURNAL_CONTRACT_FAILED", error.Message, error.ToString()); }
            }
            return base.Poll(r, i, c, a);
        }
        public override void Cancel(string r, string i, string c, string a) { _cancel?.Cancel(); }
        public override string Cleanup(string r, string i, string c, string a)
        {
            if (_work != null && !_work.IsCompleted) return ResultJson("Running");
            _cancel?.Dispose(); _cancel = null; return ResultJson("Succeeded");
        }
    }
}
#endif
