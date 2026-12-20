#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.fast_capture_flow_contract", Subtitle = "自动截图配置契约")]
    public sealed class FastCaptureFlowContractStep : FlowObjectStepBase
    {
        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> create) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string id, int index) { }
        }
        private static void Check(bool c, string detail) { if (!c) throw new InvalidOperationException("FASTCAPTURE_FLOW_CONTRACT: " + detail); }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            Check(FlowFastCaptureTarget.Normalize(": A.B ") == "editorWindow:A.B", "shorthand normalization");
            foreach (var selector in new[] { "", "auto", "GameView", "editorWindow:", ":A B", ":A:B", "camera", " :A.B", "\t" })
            {
                bool rejected = false;
                try { FlowFastCaptureTarget.Normalize(selector); } catch (FormatException) { rejected = true; }
                Check(rejected, "invalid selector accepted: " + selector);
            }
            foreach (var id in new[] { "upilot.fast_capture", "upilot.capture_snapshot", "upilot.flow.ui.screenshot", "upilot.flow.failure_snapshot" })
                Check(FlowFastCaptureTarget.ExcludedStep(id), "explicit screenshot exclusion");
            Check(!FlowFastCaptureTarget.ExcludedStep("business.cleanup"), "no name heuristic");
            var type = GetType();
            var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("ordinary",
                new FlowStepDescriptor { stepId = "ordinary", typeIdentity = type.AssemblyQualifiedName,
                    implementationRevision = type.Module.ModuleVersionId.ToString("D"), timeoutSeconds = 1, pollIntervalSeconds = .01 },
                true, () => new FastCaptureFlowContractStep(),
                () => new FlowStepMetadata { argumentSchema = "{}", inputSchema = "{}", outputSchema = "{}" }) }, e => { throw e; });
            var host = new Host(); var compiler = new FlowPlanCompiler(registry, host);
            FlowPlanRequest Request(string selector) => FlowPlanBuilder.SingleCase("capture",
                FlowPlanBuilder.Action("action", "ordinary", "{}", 1000, 1000, selector), FlowPlanBuilder.Sequence("finally"), 1000000);
            var plain = compiler.Compile(Request(null)); Check(plain.Ok, "plain compile");
            Check(!plain.Plan.CanonicalJson.Contains("fastcapturetarget"), "omission does not add a canonical field");
            foreach (string target in new[] { "gameView", "sceneView", "fixtureHost", ":A.B", "editorWindow:A.B" })
            {
                var compiled = compiler.Compile(Request(target));
                Check(compiled.Ok, string.Join(";", compiled.Diagnostics.Select(d => d.Message)));
                var action = (FlowAction)compiled.Plan.Cases[0].Normal;
                Check(action.FastCaptureTarget == FlowFastCaptureTarget.Normalize(target), "compiled selector");
                var restored = new FlowCompiledPlanReader().Read(compiled.Plan.CanonicalJson, compiled.Plan.HashFormat, compiled.Plan.PlanHash);
                Check(restored.Ok && restored.Plan.CanonicalJson == compiled.Plan.CanonicalJson, "accepted plan roundtrip");
                Check(compiled.Plan.PlanHash != plain.Plan.PlanHash, "selector is part of accepted identity");
            }
            foreach (string invalid in new[] { "null", "false", "{}", "[]", "\"\"" })
            {
                string json = Request("gameView").Json.Replace("\"gameView\"", invalid);
                Check(!compiler.Compile(new FlowPlanRequest(json)).Ok, "strict native selector type " + invalid);
            }
            var importer = new FlowYamlPlanImporter(registry, host);
            var options = new FlowYamlImportOptions(1000000, new Dictionary<string,string> { ["capturetest"] = "ordinary" });
            string yaml = "schemaVersion: 2\nname: capture\nsteps:\n  - action: capturetest\n    fastcapturetarget: ': A.B '\n";
            var imported = importer.Import(FlowYamlImportSource.FromText(yaml), options);
            Check(imported.Ok, string.Join(";", imported.Diagnostics.Select(d=>d.Message)));
            Check(imported.Request.Json.Contains("\"fastcapturetarget\":\"editorWindow:A.B\""), "YAML metadata propagated");
            Check(!imported.Request.Json.Contains("\"parameters\":{\"fastcapturetarget\""), "metadata not passed as business argument");
            foreach (string invalid in new[] { "null", "false", "{}", "[]" })
                Check(!importer.Import(FlowYamlImportSource.FromText(yaml.Replace("': A.B '", invalid)), options).Ok, "YAML rejects " + invalid);
            Succeed();
        }
    }
}
#endif
