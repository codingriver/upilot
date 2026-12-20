using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Native plan client for one explicitly borrowed EditorWindow root.</summary>
    public static class FlowFixtureClient
    {
        /// <summary>Pure UI Action construction using an actual registered Step ID and literal parameters.</summary>
        public static string UiAction(string nodeId, string stepId, IReadOnlyDictionary<string, string> parameters,
            long timeoutMs, long cleanupTimeoutMs = 10000)
        {
            const string prefix = "upilot.flow.ui.";
            if (string.IsNullOrWhiteSpace(stepId) || !stepId.StartsWith(prefix, StringComparison.Ordinal))
                throw new ArgumentException("FLOW_UI_REGISTERED_STEP_ID_REQUIRED", nameof(stepId));
            var frozen = (parameters ?? throw new ArgumentNullException(nameof(parameters)))
                .ToDictionary(pair => pair.Key, pair => pair.Value ?? throw new ArgumentException("FLOW_UI_NULL_PARAMETER:" + pair.Key), StringComparer.Ordinal);
            string action = stepId.Substring(prefix.Length);
            if ((action == "press_key" || action == "press_key_combination")
                && (!frozen.TryGetValue("selector", out string selector) || string.IsNullOrWhiteSpace(selector)))
                throw new ArgumentException("FLOW_UI_EXPLICIT_KEYBOARD_SELECTOR_REQUIRED");
            return FlowPlanBuilder.Action(nodeId, stepId, FlowPlanBuilder.Json(FlowPlanBuilder.Object(
                ("contract", "upilot.flow.ui-action/1"), ("actionKey", "flow.ui.action/" + action),
                ("displayName", nodeId), ("parameters", frozen))), timeoutMs, cleanupTimeoutMs);
        }

        /// <summary>Bind the exact supplied root before validation. No host is acquired or action executed here.</summary>
        public static FlowPlanRequest BindRoot(VisualElement root, FlowPlanRequest request)
        {
            FlowExecutionService.RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            var plan = FlowJsonCodec.ParseObject(request.Json);
            if (FlowJsonSchema.Property(plan, "fixtureGroups") != null)
                throw new ArgumentException("FLOW_CLIENT_FIXTURE_GROUP_ALREADY_AUTHORED: use FlowClient for an explicitly bound plan.");
            var requirements = FlowFixtureRequirements.Native(plan);
            var binding = (Dictionary<string, object>)requirements.BorrowExact(root);
            var selections = FlowJsonSchema.Property(plan, "selection")?.Elements()
                .Select(item => FlowJsonSchema.Property(item, "selectionId")?.Value).ToArray();
            if (selections == null || selections.Length == 0 || selections.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("FLOW_CLIENT_SELECTION_REQUIRED");
            var group = FlowPlanBuilder.Object(("contractVersion", FlowFixtureGroup.RuntimeContractVersion),
                ("groupId", binding["groupId"]), ("selectionIds", selections), ("host", binding["host"]),
                ("uiSession", FlowPlanBuilder.Object(("providerId", binding["uiSessionProviderId"]))),
                ("budget", FlowPlanBuilder.Object(("acquireMs", binding["acquireMs"]), ("releaseMs", binding["releaseMs"]))),
                ("sharedStateSchema", binding["sharedStateSchema"]), ("sharedStateDefaults", binding["sharedStateDefaults"]),
                ("lifecyclePolicy", binding["lifecyclePolicy"]));
            FlowJsonCodec.SetProperty(plan, "fixtureGroups", FlowJsonCodec.ParseJson(FlowPlanBuilder.Json(new[] { group })));
            return new FlowPlanRequest(FlowJsonCodec.WriteJson(plan));
        }

        public static Task<FlowRunResult> RunAsync(VisualElement root, FlowPlanRequest request,
            CancellationToken cancellationToken = default)
        {
            FlowPlanRequest bound;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                bound = BindRoot(root, request);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); throw; }
            return FlowPlanClient.RunAsync(bound, cancellationToken);
        }
    }
}
