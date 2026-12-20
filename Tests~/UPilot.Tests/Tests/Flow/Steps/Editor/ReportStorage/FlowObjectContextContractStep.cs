#if UNITY_EDITOR && UPILOT
using System;
using System.Linq;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_object_context", Subtitle = "验证对象步骤上下文", Description = "验证 Case 共享状态、冻结的对象步骤参数和回调归属。")]
    public sealed class FlowObjectContextContractStep : FlowObjectStepBase
    {
        private FlowStepContext _context;
        private FlowJsonValue _arguments, _before;
        private int _polls, _observations;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("operation", "seed", allowed: new[] { "seed", "consume", "observe", "verify", "afterReload", "iteration", "verifyLoop", "fail", "verifyFailure" })
            .Integer("value", 0).Integer("defaulted", 17).String("text", "A/雪\"\\\n");
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("value").Boolean("verified");
        private static void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException("FLOW_OBJECT_CONTEXT_CONTRACT: " + message); }
        private static void Denied(Action action)
        {
            try { action(); } catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("FLOW_OBJECT_CONTEXT_CONTRACT: mutation escaped its callback owner");
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _context = context; _arguments = context.Arguments;
            Check(ReferenceEquals(context, context.Case.Steps[context.InstanceId]), "same occurrence view");
            Check(ReferenceEquals(context.Arguments, context.Inputs), "same effective input object");
            Check(context.Arguments.Integer("defaulted") == 17, "schema default materialized");
            Check(context.Case.Inputs.Integer("seed") == context.Arguments.Integer("value"), "large integer Case binding and precedence");
            Check(context.Arguments.String("text") == "A/雪\"\\\n", "Unicode and escapes");
            Check(!context.Outputs.Contains("value"), "pending outputs invisible");
            string operation = context.Arguments.String("operation");
            var state = context.Case.State;
            if (operation == "seed")
            {
                Check(!state.Contains("value"), "new Case state isolated");
                state.Set("value", context.Arguments.Property("value"));
                state.Set("null", FlowJsonValue.Null);
                state.Set("tree", FlowJsonValue.EmptyObject.With("items", FlowJsonValue.ArrayValue(FlowJsonValue.From(1L), FlowJsonValue.Null)));
                _before = state.Snapshot;
                state.Set("temporary", true); state.Remove("temporary");
                Check(!_before.Contains("temporary") && !state.Contains("temporary"), "immutable snapshot and CRUD");
                context.SaveCheckpoint(FlowJsonValue.EmptyObject.With("saved", FlowJsonValue.From(true)));
                Check(context.Checkpoint.Boolean("saved"), "current draft checkpoint read");
                Denied(() => state.Set("__upilot_focus_budgets_v1", FlowJsonValue.EmptyObject));
                var roundtrip = FlowAuthoringServices.ParseValue(context.Arguments.ToJson());
                Check(roundtrip.Integer("value") == context.Arguments.Integer("value"), "JSON roundtrip precision");
                Check(FlowAuthoringServices.ParseValue("{\"x\":null}").Property("x").IsNull, "explicit null");
                try { FlowAuthoringServices.ParseValue("{\"x\":1,\"x\":2}"); throw new InvalidOperationException("duplicate accepted"); }
                catch (FormatException) { }
                try { FlowJsonValue.Null.Integer(); throw new InvalidOperationException("null coerced"); }
                catch (FormatException) { }
                try { FlowArgumentReader.Read(context.Arguments, maxLength: 2); throw new InvalidOperationException("size budget bypassed"); }
                catch (FormatException) { }
                try { FlowArgumentReader.Read(state.Get("tree"), maxDepth: 1); throw new InvalidOperationException("depth budget bypassed"); }
                catch (FormatException) { }
                foreach (string invalid in new[] {
                    "{\"ok\":true,\"diagnostics\":[{\"severity\":\"warning\",\"code\":\"X\"}]}",
                    "{\"ok\":true,\"diagnostics\":[{\"severity\":\"invalid\",\"code\":\"X\",\"message\":\"x\"}]}",
                    "{\"ok\":false,\"diagnostics\":[]}",
                    "{\"ok\":true,\"diagnostics\":[],\"deferredFields\":[\"value\"]}" })
                {
                    try { CodingRiver.UPilot.Flow.Core.FlowStepCallbackCodec.Validation(invalid); throw new InvalidOperationException("invalid validator accepted"); }
                    catch (FormatException) { }
                }
            }
            else if (operation == "iteration")
            {
                state.Set("iterations", (state.Get("iterations")?.Integer() ?? 0) + 1);
                var peers = context.Case.Steps.Values.Where(item => item.NodeId == context.NodeId).ToArray();
                Check(peers.Select(item => item.InstanceId).Distinct().Count() == peers.Length, "loop occurrence identities");
            }
            else
            {
                Check(state.Get("value").Integer() == context.Arguments.Integer("value"), "shared value survives steps/reload");
                Check(state.Get("null").IsNull && state.Get("tree").Property("items").Items[1].IsNull, "nested state survives");
                var seed = context.Case.Steps.Values.First(item => item.Arguments.String("operation") == "seed");
                Check(ReferenceEquals(seed.Case, context.Case), "one Case context");
                Check(seed.Outputs.Integer("value") == context.Arguments.Integer("value"), "only committed predecessor output");
                Denied(() => seed.PublishOutput("value", 99L));
                if (operation == "consume" || operation == "observe" || operation == "verify")
                    Check(state.Get("legacy").Boolean(), "legacy writer visible");
                if (operation == "verifyLoop") Check(state.Get("iterations").Integer() == 2, "two loop occurrences completed");
                if (operation == "verifyFailure")
                {
                    var failed = context.Case.Steps.Values.Single(item => item.Arguments.String("operation") == "fail");
                    Check(failed.Outputs.Properties.Count == 0, "failed output stays unpublished");
                    Check(state.Get("cancelObserved").Boolean() && state.Get("failureCleanup").Boolean(), "cancel and cleanup completed");
                }
                if (operation == "verify")
                {
                    Check(state.Get("observations").Integer() == 2, "continuations completed");
                    state.Remove("legacy"); Check(!state.Contains("legacy"), "delete shared state");
                }
            }
            context.PublishOutput("value", context.Arguments.Property("value"));
            context.PublishOutput("verified", true);
            Check(!context.Outputs.Contains("verified"), "uncommitted output cannot be read");
            if (operation == "fail") Fail("FLOW_OBJECT_EXPECTED_FAILURE", "Expected object callback failure.");
            else if (operation != "observe") Succeed();
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            Check(ReferenceEquals(_context, context) && ReferenceEquals(_arguments, context.Arguments), "prepared arguments reused across phases");
            context.Case.State.Set("observations", (long)++_observations);
            if (_observations == 2) Succeed();
        }
        public override string Poll(FlowStepContext context)
        {
            _polls++;
            Check(ReferenceEquals(_arguments, context.Arguments), "Poll reuses input object");
            Denied(() => context.Case.State.Set("forbidden", true));
            return base.Poll(context);
        }
        public override string GetError(FlowStepContext context, string code)
        {
            Check(ReferenceEquals(_arguments, context.Arguments), "GetError reuses input object");
            Denied(() => context.Case.State.Set("forbidden", true));
            return base.GetError(context, code);
        }
        public override void Cancel(FlowStepContext context)
        {
            Check(ReferenceEquals(_arguments, context.Arguments), "Cancel reuses input object");
            context.Case.State.Set("cancelObserved", true);
            base.Cancel(context);
        }
        public override string Cleanup(FlowStepContext context)
        {
            Check(_polls > 0 && ReferenceEquals(_arguments, context.Arguments), "cleanup reuses original arguments");
            if (context.Arguments.String("operation") == "fail") context.Case.State.Set("failureCleanup", true);
            return base.Cleanup(context);
        }
    }

    [FlowStep("acceptance.flow_object_probe", Subtitle = "探测对象步骤上下文", Description = "只读查询共享迭代状态，不修改该状态。")]
    public sealed class FlowObjectProbeStep : FlowReadOnlyStepBase, IFlowObjectStep, IFlowStepMetadataProvider, IFlowReadOnlyStep
    {
        public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata {
            readOnly = true, allowedModes = new[] { "edit", "play", "paused" },
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"again\":{\"type\":\"boolean\"}},\"required\":[\"again\"],\"additionalProperties\":false}" };
        public string Validate(FlowStepContext context) => ValidationOk();
        public override void Execute(string run, string instance, string context, string arguments) =>
            throw new InvalidOperationException("Object probe requires the object callback contract.");
        public void Execute(FlowStepContext context)
        { context.PublishOutput("again", (context.Case.State.Get("iterations")?.Integer() ?? 0) < 2); Succeed(); }
        public string Poll(FlowStepContext c) => Poll(c.RunId, c.InstanceId, "", "");
        public string GetError(FlowStepContext c, string code) => GetError(c.RunId, c.InstanceId, "", code, "");
        public void Cancel(FlowStepContext c) => Cancel(c.RunId, c.InstanceId, "", "");
        public string Cleanup(FlowStepContext c) => Cleanup(c.RunId, c.InstanceId, "", "");
        public string Restore(FlowStepContext c) => Restore(c.RunId, c.InstanceId, "", "");
    }

    [FlowStep("acceptance.flow_legacy_assertion_override", Subtitle = "验证旧版断言重写", Description = "验证现有断言子类仍调用其旧版 Execute 重写。")]
    public sealed class FlowLegacyAssertionOverrideStep : OutputAssertionStep
    {
        protected override string ValueType => "integer";
        public override void Execute(string run, string instance, string context, string arguments)
        { PublishOutput(run, instance, "matched", "true"); Succeed(); }
    }

    [FlowStep("acceptance.flow_object_legacy", Subtitle = "验证对象步骤旧版兼容", Description = "验证使用字符串回调的旧版 Step 能与同一已接受 Case 的状态互操作。")]
    public sealed class FlowObjectLegacyContractStep : FlowJsonStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Integer("value", 0);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("value");
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            var context = FlowAuthoringServices.ParseValue(phase.ContextJson);
            if (context.Property("shared").Integer("value") != arguments.Integer("value"))
                throw new InvalidOperationException("FLOW_OBJECT_CONTEXT_CONTRACT: legacy shared/input mismatch");
            SaveSharedValue(phase.RunId, phase.InstanceId, "legacy", "true");
            Output(phase, "value", arguments.Integer("value")); Succeed();
        }
    }
}
#endif
