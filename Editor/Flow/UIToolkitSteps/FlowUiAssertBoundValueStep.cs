using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.assert_bound_value", Subtitle = "验证 UI Toolkit 绑定值", Description = "在原始已提交阶段观察精确绑定的内置字段值；不支持推断或自定义 getter。")]
    public sealed class FlowUiAssertBoundValueStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Operation = "flow.ui.bound-value.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _property, _expected, _infer;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private VisualElement _scope;
        private bool _observed;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, observationTicketId, childRunId, instanceId, operationId, propertyPath;
            public bool boundValueObserved, boundValueMatched;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}",
        };
        private static (FlowUiSelector Selector, string Property, string Expected, string Infer) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/assert_bound_value")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "property", "expected", "infer", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string property = FlowCapabilityJson.String(parameters, "property");
            string infer = FlowCapabilityJson.String(parameters, "infer", fallback: null);
            FlowUiBoundValueAssertion.ValidatePolicy(property, infer);
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)), property,
                FlowStepJsonCodec.RequiredString(parameters, "expected", false), infer);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_BOUND_VALUE_ARGUMENT_UNSUPPORTED", "Bound-value assertion arguments or migration policy are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            var parsed = Parse(arguments); _selector = parsed.Selector; _property = parsed.Property; _expected = parsed.Expected; _infer = parsed.Infer;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            PrepareScope(runId, instanceId, contextJson); Propose(runId, instanceId, "bound0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_scope != null) _root.RequireTarget(_scope);
        }
        private void PrepareScope(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson); if (_scope != null) return;
            var scope = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(scope)) return;
            PreviewElement(scope, true);
            _root.RequireTarget(scope); _scope = scope;
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key, Operation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, Operation); FlowStepServices.Current.RequireMainThread();
            if (_observed) throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_OBSERVATION_REPLAY_FORBIDDEN");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                throw new InvalidOperationException("FLOW_UI_PHASE_BINDING_STALE");
            void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
            Guard(); PrepareScope(phase.RunId, phase.InstanceId, phase.ContextJson);
            if (_scope == null || !ElementVisibilityEvaluator.IsVisible(_scope)) return;
            _observed = true;
            var assertion = FlowUiBoundValueAssertion.Freeze(_root, _scope, _property, _expected, _infer);
            bool matched = assertion.Matches(); Guard();
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
                contract = "upilot.flow.ui.bound-value-observation/1", bindingToken = _bindingToken, observationTicketId = phase.TicketId,
                childRunId = phase.RunId, instanceId = phase.InstanceId, operationId = phase.OperationId,
                propertyPath = assertion.PropertyPath, boundValueObserved = true, boundValueMatched = matched }));
            Guard();
            if (matched) Succeed();
            else { Fail("FLOW_UI_BOUND_VALUE_MISMATCH", "The exact bound builtin-field value did not match; values are omitted.", "[UPilot Flow] Exact bound builtin-field value did not match; values are omitted."); }
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || previous.Operation != Operation)
                throw new InvalidOperationException("FLOW_UI_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "bound" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
    }
}
