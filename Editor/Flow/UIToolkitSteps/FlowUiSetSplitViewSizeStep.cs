using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.set_split_view_size", Subtitle = "设置 UI Toolkit 分栏大小", PollIntervalSeconds = 0, Description = "设置精确 TwoPaneSplitView 中原有固定面板的初始尺寸，并使用原始票据分别回读内联样式和属性；不写最小尺寸、不切换面板、不拖拽，也不据此声称布局已完成。")]
    public sealed class FlowUiSetSplitViewSizeStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.split.dimension.set", ObserveOperation = "flow.ui.split.dimension.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _setterTicket;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiSplitSizeRequest _request;
        private FlowUiSplitSizeBinding _binding;
        private VisualElement _target;
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, expectedSizeChange, readbackMatched, mutationUnverified;
            public int pane;
            public float beforeSize, expectedSize;
            public string orientation;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, FlowUiSplitSizeRequest Request) Parse(string arguments)
        {
            FlowUiSplitSizeBinding.RequireAuditedVersion();
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/set_split_view_size")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "size", "pane", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)),
                FlowUiSplitSizeRequest.Parse(FlowCapabilityJson.String(parameters, "size", required: true), FlowCapabilityJson.String(parameters, "pane", fallback: null)));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_SPLIT_ARGUMENT_UNSUPPORTED", "Split size arguments or audited Unity line are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            var parsed = Parse(arguments); _selector = parsed.Selector; _request = parsed.Request;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "split0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_SPLIT_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_binding != null) return;
            var target = _target ?? FlowUiSelector.Unique(_selector.Find(_root));
            _target ??= target; // A delayed public setup never authorizes a replacement selector result.
            _root.RequireTarget(target);
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            // Only wait for the builtin public setup facts; never repair/reinitialize the control.
            if (target.GetType() == typeof(TwoPaneSplitView))
            {
                var split = (TwoPaneSplitView)target;
                if (split.childCount == 2 && (split.fixedPane == null || split.flexedPane == null)) return;
                float width = split.resolvedStyle.width, height = split.resolvedStyle.height;
                if (float.IsNaN(width) || float.IsInfinity(width) || width <= 0
                    || float.IsNaN(height) || float.IsInfinity(height) || height <= 0) return;
            }
            _binding = FlowUiSplitSizeBinding.Freeze(_root, target, _request);
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.split-initial-dimension/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, setterTicketId = _setterTicket, observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "",
            typedSetterDispatched = _binding.Dispatched, expectedSizeChange = _binding.ExpectedSizeChange, readbackMatched = matched, mutationUnverified = _binding.MutationUnverified,
            pane = _binding.Pane, beforeSize = _binding.BeforeSize, expectedSize = _binding.ExpectedSize, orientation = _binding.Orientation }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_SPLIT_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_SPLIT_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket) throw new InvalidOperationException("FLOW_UI_SPLIT_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_SPLIT_READBACK_MISMATCH", "Exact original split initial dimension and inline pane dimension did not match."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket)) throw new InvalidOperationException("FLOW_UI_SPLIT_REPLAY_FORBIDDEN");
                _setterTicket = phase.TicketId; _binding.ApplyOnce(Guard); Guard(); SaveReceipt(phase, false);
            }
            catch { _frozen = true; throw; } // Never retry, replace the original target or compensate.
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != SetOperation && previous.Operation != ObserveOperation)
                throw new InvalidOperationException("FLOW_UI_SPLIT_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "split" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!_frozen && _binding?.MutationUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_SPLIT_READBACK_UNVERIFIED",
                "[UPilot Flow] Split assignment/continuation remains unverified; cleanup performs no setter, style/min write, pane switch, restoration, replacement target or Host operation.");
        }
    }
}
