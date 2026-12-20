using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements.TestFramework;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    /// <summary>Official SDK calls under the current real NUnit test. Never installs or copies a test context.</summary>
    public partial class OfficialUiToolkitFixtureResources : EditorWindowFixtureResources
    {
        public static void RegisterOriginalInvocationProvider(string providerId)
        {
            FlowNUnitInvocationProvider.InitializeOnEditorThread();
            FlowFixtureInvocationProviders.Register(providerId, FlowNUnitInvocationProvider.Instance);
        }
        public const string OfficialProviderId = "unity.editor.ui-test-framework/" + FlowOfficialUiToolkit.EditorSdk;
        public const string OfficialUiProviderId = "unity.ui-test-framework/" + FlowOfficialUiToolkit.EditorSdk;
        private static readonly Type EventHelpers = typeof(PanelSimulator).Assembly.GetType("UnityEngine.UIElements.TestFramework.EventHelpers", false);
        private static readonly MethodInfo EventSetUp = EventHelpers?.GetMethod("TestSetUp", BindingFlags.Static | BindingFlags.Public);
        private static readonly MethodInfo EventTearDown = EventHelpers?.GetMethod("TestTearDown", BindingFlags.Static | BindingFlags.Public);
        private static readonly FieldInfo EventOwner = EventHelpers?.GetField("_initializedTestId", BindingFlags.Static | BindingFlags.NonPublic);
        private readonly Dictionary<string, EditorWindowPanelSimulator> _simulators = new(StringComparer.Ordinal);
        public override string ProviderId => OfficialProviderId;
        public override string UiProviderId => OfficialUiProviderId;
        public OfficialUiToolkitFixtureResources(string editorIdentity) : base(editorIdentity) { }
        // This is a read of the active runner context, never a synthetic TestExecutionContext.
        private static string CurrentTestId => TestContext.CurrentTestExecutionContext?.CurrentTest is NUnit.Framework.Internal.TestMethod
            && TestContext.CurrentTestExecutionContext.CurrentResult != null
            ? TestContext.CurrentTestExecutionContext.CurrentTest.Id : "";
        // Definition admission checks installed APIs before the executor acquires its
        // native caller. Every runtime operation still requires the exact bound lease.
        public override string CapabilityError => EventSetUp == null || EventTearDown == null || EventOwner == null
            ? "FLOW_UI_TEST_FRAMEWORK_API_UNSUPPORTED" : "";

        protected override bool SupportsSession(FlowNativeResourceOperation operation) => base.SupportsSession(operation)
            || operation == FlowNativeResourceOperation.EventSetUp || operation == FlowNativeResourceOperation.EventTearDown
            || operation == FlowNativeResourceOperation.FrameUpdate || IsMenuOperation(operation);
        public override void ValidateDefinition(FlowFixtureGroup group)
        {
            base.ValidateDefinition(group);
            var acquire = group.LifecyclePolicy.Acquire.ToList(); var release = group.LifecyclePolicy.Release.ToList();
            int setup = acquire.FindIndex(o => o.Resource == FlowNativeResourceKind.UiSession && o.Operation == FlowNativeResourceOperation.EventSetUp);
            int bind = acquire.FindIndex(o => o.Resource == FlowNativeResourceKind.UiSession && o.Operation == FlowNativeResourceOperation.Bind);
            int detach = release.FindIndex(o => o.Resource == FlowNativeResourceKind.UiSession && o.Operation == FlowNativeResourceOperation.Detach);
            int teardown = release.FindIndex(o => o.Resource == FlowNativeResourceKind.UiSession && o.Operation == FlowNativeResourceOperation.EventTearDown);
            int dispose = release.FindIndex(o => o.Resource == FlowNativeResourceKind.UiSession && o.Operation == FlowNativeResourceOperation.Dispose);
            if (setup < 0 || setup >= bind || teardown <= detach || teardown >= dispose
                || acquire.Count(o => o.Operation == FlowNativeResourceOperation.EventSetUp) != 1
                || release.Count(o => o.Operation == FlowNativeResourceOperation.EventTearDown) != 1)
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EXPLICIT_EVENT_LIFECYCLE_REQUIRED");
            ValidateMenuDefinition(group);
            // InputTestFixture/device APIs are a separate capability; no compound setup is hidden here.
        }
        protected override void ValidateOperationArguments(FlowFixtureOperationTemplate template, XElement arguments)
        {
            if (IsMenuOperation(template.Operation)) ValidateMenuArguments(template.Operation, arguments);
            else base.ValidateOperationArguments(template, arguments);
        }
        private static void InvokeEvent(MethodInfo method)
        {
            try { method.Invoke(null, null); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }
        protected override void ExecuteSession(FlowCommittedResourcePhase phase, XElement payload, XElement facts, Action guard)
        {
            if (IsMenuOperation(phase.Operation)) { ExecuteMenuSession(phase, payload, facts, guard); return; }
            if (phase.Operation == FlowNativeResourceOperation.Detach) RequireMenusReleasedBeforeDetach(facts);
            Fields(Field(payload, "arguments")); string lease = Text(facts, "sessionLease");
            if (phase.Operation == FlowNativeResourceOperation.Create)
            {
                if (!string.IsNullOrEmpty(lease)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_CREATE_REPLAY");
                HostFromPayload(phase.Resource, payload); RequireContext(facts);
                // Constructor associates null only. Binding a live window is its own subsequent ticket.
                guard(); var simulator = new EditorWindowPanelSimulator(null);
                lease = Guid.NewGuid().ToString("N"); _simulators.Add(lease, simulator);
                Put(facts, "sessionLease", lease); Put(facts, "bound", false); Put(facts, "disposed", false);
                Put(facts, "eventSetUp", false); Put(facts, "eventTornDown", false); return;
            }
            RequireContext(facts);
            if (phase.Operation == FlowNativeResourceOperation.Observe || phase.Operation == FlowNativeResourceOperation.Verify)
            { ObserveSession(facts); return; }
            if (!_simulators.TryGetValue(lease, out var current)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_LEASE_MISSING");
            switch (phase.Operation)
            {
                case FlowNativeResourceOperation.EventSetUp:
                    if (Flag(facts, "eventSetUp") || EventOwner.GetValue(null) != null)
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_OWNER_OCCUPIED");
                    guard(); Put(facts, "eventSetUpDispatched", true); InvokeEvent(EventSetUp);
                    Put(facts, "eventSetUp", true); guard();
                    if ((string)EventOwner.GetValue(null) != CurrentTestId) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_SETUP_UNCONFIRMED");
                    Put(facts, "eventSetUp", true); break;
                case FlowNativeResourceOperation.Bind:
                    if (!Flag(facts, "eventSetUp") || Flag(facts, "bound") || current.window != null || (string)EventOwner.GetValue(null) != CurrentTestId)
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_BIND_FORBIDDEN");
                    var host = HostFromPayload(phase.Resource, payload);
                    if (host.rootVisualElement?.panel == null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_PANEL_NOT_READY");
                    guard(); Put(facts, "bindDispatched", true); current.SetWindow(host);
                    Put(facts, "bound", true); _simulatorBindings[lease] = new SimulatorBinding(host.rootVisualElement); guard();
                    if (!ReferenceEquals(current.window, host) || !ReferenceEquals(current.panel, host.rootVisualElement.panel)
                        || !ReferenceEquals(current.rootVisualElement, host.rootVisualElement))
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_BIND_UNCONFIRMED");
                    Put(facts, "bound", true); break;
                case FlowNativeResourceOperation.FrameUpdate:
                    ObserveSession(facts);
                    if (!Flag(facts, "bound") || (string)EventOwner.GetValue(null) != CurrentTestId)
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_FRAME_UPDATE_FORBIDDEN");
                    guard(); Put(facts, "frameUpdateDispatched", true); current.FrameUpdate(); break;
                case FlowNativeResourceOperation.Detach:
                    guard(); Put(facts, "detachDispatched", true); current.SetWindow(null);
                    _simulatorBindings.Remove(lease); Put(facts, "bound", false); guard();
                    if (current.window != null || current.panel != null || current.rootVisualElement != null) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_DETACH_UNCONFIRMED");
                    Put(facts, "bound", false); break;
                case FlowNativeResourceOperation.EventTearDown:
                    if (current.window != null || Flag(facts, "bound") || !Flag(facts, "eventSetUp") || Flag(facts, "eventTornDown")
                        || (string)EventOwner.GetValue(null) != CurrentTestId) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_TEARDOWN_FORBIDDEN");
                    guard(); Put(facts, "eventTearDownDispatched", true); InvokeEvent(EventTearDown);
                    Put(facts, "eventTornDown", true); guard();
                    if (EventOwner.GetValue(null) != null) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_TEARDOWN_UNCONFIRMED");
                    Put(facts, "eventTornDown", true); break;
                case FlowNativeResourceOperation.Dispose:
                    if (current.window != null || Flag(facts, "bound") || !Flag(facts, "eventTornDown"))
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EXPLICIT_TEARDOWN_REQUIRED");
                    guard(); _simulators.Remove(lease); _simulatorBindings.Remove(lease); Put(facts, "disposed", true); break;
                default: throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_OPERATION_UNSUPPORTED");
            }
        }
        public override FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson)
        {
            if (request.Kind == FlowNativeResourceKind.Host) return base.Observe(request, ownedFactsJson);
            RequireThread(); RequireInvocationOrigin(request); Payload(request); var facts = Identity(request, ownedFactsJson); RequireContext(facts); ObserveSession(facts);
            return Result(request, facts);
        }
        private void ObserveSession(XElement facts)
        {
            RequireContext(facts); ObserveMenus(facts);
            string lease = Text(facts, "sessionLease");
            if (Flag(facts, "disposed"))
            { if (_simulators.ContainsKey(lease) || _simulatorBindings.ContainsKey(lease)) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_DISPOSE_UNCONFIRMED"); return; }
            if (!_simulators.TryGetValue(lease, out var simulator) || Flag(facts, "bound") != (simulator.window != null)
                || Flag(facts, "bound") && (simulator.panel == null || simulator.window.rootVisualElement.panel != simulator.panel))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_BINDING_STALE");
            if (!Flag(facts, "bound") && _simulatorBindings.ContainsKey(lease))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_BINDING_STALE");
            if (Flag(facts, "bound") && (!_simulatorBindings.TryGetValue(lease, out var binding)
                || !ReferenceEquals(binding.Root, simulator.rootVisualElement) || !ReferenceEquals(binding.Panel, simulator.panel)
                || !ReferenceEquals(binding.Root, simulator.window.rootVisualElement) || !ReferenceEquals(binding.Root.panel, binding.Panel)))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_BINDING_STALE");
            RequireContext(facts);
            if (Flag(facts, "eventSetUp") && !Flag(facts, "eventTornDown") && (string)EventOwner.GetValue(null) != Text(facts, "nunitTestId"))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_OWNER_CHANGED");
        }
    }
    [InitializeOnLoad]
    internal static class OfficialUiToolkitFixtureRegistration
    {
        static OfficialUiToolkitFixtureRegistration()
        {
            FlowNUnitInvocationProvider.InitializeOnEditorThread();
            FlowFixtureNativeProviders.Register(OfficialUiToolkitFixtureResources.OfficialProviderId, id => new OfficialUiToolkitFixtureResources(id), OfficialUiToolkitFixtureResources.OfficialUiProviderId, official: true);
            FlowFixtureInvocationProviders.Register(OfficialUiToolkitFixtureResources.OfficialProviderId, FlowNUnitInvocationProvider.Instance);
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.RegisterTestCallback(FlowNUnitInvocationProvider.Instance);
        }
    }
}
