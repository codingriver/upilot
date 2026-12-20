using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Typed breadcrumb observation on one original ticket; declared occurrence output only.</summary>
    [FlowStep("upilot.flow.ui.read_breadcrumbs", Subtitle = "读取 UI Toolkit 面包屑路径", Description = "在主线程观察精确夹具的面包屑路径，通过声明的不可变字符串数组输出 /breadcrumbs 返回结果，不修改 SharedBag。")]
    public sealed class FlowUiReadBreadcrumbsStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Operation = "flow.ui.breadcrumb.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private VisualElement _target;
        private bool _observed;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, observationTicketId, childRunId, instanceId, operationId;
            public string[] breadcrumbs;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"breadcrumbs\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"breadcrumbs\"],\"additionalProperties\":false}",
        };
        private static FlowUiSelector Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/read_breadcrumbs")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var fields = envelope.Element("parameters");
            FlowCapabilityJson.Fields(fields, "selector", "timeout", "bag_key");
            foreach (var field in fields.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string key = FlowCapabilityJson.String(fields, "bag_key");
            if (!string.IsNullOrWhiteSpace(key) && key != "breadcrumbs")
                throw new NotSupportedException("FLOW_UI_BREADCRUMBS_BAG_KEY_UNSUPPORTED");
            // Legacy bag_key=breadcrumbs is acknowledged as the fixed declared output name;
            // it never authorizes child-run shared JSON or revisioned fixture-state writes.
            return new FlowUiSelector(FlowCapabilityJson.String(fields, "selector", required: true));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_BREADCRUMBS_ARGUMENT_UNSUPPORTED", "Breadcrumb selector/output migration is unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            _selector = Parse(arguments); _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            PrepareTarget(runId, instanceId, contextJson);
            Propose(runId, instanceId, "breadcrumb0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void PrepareTarget(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_target != null) return;
            var target = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target, true);
            _root.RequireTarget(target); _target = target;
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key, Operation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, Operation); FlowStepServices.Current.RequireMainThread();
            if (_observed) throw new InvalidOperationException("FLOW_UI_BREADCRUMBS_OBSERVATION_REPLAY_FORBIDDEN");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                throw new InvalidOperationException("FLOW_UI_PHASE_BINDING_STALE");
            void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
            Guard(); PrepareTarget(phase.RunId, phase.InstanceId, phase.ContextJson);
            if (_target == null || !ElementVisibilityEvaluator.IsVisible(_target)) return;
            _observed = true; // A failed committed observation is never silently redispatched.
            var snapshot = FlowUiBreadcrumbSnapshot.Read(_root, _target);
            Guard();
            string receipt = JsonUtility.ToJson(new Receipt { contract = "upilot.flow.ui.breadcrumb-observation/1", bindingToken = _bindingToken,
                observationTicketId = phase.TicketId, childRunId = phase.RunId, instanceId = phase.InstanceId, operationId = phase.OperationId,
                breadcrumbs = snapshot.Values.ToArray() });
            var value = FlowStepJsonCodec.ParseObject(receipt).Element("breadcrumbs");
            string output = FlowStepJsonCodec.WriteJson(new XElement("root", value.Attributes(), value.Nodes()));
            SaveCheckpoint(phase.RunId, phase.InstanceId, receipt);
            PublishOutput(phase.RunId, phase.InstanceId, "breadcrumbs", output);
            Guard(); Succeed();
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || previous.Operation != Operation)
                throw new InvalidOperationException("FLOW_UI_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "breadcrumb" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
    }
}
