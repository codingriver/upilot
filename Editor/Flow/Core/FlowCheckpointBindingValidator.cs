using System;
using System.Linq;
using System.Collections.Generic;
using BindingKey = System.ValueTuple<string, string, string, string, string, string, string, System.ValueTuple<int>>;

namespace CodingRiver.UPilot.Flow.Core
{
    // Rebuild only from the immutable accepted inputs and earlier exact committed records.
    // No Step factory, IO, control advancement or new output can participate in this comparison.
    internal static class FlowCheckpointBindingValidator
    {
        // Owner-local expectations, never checkpoint acceptance. Only literal/selected-input
        // results depend entirely on this immutable Plan and the complete scope. Output
        // operands must inspect the current earlier committed record on every validation.
        internal sealed class Context
        {
            private const int MaxEntries = 256, MaxCharacters = 1048576;
            internal FlowPlan Plan { get; }
            private readonly object _gate = new();
            private readonly Dictionary<BindingKey, (FlowActionBindingResult Result, int Characters)> _cache = new();
            private readonly Queue<BindingKey> _order = new();
            private int _characters;

            internal Context(FlowPlan plan) { Plan = plan ?? throw new ArgumentNullException(nameof(plan)); }

            internal FlowActionBindingResult Resolve(string nodeId, FlowPredicateScope scope,
                IFlowPredicateOutputResolver outputs, FlowPredicateEvaluator evaluator)
            {
                if (scope == null) return evaluator.ResolveActionBindings(Plan, nodeId, scope, outputs);
                var key = new BindingKey(nodeId, scope.RunId, scope.SelectionId, scope.CaseId,
                    scope.CaseActivationId, scope.LoopDefinitionId, scope.LoopActivationId, new ValueTuple<int>(scope.Iteration));
                lock (_gate) if (_cache.TryGetValue(key, out var cached)) return cached.Result;
                // No parsing, output resolver, IO or external callback runs under the cache lock.
                var result = evaluator.ResolveActionBindings(Plan, nodeId, scope, outputs);
                if (!result.Ok || result.Operands.Any(item => item.Kind != "literal" && item.Kind != "input")) return result;
                long characters = Size(nodeId) + ScopeSize(scope) + Size(result.InputsJson) + Size(result.InputsSha256)
                    + Size(result.SourcesJson) + Size(result.SourcesSha256);
                foreach (var item in result.Operands)
                    characters += Size(item.Kind) + Size(item.Reference) + ScopeSize(item.Scope) + Size(item.JsonPointer)
                        + Size(item.OccurrenceId) + Size(item.ValueJson) + Size(item.SourceSha256);
                if (characters > MaxCharacters) return result;
                lock (_gate)
                {
                    if (_cache.ContainsKey(key)) return result;
                    while (_cache.Count >= MaxEntries || _characters + characters > MaxCharacters)
                    {
                        var old = _order.Dequeue(); _characters -= _cache[old].Characters; _cache.Remove(old);
                    }
                    _cache.Add(key, (result, (int)characters)); _order.Enqueue(key); _characters += (int)characters;
                }
                return result;
            }
            private static long Size(string value) => value?.Length ?? 0;
            private static long ScopeSize(FlowPredicateScope scope) => Size(scope.RunId) + Size(scope.SelectionId)
                + Size(scope.CaseId) + Size(scope.CaseActivationId) + Size(scope.LoopDefinitionId) + Size(scope.LoopActivationId);
        }

        internal static void Validate(FlowCheckpointBinding binding, Context context = null)
        {
            if (binding.Envelope.phaseProtocolVersion == 0) return;
            if (context != null && !ReferenceEquals(context.Plan, binding.Plan))
                throw new InvalidOperationException("FLOW_CHECKPOINT_BINDING_CONTEXT_PLAN_MISMATCH");
            var child = binding.Envelope.activeChild;
            var outputs = new FlowAcceptedOutputResolver(binding.Plan, binding.Envelope);
            var evaluator = new FlowPredicateEvaluator(binding.Plan);
            foreach (var occurrence in child.occurrences)
            {
                var record = child.header.steps[occurrence.recordIndex];
                if (!record.inputsFrozen) continue;
                var inner = occurrence.loopAncestry.LastOrDefault();
                var scope = new FlowPredicateScope(child.header.runId, binding.Selection.SelectionId,
                    binding.Case.CaseId, binding.Control.CaseActivationId, inner?.nodeId ?? "",
                    inner?.activationId ?? "", inner?.iteration ?? -1);
                var resolver = outputs.BeforeRecord(occurrence.recordIndex);
                var result = context == null ? evaluator.ResolveActionBindings(binding.Plan, occurrence.nodeId, scope, resolver)
                    : context.Resolve(occurrence.nodeId, scope, resolver, evaluator);
                if (!result.Ok)
                    throw new FlowCheckpointValidationException("FLOW_CHECKPOINT_INPUT_PROVENANCE_INVALID",
                        "activeChild.header.steps[" + occurrence.recordIndex + "]", "Frozen inputs cannot be established from their original accepted scope.", result.Exception);
                FlowCheckpointChecks.Require(record.boundInputsJson == result.InputsJson
                    && record.boundInputsSha256 == result.InputsSha256 && record.boundInputSourcesJson == result.SourcesJson
                    && record.boundInputSourcesSha256 == result.SourcesSha256,
                    "FLOW_CHECKPOINT_INPUT_PROVENANCE_INVALID", "activeChild.header.steps[" + occurrence.recordIndex + "]",
                    "Frozen input values, source coordinates and original source hashes must all match.");
            }
        }
    }
}
