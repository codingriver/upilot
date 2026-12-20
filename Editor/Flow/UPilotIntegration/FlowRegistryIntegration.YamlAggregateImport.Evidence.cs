using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration
    {
        private static void AggregateInjectEvidence(XElement sourcePlan, string sourcePath, XElement profile,
            IFlowStepRegistry registry, List<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            if (sourcePlan.Descendants().Any(value => FlowJsonSchema.Name(value) == "stepId" && value.Value == "upilot.flow.ui.screenshot"))
                diagnostics.Add(AggDiagnostic("FLOW_YAML_SCREENSHOT_RESOURCE", sourcePath + "::$steps.screenshot",
                    "Authored screenshots use the original trusted Snapshot resource and artifact store. Name, tag and filename remain display metadata; requestKey/outputDirectory remain executor-owned. No focused-window substitution for an accepted fixture, full-display fallback or texture fallback is performed."));
            if (!AggBool(AggField(profile, "runOptions"), "ScreenshotOnFailure")) return;
            const string stepId = "upilot.flow.failure_snapshot";
            if (!registry.TryGet(stepId, out _))
            {
                diagnostics.Add(AggDiagnostic("FLOW_YAML_FAILURE_SNAPSHOT_UNAVAILABLE", sourcePath + "::$options.runOptions.ScreenshotOnFailure",
                    "The original failure Snapshot Step is not registered; the requested evidence policy cannot be lowered.", true));
                return;
            }
            var rows = AggField(sourcePlan, "selection").Elements().ToArray();
            var groups = AggField(sourcePlan, "fixtureGroups")?.Elements().ToArray() ?? Array.Empty<XElement>();
            var identifiers = new HashSet<string>(sourcePlan.Descendants().Where(value => FlowJsonSchema.Name(value) == "nodeId").Select(value => value.Value), StringComparer.Ordinal);
            var sourceMap = AggField(sourcePlan, "sourceMap");
            foreach (var definition in AggField(sourcePlan, "caseDefinitions").Elements())
            {
                string caseId = AggText(AggField(definition, "caseId"));
                string stem = caseId.Substring(0, Math.Min(caseId.Length, 80)) + "__" + AggHash(caseId).Substring(0, 16);
                string actionId = stem + "_failure_snapshot", wrapperId = stem + "_failure_finally";
                if (!identifiers.Add(actionId) || !identifiers.Add(wrapperId))
                    throw new FormatException("FLOW_YAML_FAILURE_SNAPSHOT_NODE_COLLISION");
                var selectionIds = rows.Where(row => AggText(AggField(row, "caseId")) == caseId)
                    .Select(row => AggText(AggField(row, "selectionId"))).ToArray();
                var fixtureCounts = selectionIds.Select(id => groups.Count(group => AggField(group, "selectionIds").Elements().Any(value => value.Value == id))).ToArray();
                if (fixtureCounts.Any(count => count > 1) || fixtureCounts.Any(count => count == 0) && fixtureCounts.Any(count => count == 1))
                    throw new FormatException("FLOW_YAML_FAILURE_SNAPSHOT_FIXTURE_SCOPE_AMBIGUOUS");
                string targetPolicy = fixtureCounts.Length > 0 && fixtureCounts.All(count => count == 1) ? "fixture-host" : "focused-window";
                var action = FlowJsonCodec.ParseObject(AggJson(AggMap(("kind", "Action"), ("nodeId", actionId), ("stepId", stepId),
                    ("arguments", AggMap(("contract", "upilot.flow.failure-snapshot/1"), ("targetPolicy", targetPolicy))),
                    ("timeoutMs", 20000), ("cleanupTimeoutMs", 10000), ("pollIntervalMs", 0), ("allowSkipped", true))));
                var final = AggField(definition, "finally");
                var wrapper = FlowJsonCodec.ParseObject(AggJson(AggMap(("kind", "Sequence"), ("nodeId", wrapperId))));
                AggPutNode(wrapper, "children", AggArray(new[] { action, new XElement(final) }));
                AggPutNode(definition, "finally", wrapper);
                foreach (string id in new[] { actionId, wrapperId })
                    // Synthetic policy has no authored line/column. Omit unknown positions;
                    // zero violates the same strict source-map contract as any authored node.
                    AggPut(sourceMap, id, AggMap(("sourcePath", sourcePath + "::$options.runOptions.ScreenshotOnFailure")));
            }
            diagnostics.Add(AggDiagnostic("FLOW_YAML_FAILURE_SNAPSHOT_POLICY", sourcePath + "::$options.runOptions.ScreenshotOnFailure",
                "One original run-owned Snapshot is the first Finally item for each failed case; trusted pixels require the exact selected host to remain focused. No failure or no focused selected target records an allowed Skip. Snapshot failures retain the original hard Finally safety boundary and can skip later teardown. This does not reproduce per-action legacy screenshots or fallback textures."));
        }
    }
}
