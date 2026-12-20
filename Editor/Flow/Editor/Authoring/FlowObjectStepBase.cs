using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Object parameters and Case state on the existing JSON phased lifecycle. No private executor or recovery loop.</summary>
    public abstract class FlowObjectStepBase : FlowJsonStepBase, IFlowObjectStep
    {
        private FlowArgumentReader _prepared;
        private FlowJsonValue _preparedSource;
        public virtual string Validate(FlowStepContext context)
        {
            try
            {
                _prepared = FlowArgumentReader.Read(context.Arguments, Arguments);
                ValidateArguments(_prepared); _preparedSource = context.Arguments;
                return ValidationOk();
            }
            catch (FormatException error)
            { return ValidationError(error is FlowArgumentValidationException rejection ? rejection.Code : ArgumentInvalidCode, DiagnosticStepId + ".input: " + error.Message); }
        }
        public virtual void Execute(FlowStepContext context)
        {
            if (!ReferenceEquals(_preparedSource, context.Arguments))
                throw new InvalidOperationException("FLOW_OBJECT_ARGUMENTS_NOT_PREPARED");
            // Effective inputs are already frozen in the accepted occurrence; do not duplicate them in each phase receipt.
            ProposePhase(context.RunId, context.InstanceId, "begin", PhasePrefix + ".begin", "{}");
        }
        public virtual string Poll(FlowStepContext context) => base.Poll(context.RunId, context.InstanceId, "", "");
        public virtual string GetError(FlowStepContext context, string errorCode) => base.GetError(context.RunId, context.InstanceId, "", errorCode, "");
        public virtual void Cancel(FlowStepContext context) => base.Cancel(context.RunId, context.InstanceId, "", "");
        public virtual string Cleanup(FlowStepContext context) => base.Cleanup(context.RunId, context.InstanceId, "", "");
        public virtual string Restore(FlowStepContext context) => base.Restore(context.RunId, context.InstanceId, "", "");
        protected sealed override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments) => Begin(phase, phase.StepContext);
        protected sealed override void Observe(FlowCommittedPhase phase, FlowArgumentReader arguments) => Observe(phase, phase.StepContext);
        /// <summary>Use context.Arguments only; the executor has already resolved and validated every source.</summary>
        protected abstract void Begin(FlowCommittedPhase phase, FlowStepContext context);
        protected virtual void Observe(FlowCommittedPhase phase, FlowStepContext context) { }
    }
}
