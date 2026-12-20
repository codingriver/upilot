#if UNITY_EDITOR && UPILOT
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    public sealed partial class CheckpointJsonContractStep
    {
        private static void VerifyOwnedBindingExpectations(FlowSuiteCheckpointV2 checkpoint, Action guard)
        {
            var artifact = checkpoint.acceptedPlan;
            var decoded = new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat,
                artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
            Check(decoded.Ok, "owner context begins with a verified accepted artifact");
            var contextType = typeof(FlowV2CheckpointValidator).GetNestedType("VerifiedPlanContext", BindingFlags.NonPublic);
            var context = Activator.CreateInstance(contextType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { decoded.Plan, artifact }, null);
            var validate = typeof(FlowV2CheckpointValidator).GetMethod("ValidateOwnedSuite", BindingFlags.Static | BindingFlags.NonPublic);
            FlowCheckpointValidationResult Validate()
            {
                guard();
                return (FlowCheckpointValidationResult)validate.Invoke(null, new[] { (object)checkpoint, context });
            }
            void Invalid(string code, string label)
            {
                var result = Validate();
                Check(!result.StructurallyValid && result.Diagnostics.Any(item => item.Code == code), label);
            }
            Check(Validate().StructurallyValid && Validate().StructurallyValid, "owner expectations warm on real checkpoint");
            var record = checkpoint.activeChild.header.steps.Last(item => item.inputsFrozen && item.boundInputsJson.Contains("\"actual\":false"));
            string inputs = record.boundInputsJson, inputHash = record.boundInputsSha256;
            string sources = record.boundInputSourcesJson, sourceHash = record.boundInputSourcesSha256;
            long deadline = checkpoint.suite.deadlineUtcMs;
            string originalSource = artifact.sourceJson;
            try
            {
                record.boundInputsSha256 = new string('0', 64);
                Invalid("FLOW_CHECKPOINT_EVIDENCE_HASH", "warm exact text still compares the current expected hash");
                record.boundInputsSha256 = inputHash;
                record.boundInputsJson = "{\"actual\":false,}";
                record.boundInputsSha256 = FlowCanonicalJson.Hash(record.boundInputsJson);
                Check(!Validate().StructurallyValid, "changed malformed text with a matching hash must be strictly rejected");
                record.boundInputsJson = inputs; record.boundInputsSha256 = inputHash;
                record.boundInputsJson = inputs.Replace("\"actual\":false", "\"actual\":true");
                record.boundInputsSha256 = FlowCanonicalJson.Hash(record.boundInputsJson);
                Invalid("FLOW_CHECKPOINT_INPUT_PROVENANCE_INVALID", "warm owner rejects changed input with a valid hash");
                record.boundInputsJson = inputs; record.boundInputsSha256 = inputHash;
                record.boundInputSourcesJson = sources.Replace(checkpoint.activeChild.header.runId, "forged-run");
                Check(record.boundInputSourcesJson != sources, "fixture carries literal run provenance");
                record.boundInputSourcesSha256 = FlowCanonicalJson.Hash(record.boundInputSourcesJson);
                Invalid("FLOW_CHECKPOINT_INPUT_PROVENANCE_INVALID", "warm owner rejects changed source with a valid hash");
                record.boundInputSourcesJson = sources; record.boundInputSourcesSha256 = sourceHash;
                artifact.sourceJson += " ";
                Invalid("FLOW_CHECKPOINT_ACCEPTED_PLAN_CHANGED", "equivalent spelling cannot change the exact accepted artifact");
                artifact.sourceJson = originalSource;
                checkpoint.suite.deadlineUtcMs++;
                Check(!Validate().StructurallyValid, "owner cache cannot renew an original deadline");
            }
            finally
            {
                record.boundInputsJson = inputs; record.boundInputsSha256 = inputHash;
                record.boundInputSourcesJson = sources; record.boundInputSourcesSha256 = sourceHash;
                checkpoint.suite.deadlineUtcMs = deadline; artifact.sourceJson = originalSource;
            }
            Check(Validate().StructurallyValid, "rejected drafts cannot poison original expectations");
            VerifyBindingScopesAndOutputs(guard);
            VerifyEvidenceHashBounds(guard);
        }

        private static void VerifyEvidenceHashBounds(Action guard)
        {
            var type = typeof(FlowV2CheckpointValidator).GetNestedType("EvidenceHashes", BindingFlags.NonPublic);
            var cache = Activator.CreateInstance(type, true);
            var method = type.GetMethod("GetHash", BindingFlags.Instance | BindingFlags.NonPublic);
            string Hash(string json)
            {
                guard();
                try { return (string)method.Invoke(cache, new object[] { json }); }
                catch (TargetInvocationException error) { throw error.InnerException ?? error; }
            }
            const string original = "{\"value\":1}";
            Check(Hash(original) == FlowCanonicalJson.Hash(original) && Hash(original + " ") != Hash(original),
                "evidence computations key exact bytes including whitespace");
            foreach (string invalid in new[] { "{\"value\":1,}", "{\"value\":1,\"value\":2}", "[]", "{\"value\":NaN}" })
                Reject(() => Hash(invalid), "strict object evidence cannot be cached");
            void Bound()
            {
                var entries = (IDictionary)type.GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(cache);
                int characters = (int)type.GetField("_characters", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(cache);
                Check(entries.Count <= 256 && characters >= 0 && characters <= 1048576, "evidence hash cache remains bounded");
            }
            for (int index = 0; index < 270; index++) Hash("{\"value\":" + index + "}");
            Bound();
            for (int index = 0; index < 100; index++) Hash("{\"value\":\"" + new string('x', 12000) + index + "\"}");
            Bound();
            Check(Hash(original) == FlowCanonicalJson.Hash(original), "evicted evidence is strictly rebuilt");
        }

        private static void VerifyBindingScopesAndOutputs(Action guard)
        {
            const string schema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"}},\"required\":[\"value\"],\"additionalProperties\":false}";
            string metadata = "{\"supportsBoundInputs\":true,\"declared\":true,\"inputSchema\":" + schema + ",\"outputSchema\":" + schema + "}";
            FlowAction Action(string id, string operand) => new(id, "contract", "contract.type", "revision", "{}", "json", metadata,
                "{\"value\":" + operand + "}", 1000, 1000, 100, false);
            FlowPlan Plan(int value) => new("cache contract", new[] { new FlowCase("case", schema, "{}",
                new FlowSequence("normal", new FlowNode[] {
                    Action("literal", "{\"literal\":1}"), Action("input", "{\"input\":{\"name\":\"value\"}}"),
                    Action("producer", "{\"literal\":1}"),
                    Action("output", "{\"output\":{\"nodeId\":\"producer\",\"scope\":\"currentCase\",\"path\":\"/value\"}}"),
                    new FlowBoundedLoop("loop", 3, "{}", null, Action("loop-literal", "{\"literal\":1}"), 6000)
                }, 14000), new FlowSequence("finally", Array.Empty<FlowNode>(), 0), 20000) },
                new FlowSuite(new[] { new FlowCaseSelection("one", "case", "{\"value\":" + value + "}", 20000),
                    new FlowCaseSelection("two", "case", "{\"value\":2}", 20000) }), "{}", "{}", "{}", 40000, 40000, "{}", new string('a', 64));
            var plan = Plan(1);
            var type = typeof(FlowV2CheckpointValidator).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowCheckpointBindingValidator+Context", true);
            object Context(FlowPlan value) => Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { value }, null);
            var cache = Context(plan);
            var method = type.GetMethod("Resolve", BindingFlags.Instance | BindingFlags.NonPublic);
            FlowActionBindingResult Resolve(string node, FlowPredicateScope scope, IFlowPredicateOutputResolver output = null, object owner = null)
            {
                guard();
                return (FlowActionBindingResult)method.Invoke(owner ?? cache, new object[] { node, scope, output, new FlowPredicateEvaluator() });
            }
            var originalScope = new FlowPredicateScope("run", "one", "case", "activation");
            var first = Resolve("literal", originalScope);
            Check(first.Ok && first.InputsJson == "{\"value\":1}" && ReferenceEquals(first, Resolve("literal", originalScope)), "same immutable expectation is actually reused");
            foreach (var scope in new[] {
                new FlowPredicateScope("other-run", "one", "case", "activation"),
                new FlowPredicateScope("run", "two", "case", "activation"),
                new FlowPredicateScope("run", "one", "case", "other-activation") })
            {
                var current = Resolve("literal", scope);
                Check(current.Ok && current.SourcesJson != first.SourcesJson, "run, selection and activation each retain exact provenance");
            }
            Check(!Resolve("literal", new FlowPredicateScope("run", "one", "wrong-case", "activation")).Ok, "Case identity cannot borrow cached bindings");
            Check(!Resolve("literal", new FlowPredicateScope("run", "one", "case", "activation", "loop", "loop-activation", 0)).Ok, "non-loop action rejects cached loop scope");
            var loop = Resolve("loop-literal", new FlowPredicateScope("run", "one", "case", "activation", "loop", "loop-activation", 0));
            foreach (var scope in new[] {
                new FlowPredicateScope("run", "one", "case", "activation", "loop", "other-loop-activation", 0),
                new FlowPredicateScope("run", "one", "case", "activation", "loop", "loop-activation", 1) })
                Check(Resolve("loop-literal", scope).SourcesJson != loop.SourcesJson, "loop activation and iteration each change provenance");
            Check(!Resolve("loop-literal", new FlowPredicateScope("run", "one", "case", "activation", "wrong-loop", "loop-activation", 0)).Ok, "loop definition cannot borrow cached bindings");
            Check(Resolve("input", originalScope).InputsJson == "{\"value\":1}"
                && Resolve("input", new FlowPredicateScope("run", "two", "case", "activation")).InputsJson == "{\"value\":2}"
                && Resolve("input", originalScope, owner: Context(Plan(9))).InputsJson == "{\"value\":9}", "node, selected inputs and separate plans stay isolated");

            var resolver = new ChangingBindingOutput();
            Check(Resolve("output", originalScope, resolver).InputsJson == "{\"value\":1}", "original committed producer");
            resolver.Value = 7;
            Check(Resolve("output", originalScope, resolver).InputsJson == "{\"value\":7}", "changed producer output is resolved again");
            resolver.Committed = false; Check(!Resolve("output", originalScope, resolver).Ok, "uncommitted producer is not cached"); resolver.Committed = true;
            resolver.Cleanup = false; Check(!Resolve("output", originalScope, resolver).Ok, "unverified producer is not cached"); resolver.Cleanup = true;
            resolver.BadHash = true; Check(!Resolve("output", originalScope, resolver).Ok, "producer bytes are still hashed"); resolver.BadHash = false;
            resolver.WrongIdentity = true; Check(!Resolve("output", originalScope, resolver).Ok, "producer identity is still checked"); resolver.WrongIdentity = false;
            Check(Resolve("output", originalScope, resolver).Ok && resolver.Calls == 7, "rejected producer can recover without stale output reuse");

            void Bound()
            {
                var entries = (IDictionary)type.GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(cache);
                int characters = (int)type.GetField("_characters", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(cache);
                Check(entries.Count <= 256 && characters >= 0 && characters <= 1048576, "owner expectations remain bounded");
            }
            for (int index = 0; index < 270; index++) Resolve("literal", new FlowPredicateScope("bounded-" + index, "one", "case", "activation"));
            Bound();
            for (int index = 0; index < 90; index++) Resolve("literal", new FlowPredicateScope(new string('x', 4096) + index, "one", "case", "activation"));
            Bound();
            Check(Resolve("literal", originalScope).SourcesJson == first.SourcesJson, "evicted values are rebuilt exactly");
            Check(!ReferenceEquals(first, Resolve("literal", originalScope, owner: Context(plan))), "new owner cannot retain another owner's cache");
        }

        private sealed class ChangingBindingOutput : IFlowPredicateOutputResolver
        {
            internal int Value = 1, Calls;
            internal bool Committed = true, Cleanup = true, BadHash, WrongIdentity;
            public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query)
            {
                Calls++;
                string json = "{\"value\":" + Value + "}";
                return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available,
                    new FlowPredicateOutputOccurrence(query.PlanHash, query.Scope, WrongIdentity ? "wrong" : query.ProducerNodeId,
                        query.TypeIdentity, query.ImplementationRevision, "producer-occurrence", FlowPredicateProducerOutcome.Succeeded,
                        Committed, Cleanup, json, BadHash ? new string('0', 64) : FlowCanonicalJson.Hash(json)));
            }
        }
    }
}
#endif
