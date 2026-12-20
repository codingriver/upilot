using System;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Providers.InputSystem;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using UnityEditor;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitInputSystem
{
    /// <summary>One retained Host/UiSession with an explicitly acquired isolated manual InputTestFixture.</summary>
    public class OfficialInputSystemFlowFixtureResources : OfficialUiToolkitFixtureResources
    {
        public const string InputProviderId = OfficialProviderId + "+input-system/1";
        public const string InputUiProviderId = OfficialUiProviderId + "+input-system/1";
        private readonly InputSystemNativeFixture _input = new();
        public override string ProviderId => InputProviderId;
        public override string UiProviderId => InputUiProviderId;
        public override string CapabilityError => string.IsNullOrEmpty(base.CapabilityError) ? InputSystemNativeFixture.CapabilityError : base.CapabilityError;
        public OfficialInputSystemFlowFixtureResources(string editorIdentity) : base(editorIdentity) { }
        protected override bool SupportsSession(FlowNativeResourceOperation operation) =>
            InputSystemNativeFixture.IsOperation(operation) || base.SupportsSession(operation);
        protected override void ValidateOperationArguments(FlowFixtureOperationTemplate template, XElement arguments)
        {
            if (InputSystemNativeFixture.IsOperation(template.Operation)) InputSystemNativeFixture.ValidateArguments(template.Operation, arguments);
            else base.ValidateOperationArguments(template, arguments);
        }
        public override void ValidateDefinition(FlowFixtureGroup group)
        { base.ValidateDefinition(group); InputSystemNativeFixture.ValidateDefinition(group); }
        protected override void ExecuteSession(FlowCommittedResourcePhase phase, XElement payload, XElement facts, Action guard)
        {
            if (InputSystemNativeFixture.IsOperation(phase.Operation))
            { _input.Execute(phase, Field(payload, "arguments"), facts, guard); return; }
            if (phase.Operation == FlowNativeResourceOperation.Dispose) _input.RequireReleaseBeforeDispose(facts);
            base.ExecuteSession(phase, payload, facts, guard);
            if (phase.Operation == FlowNativeResourceOperation.Dispose) _input.CompleteDispose(facts);
            if (phase.Operation == FlowNativeResourceOperation.Observe || phase.Operation == FlowNativeResourceOperation.Verify) _input.Observe(facts);
        }
        public override FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson)
        {
            var result = base.Observe(request, ownedFactsJson);
            if (request.Kind == FlowNativeResourceKind.UiSession) _input.Observe(Object(ownedFactsJson));
            return result;
        }
        public override VisualElement ResolveReadyRoot(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            var root = base.ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
            _input.RequireReady(uiFactsJson); return root;
        }
        public override IFlowNativeActionBinding<VisualElement> BindReadyAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            var envelope = Object(argumentsJson); var parameters = Field(envelope, "parameters");
            if (Text(parameters, "driver") != "input-system")
                return base.BindReadyAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
            checkOriginalOwner(); var root = ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
            void Credentials()
            {
                checkOriginalOwner();
                if (!ReferenceEquals(root, ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson)))
                    throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_UI_ROOT_CHANGED");
            }
            return _input.BindReadyAction(root, uiFactsJson, action, argumentsJson, Credentials);
        }
    }
    [InitializeOnLoad]
    internal static class OfficialInputSystemFlowFixtureResourcesRegistration
    {
        static OfficialInputSystemFlowFixtureResourcesRegistration()
        {
            FlowFixtureNativeProviders.Register(OfficialInputSystemFlowFixtureResources.InputProviderId, id => new OfficialInputSystemFlowFixtureResources(id), OfficialInputSystemFlowFixtureResources.InputUiProviderId, input: true, official: true);
            OfficialUiToolkitFixtureResources.RegisterOriginalInvocationProvider(OfficialInputSystemFlowFixtureResources.InputProviderId);
        }
    }
}
