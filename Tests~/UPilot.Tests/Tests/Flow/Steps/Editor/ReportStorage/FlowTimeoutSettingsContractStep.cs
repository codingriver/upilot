#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_timeout_settings", Subtitle = "验证流程超时配置", Description = "验证冻结的 Flow 默认超时、显式覆盖、设置校验和历史数据往返读写。")]
    public sealed class FlowTimeoutSettingsContractStep : FlowObjectStepBase
    {
        private sealed class Host : IFlowPlanValidationHost, IFlowTimeoutDefaults
        {
            public FlowTimeoutDefaults TimeoutDefaults { get; set; } = new();
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> create) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public Exception ValidationError { get; private set; }
            public void ReportValidationException(Exception error, string id, int index) => ValidationError = error;
        }
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException("FLOW_TIMEOUT_SETTINGS_CONTRACT: " + message); }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var defaults = new FlowTimeoutDefaults();
            Check(defaults.StepTimeoutMs == 60000 && defaults.CleanupTimeoutMs == 10000 && defaults.CaseTimeoutMs == 0
                && defaults.FixtureAcquireMs == 30000 && defaults.FixtureReleaseMs == 30000
                && defaults.FinallyTimeoutMs == 120000 && defaults.ModeTimeoutMs == 180000 && defaults.ReportTimeoutMs == 15000, "factory defaults");
            var attr = new FlowStepAttribute("test");
            Check(attr.TimeoutSeconds == 60 && !attr.HasTimeoutOverride, "ordinary registration inherits project");
            attr.TimeoutSeconds = 60;
            Check(attr.HasTimeoutOverride, "explicit 60 seconds is distinct from omission");
            var options = new FlowRunOptions();
            Check(options.DefaultTimeoutMs == 60000, "client fallback");
            var field = typeof(FlowRunOptions).GetField("DefaultTimeoutOverride", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(field.GetValue(options.Clone()) == null, "client clone preserves omission");
            options.DefaultTimeoutMs = 60000;
            Check((int)field.GetValue(options.Clone()) == 60000, "client clone preserves explicit value");
            var captured = UPilotFlowProjectSettings.instance.CaptureTimeoutDefaults();
            Check(captured.StepTimeoutMs > 0 && captured.FinallyTimeoutMs > 0, "current settings capture without modifying preferences");
            bool invalid = false;
            try { new FlowTimeoutDefaults(step: 0); } catch (ArgumentOutOfRangeException) { invalid = true; }
            Check(invalid, "invalid default rejected");
            FlowStepRegistrationCandidate Candidate(string id, bool project = true, double seconds = 60) => new(id,
                new FlowStepDescriptor { stepId = id, typeIdentity = typeof(FlowTimeoutSettingsContractStep).AssemblyQualifiedName, implementationRevision = typeof(FlowTimeoutSettingsContractStep).Module.ModuleVersionId.ToString("D"), timeoutSeconds = seconds,
                    usesProjectTimeout = project, pollIntervalSeconds = 0.01 }, true, () => new FlowTimeoutSettingsContractStep(),
                () => new FlowStepMetadata { argumentSchema = "{}", inputSchema = "{}", outputSchema = "{}" });
            var registry = new FlowStepRegistry(new[] { Candidate("ordinary"), Candidate("special", false, 42),
                Candidate("upilot.enter_edit_mode", false, 180) }, error => { throw error; });
            var host = new Host(); var compiler = new FlowPlanCompiler(registry, host);
            FlowPlanRequest Request(string id = "ordinary", long? timeout = null, long? cleanup = null) =>
                FlowPlanBuilder.SingleCase("settings", FlowPlanBuilder.Sequence("normal", FlowPlanBuilder.Action("action", id, "{}", timeout, cleanup)),
                    FlowPlanBuilder.Sequence("finally"), 1000000);
            FlowPlan Compile(FlowPlanRequest request)
            {
                var result = compiler.Compile(request);
                Check(result.Ok, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
                return result.Plan;
            }
            FlowAction Action(FlowPlan plan) => (FlowAction)((FlowSequence)plan.Cases[0].Normal).Children[0];
            var factoryPlan = Compile(Request());
            Check(Action(factoryPlan).TimeoutMs == 60000, "native and C# default 60");
            Check(factoryPlan.ReportTimeoutMs == 15000 && factoryPlan.SuiteReportTimeoutMs == 15000, "new plans reserve 15 seconds per report scope");
            var explicitReportRoot = FlowJsonCodec.ParseObject(Request().Json);
            FlowJsonCodec.SetProperty(FlowJsonSchema.Property(explicitReportRoot, "budget"), "reportTimeoutMs", FlowJsonCodec.ParseJson("5000"));
            var explicitReportPlan = Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(explicitReportRoot)));
            Check(explicitReportPlan.ReportTimeoutMs == 5000, "explicit five-second report budget is preserved");
            var restoredExplicitReport = new FlowCompiledPlanReader().Read(explicitReportPlan.CanonicalJson, explicitReportPlan.HashFormat, explicitReportPlan.PlanHash);
            Check(restoredExplicitReport.Ok && restoredExplicitReport.Plan.ReportTimeoutMs == 5000, "accepted five-second report budget survives restore");
            host.TimeoutDefaults = new FlowTimeoutDefaults(75000, 12000, 90000, 110000, 200000, 7000);
            var plan = Compile(Request()); var action = Action(plan);
            Check(action.TimeoutMs == 75000 && action.CleanupTimeoutMs == 12000 && plan.Cases[0].CaseTimeoutMs == 90000
                && plan.Cases[0].FinallyTimeoutMs == 110000 && plan.ReportTimeoutMs == 7000 && plan.WorstCaseMs == 214000, "project defaults and one report reserve per scope");
            Check(Action(Compile(Request("special"))).TimeoutMs == 42000, "registered explicit timeout");
            Check(Action(Compile(Request("upilot.enter_edit_mode"))).TimeoutMs == 200000, "mode-specific default");
            action = Action(Compile(Request("upilot.enter_edit_mode", 1000, 2000)));
            Check(action.TimeoutMs == 1000 && action.CleanupTimeoutMs == 2000, "explicit Step wins over type and project");
            var root = FlowJsonCodec.ParseObject(Request().Json);
            FlowJsonCodec.SetProperty(root, "timeoutDefaults", FlowJsonCodec.ParseObject("{\"stepMs\":76000,\"cleanupMs\":13000,\"caseMs\":95000,\"finallyMs\":125000,\"modeMs\":210000,\"reportMs\":8000}"));
            var frozen = Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(root)));
            Check(Action(frozen).TimeoutMs == 76000 && frozen.Cases[0].CaseTimeoutMs == 95000 && frozen.ReportTimeoutMs == 8000, "Runner captured defaults override later host read");
            host.TimeoutDefaults = new FlowTimeoutDefaults(88000, 15000, 130000, 150000, 240000, 9000);
            var restored = new FlowCompiledPlanReader().Read(frozen.CanonicalJson, frozen.HashFormat, frozen.PlanHash);
            Check(restored.Ok && restored.Plan.CanonicalJson == frozen.CanonicalJson && Action(restored.Plan).TimeoutMs == 76000
                && restored.Plan.ReportTimeoutMs == 8000, "frozen plan roundtrip ignores later settings");
            var legacy = (FlowCompileResult)typeof(FlowPlanCompiler).GetMethod("CompileSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(compiler, new object[] { Request(timeout: 30000, cleanup: 10000), true /* pre-console-policy snapshot */ });
            Check(legacy.Ok && legacy.Plan.ReportTimeoutMs == 0 && legacy.Plan.SuiteReportTimeoutMs == 60000, "historical report budget retained");
            Check(new FlowCompiledPlanReader().Read(legacy.Plan.CanonicalJson, legacy.Plan.HashFormat, legacy.Plan.PlanHash).Ok, "historical snapshot roundtrip");
            // Exercise the actual concise YAML adapter with detached source/configuration, without executing nested Steps.
            string project = System.IO.Path.GetFullPath(System.IO.Path.Combine(UnityEngine.Application.dataPath, ".."));
            byte[] yaml = System.Text.Encoding.UTF8.GetBytes("schemaVersion: 2\nname: settings\nsteps:\n  - action: wait\n    duration: 1ms\n");
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(yaml)).Replace("-", "").ToLowerInvariant();
            string defaultsJson = "{\"StepTimeoutMs\":75000,\"CleanupTimeoutMs\":12000,\"CaseTimeoutMs\":90000,\"FinallyTimeoutMs\":110000,\"ModeTimeoutMs\":200000,\"ReportTimeoutMs\":7000,\"FailurePauseTimeoutMs\":45000,\"FailurePauseManual\":false}";
            string selection = "{\"batchSize\":0,\"batchOffset\":0,\"totalAll\":1,\"selectedCount\":1,\"hasMore\":false,\"nextOffset\":1}";
            string importOptions = "{\"configurationPolicy\":\"project-defaults\",\"actionStepIds\":{\"wait\":\"ordinary\"},\"runOptions\":{\"ScreenshotOnFailure\":false},\"selection\":" + selection + "}";
            var integration = new CodingRiver.UPilot.Flow.Integration.FlowRegistryIntegration();
            var input = new FlowYamlAggregatePlanImportRequest(new[] { new FlowYamlAggregateSource(yaml, project + "/Assets/settings.flow.yaml", hash) }, importOptions, project);
            var prepared = integration.PrepareSources(input).Prepare("{\"projectDefaults\":" + defaultsJson + ",\"hosts\":[{\"handles\":[]}]}", registry);
            Check(prepared.CanCompile, "concise YAML lowering");
            var imported = Compile(prepared.Request);
            Check(Action(imported).TimeoutMs == 75000 && Action(imported).CleanupTimeoutMs == 12000
                && imported.Cases[0].CaseTimeoutMs == 90000 && imported.ReportTimeoutMs == 7000
                && imported.ExecutionPolicy.RunOptions.PauseTimeoutMs == 45000, "YAML captured default propagation");
            var runnerType = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowRunnerExecutionPolicy", true);
            var importedJson = FlowJsonCodec.ParseObject(prepared.Request.Json);
            string runOptions = FlowJsonCodec.WriteJson(FlowJsonSchema.Property(FlowJsonSchema.Property(importedJson, "executionPolicy"), "runOptions"));
            var policy = runnerType.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
                .Invoke(new object[] { defaultsJson, imported.ExecutionPolicy.ConfigurationIdentity, runOptions, true });
            string applied = (string)runnerType.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(policy, new object[] { Request().Json });
            var runner = Compile(new FlowPlanRequest(applied));
            Check(Action(runner).TimeoutMs == 75000 && runner.ReportTimeoutMs == 7000, "native JSON/C# Runner uses click-time defaults");
            var fixtureRequest = FlowJsonCodec.ParseObject(FlowPlanBuilder.SingleCase("fixture defaults",
                FlowPlanBuilder.Sequence("normal"), FlowPlanBuilder.Sequence("finally"), 1000000).Json);
            string group = "[{\"contractVersion\":1,\"groupId\":\"fixture\",\"selectionIds\":[\"case/default\"],"
                + "\"host\":{\"kind\":\"EditorWindow\",\"typeName\":\"Example.Window, Example\",\"acquisitionPolicy\":\"CreateOwned\",\"closePolicy\":\"CloseOwned\"},"
                + "\"uiSession\":{\"providerId\":\"explicit-provider\"},\"sharedStateSchema\":{\"type\":\"object\"},\"sharedStateDefaults\":{}}]";
            FlowJsonCodec.SetProperty(fixtureRequest, "fixtureGroups", FlowJsonCodec.ParseJson(group));
            host.TimeoutDefaults = new FlowTimeoutDefaults(fixtureAcquire: 41000, fixtureRelease: 17000);
            var fixturePlan = Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(fixtureRequest)));
            Check(fixturePlan.Suite.FixtureGroups[0].AcquireMs == 41000 && fixturePlan.Suite.FixtureGroups[0].ReleaseMs == 17000, "native fixture omissions inherit defaults");
            var fixedFixture = FlowJsonSchema.Property(fixtureRequest, "fixtureGroups").Elements().Single();
            FlowJsonCodec.SetProperty(fixedFixture, "budget", FlowJsonCodec.ParseObject("{\"acquireMs\":1000,\"releaseMs\":2000}"));
            var explicitFixture = Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(fixtureRequest)));
            Check(explicitFixture.Suite.FixtureGroups[0].AcquireMs == 1000 && explicitFixture.Suite.FixtureGroups[0].ReleaseMs == 2000, "explicit fixture budget wins");
            var fixtureRestore = new FlowCompiledPlanReader().Read(fixturePlan.CanonicalJson, fixturePlan.HashFormat, fixturePlan.PlanHash);
            Check(fixtureRestore.Ok && fixtureRestore.Plan.Suite.FixtureGroups[0].AcquireMs == 41000, "fixture defaults frozen into plan");
            byte[] fixtureYaml = System.Text.Encoding.UTF8.GetBytes("schemaVersion: 2\nname: fixture-settings\nfixture:\n  host_window:\n    type: Example.Window, Example\nsteps:\n  - action: wait\n    duration: 1ms\n");
            using (var sha = System.Security.Cryptography.SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(fixtureYaml)).Replace("-", "").ToLowerInvariant();
            var fixtureInput = new FlowYamlAggregatePlanImportRequest(new[] { new FlowYamlAggregateSource(fixtureYaml, project + "/Assets/fixture-settings.flow.yaml", hash) }, importOptions, project);
            var configured = FlowJsonCodec.ParseObject(defaultsJson);
            FlowJsonCodec.SetProperty(configured, "FixtureAcquireMs", FlowJsonCodec.ParseJson("41000"));
            FlowJsonCodec.SetProperty(configured, "FixtureReleaseMs", FlowJsonCodec.ParseJson("17000"));
            var fixturePrepared = integration.PrepareSources(fixtureInput).Prepare("{\"projectDefaults\":" + FlowJsonCodec.WriteJson(configured) + ",\"hosts\":[{\"handles\":[]}]}", registry);
            Check(fixturePrepared.CanCompile, "YAML fixture lowering");
            var fixtureRoot = FlowJsonCodec.ParseObject(fixturePrepared.Request.Json);
            var loweredBudget = FlowJsonSchema.Property(FlowJsonSchema.Property(fixtureRoot, "fixtureGroups").Elements().Single(), "budget");
            Check(FlowJsonSchema.Property(loweredBudget, "acquireMs").Value == "41000" && FlowJsonSchema.Property(loweredBudget, "releaseMs").Value == "17000", "YAML fixture defaults propagated");
            // Client root bindings capture defaults on the Editor thread, then reuse immutable values.
            var requirementsType = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowFixtureRequirements", true);
            var bindingMethod = requirementsType.GetMethod("Binding", BindingFlags.Instance | BindingFlags.NonPublic);
            void CheckBinding(object requirements, long acquire, long release, string label)
            {
                var binding = (Dictionary<string, object>)bindingMethod.Invoke(requirements, new object[] { new Dictionary<string, object>() });
                Check(Convert.ToInt64(binding["acquireMs"]) == acquire && Convert.ToInt64(binding["releaseMs"]) == release, label);
            }
            var synthetic = requirementsType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke(new object[] { new FlowTimeoutDefaults(fixtureAcquire: 41000, fixtureRelease: 17000) });
            CheckBinding(synthetic, 41000, 17000, "C# root binding uses captured fixture defaults");
            CheckBinding(requirementsType.GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { new FlowRunOptions() }),
                captured.FixtureAcquireMs, captured.FixtureReleaseMs, "YAML client captures current fixture defaults");
            CheckBinding(requirementsType.GetMethod("Native", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { FlowJsonCodec.ParseObject(Request().Json) }),
                captured.FixtureAcquireMs, captured.FixtureReleaseMs, "native client captures current fixture defaults");
            var runtime = new FlowRuntimeTimeouts { recoveryMs = 1100, historyReadMs = 2200, stopReleaseMs = 3300,
                caseDispatchMs = 4400, consoleReadMs = 5500, snapshotWaitMs = 6600, snapshotCancelMs = 7700, operationMs = 880000 };
            var specialOverrides = new Dictionary<string, int> { ["special"] = 23000 };
            host.TimeoutDefaults = new FlowTimeoutDefaults(runtime: runtime, stepOverrides: specialOverrides);
            runtime.recoveryMs = 999999; specialOverrides["special"] = 999999;
            var advanced = Compile(Request("special"));
            Check(Action(advanced).TimeoutMs == 23000 && advanced.Cases[0].CaseTimeoutMs == 23000 + 10000 + 4400, "special override and configurable dispatch reserve");
            Check(advanced.RuntimeTimeouts.recoveryMs == 1100 && advanced.RuntimeTimeouts.operationMs == 880000, "detached runtime defaults");
            var mutatedCopy = advanced.RuntimeTimeouts; mutatedCopy.stopReleaseMs = 1;
            Check(advanced.RuntimeTimeouts.stopReleaseMs == 3300, "plan runtime settings cannot be mutated by caller");
            Check(Action(Compile(Request("special", 19000))).TimeoutMs == 19000, "explicit Action still wins over project special override");
            var advancedRestore = new FlowCompiledPlanReader().Read(advanced.CanonicalJson, advanced.HashFormat, advanced.PlanHash);
            Check(advancedRestore.Ok && advancedRestore.Plan.RuntimeTimeouts.Values().SequenceEqual(advanced.RuntimeTimeouts.Values()), "all runtime settings frozen across restore");
            var advancedRoot = FlowJsonCodec.ParseObject(Request("special").Json);
            FlowJsonCodec.SetProperty(advancedRoot, "timeoutDefaults", FlowJsonCodec.ParseObject("{\"runtime\":{\"caseDispatchMs\":1200,\"snapshotWaitMs\":9000},\"stepOverrides\":{\"special\":13000}}"));
            var advancedRunner = Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(advancedRoot)));
            Check(Action(advancedRunner).TimeoutMs == 13000 && advancedRunner.RuntimeTimeouts.snapshotWaitMs == 9000
                && advancedRunner.Cases[0].CaseTimeoutMs == 13000 + 10000 + 1200, "captured Runner runtime and special defaults");
            var bad = FlowJsonCodec.ParseObject(Request().Json);
            FlowJsonCodec.SetProperty(bad, "timeoutDefaults", FlowJsonCodec.ParseObject("{\"runtime\":{\"recoveryMs\":0}}"));
            Check(!compiler.Compile(new FlowPlanRequest(FlowJsonCodec.WriteJson(bad))).Ok && host.ValidationError is FormatException, "zero runtime timeout rejected with diagnostic");
            var yamlDefaults = FlowJsonCodec.ParseObject(defaultsJson);
            FlowJsonCodec.SetProperty(yamlDefaults, "RuntimeTimeouts", FlowTimeoutSettingsJson.WriteRuntime(advanced.RuntimeTimeouts));
            FlowJsonCodec.SetProperty(yamlDefaults, "StepTimeoutOverrides", FlowJsonCodec.ParseObject("{\"ordinary\":17000}"));
            var advancedConfigured = integration.PrepareSources(input).Prepare("{\"projectDefaults\":" + FlowJsonCodec.WriteJson(yamlDefaults) + ",\"hosts\":[{\"handles\":[]}]}", registry);
            Check(advancedConfigured.CanCompile, "YAML extended settings lowering");
            var yamlAdvanced = Compile(advancedConfigured.Request);
            Check(Action(yamlAdvanced).TimeoutMs == 17000 && yamlAdvanced.RuntimeTimeouts.consoleReadMs == 5500
                && yamlAdvanced.RuntimeTimeouts.operationMs == 880000, "YAML special/runtime defaults reach accepted plan");
            var evidenceType = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowSnapshotEvidence", true);
            var parsedSnapshot = evidenceType.GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { "{\"timeoutSeconds\":6.6,\"cancelGraceSeconds\":7.7}" });
            Check((double)parsedSnapshot.GetType().GetField("timeoutSeconds").GetValue(parsedSnapshot) == 6.6, "configured Snapshot durations above old fixed caps accepted");
            // Read the actual serialized fields without changing the user's project settings.
            using (var serialized = new UnityEditor.SerializedObject(UPilotFlowProjectSettings.instance))
            {
                var runtimeProperty = serialized.FindProperty("_runtimeTimeouts");
                Check(runtimeProperty != null, "runtime settings are persisted by Unity serialization");
                foreach (var item in captured.Runtime.Values())
                    Check(runtimeProperty.FindPropertyRelative(item.Key)?.intValue == item.Value, "serialized timeout " + item.Key);
                Check(serialized.FindProperty("_specialStepTimeouts")?.isArray == true, "special overrides are serialized");
            }
            Succeed();
        }
    }
}
#endif
