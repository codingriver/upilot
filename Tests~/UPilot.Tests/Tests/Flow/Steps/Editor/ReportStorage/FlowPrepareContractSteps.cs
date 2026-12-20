#if UNITY_EDITOR && UPILOT
using System;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.prepare.record", Subtitle = "记录准备步骤执行路径", Description = "作为准备入口选择的执行凭据，仅记录实际执行过的步骤。", TimeoutSeconds = 10)]
    public sealed class FlowPrepareRecordStep : FlowObjectStepBase, IFlowPrepareStep
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("label", "").Boolean("matches", false).Boolean("matchThrows", false).Integer("value", 0);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("value");
        public bool MatchPrepareState(FlowPrepareContext context)
        {
            if (context.Arguments.Boolean("matchThrows")) throw new InvalidOperationException("PREPARE_EXPECTED_MATCH_FAILURE");
            return context.Arguments.Boolean("matches");
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string trail = context.Case.State.Get("prepare.trail")?.String() ?? "";
            context.Case.State.Set("prepare.trail", trail + context.Arguments.String("label") + ",");
            context.PublishOutput("value", context.Arguments.Integer("value"));
            Succeed();
        }
    }
    [FlowStep("acceptance.prepare.assert", Subtitle = "验证准备入口与输出", Description = "验证必须执行与实际执行的精确路径，以及通过别名引用的输出。", TimeoutSeconds = 10)]
    public sealed class FlowPrepareAssertStep : FlowObjectStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("expected", "").Integer("actual", 0).Integer("expectedValue", 0);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string actual = context.Case.State.Get("prepare.trail")?.String() ?? "";
            if (actual != context.Arguments.String("expected"))
                throw new InvalidOperationException("PREPARE_PATH: expected=" + context.Arguments.String("expected") + "; actual=" + actual);
            if (context.Arguments.Integer("actual") != context.Arguments.Integer("expectedValue"))
                throw new InvalidOperationException("PREPARE_OUTPUT_ALIAS");
            Succeed();
        }
    }
}
#endif
