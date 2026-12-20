using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.resize_column", Subtitle = "设置 UI Toolkit 列宽", PollIntervalSeconds = 0, Description = "将精确 MultiColumnListView 的 Column.width 设置为请求的像素值，并使用原始票据独立回读属性；不派发指针拖拽，也不据此验证表头／单元格最终布局、排序或数据正确性。")]
    public sealed class FlowUiResizeColumnStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.column.width.set", ObserveOperation = "flow.ui.column.width.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _setterTicket;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiColumnWidthRequest _request;
        private FlowUiColumnWidthBinding _binding;
        private VisualElement _target;
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, expectedWidthChange, readbackMatched, mutationUnverified;
            public int columnIndex;
            public float beforeWidth, expectedWidth;
            public string columnName, columnTitle;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, FlowUiColumnWidthRequest Request) Parse(string arguments)
        {
            FlowUiColumnWidthBinding.RequireAuditedVersion();
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/resize_column")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "width", "column", "index", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)),
                FlowUiColumnWidthRequest.Parse(FlowCapabilityJson.String(parameters, "width", required: true), FlowCapabilityJson.String(parameters, "column", fallback: null), FlowCapabilityJson.String(parameters, "index", fallback: null)));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_COLUMN_ARGUMENT_UNSUPPORTED", "Column requested-width arguments or audited Unity line are unsupported.", error);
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
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "column0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_COLUMN_BINDING_MISSING");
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
            _binding = FlowUiColumnWidthBinding.Freeze(_root, target, _request);
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.column-requested-width/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, setterTicketId = _setterTicket, observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "",
            typedSetterDispatched = _binding.Dispatched, expectedWidthChange = _binding.ExpectedWidthChange, readbackMatched = matched, mutationUnverified = _binding.MutationUnverified,
            columnIndex = _binding.Index, beforeWidth = _binding.BeforeWidth, expectedWidth = _binding.ExpectedWidth, columnName = _binding.ColumnName, columnTitle = _binding.ColumnTitle }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_COLUMN_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_COLUMN_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket) throw new InvalidOperationException("FLOW_UI_COLUMN_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_COLUMN_READBACK_MISMATCH", "Exact original column requested-pixel width did not match."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket)) throw new InvalidOperationException("FLOW_UI_COLUMN_REPLAY_FORBIDDEN");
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
                throw new InvalidOperationException("FLOW_UI_COLUMN_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "column" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!_frozen && _binding?.MutationUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_COLUMN_READBACK_UNVERIFIED",
                "[UPilot Flow] Column requested-width assignment/continuation remains unverified; cleanup performs no setter, restoration, replacement column/target, sorting, data or Host operation.");
        }
    }
}
