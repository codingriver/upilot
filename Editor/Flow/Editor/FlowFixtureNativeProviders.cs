using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Editor
{
    /// <summary>SDK factories only. They hold no plan, task, deadline or execution authority.</summary>
    public static class FlowFixtureNativeProviders
    {
        private sealed class Registration
        {
            internal readonly Func<string, EditorWindowFixtureResources> Factory;
            internal readonly string UiProviderId;
            internal readonly bool Input, Official;
            internal Registration(Func<string, EditorWindowFixtureResources> factory, string uiProviderId, bool input, bool official)
            { Factory = factory; UiProviderId = uiProviderId; Input = input; Official = official; }
        }
        private static readonly Dictionary<string, Registration> Factories = new(StringComparer.Ordinal) {
            [EditorWindowFixtureResources.PlainProviderId] = new(id => new EditorWindowFixtureResources(id),
                EditorWindowFixtureResources.PlainUiProviderId, false, false)
        };
        public static void Register(string providerId, Func<string, EditorWindowFixtureResources> factory,
            string uiProviderId, bool input = false, bool official = false)
        {
            EditorWindowFixtureResources.RequireMainThread();
            if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(uiProviderId) || factory == null || Factories.ContainsKey(providerId))
                throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_REGISTRATION_INVALID");
            Factories.Add(providerId, new Registration(factory, uiProviderId, input, official));
        }
        public static EditorWindowFixtureResources Create(string providerId, string editorIdentity)
        {
            EditorWindowFixtureResources.RequireMainThread();
            if (!Factories.TryGetValue(providerId, out var factory)) throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_UNAVAILABLE:" + providerId);
            var provider = factory.Factory(editorIdentity);
            if (provider == null || provider.ProviderId != providerId) throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_FACTORY_INVALID");
            return provider;
        }
        // Pure compiled-plan capability classification. No factory, lease, Unity state or execution admission.
        public static string CheckRuntimeSupport(FlowPlan plan)
        {
            if (plan == null) return "FLOW_ACCEPTED_PLAN_REQUIRED";
            foreach (var group in plan.Suite.FixtureGroups)
            {
                if (group.DefinitionContractVersion != FlowFixtureGroup.RuntimeContractVersion || group.LifecyclePolicy == null)
                    return "FLOW_FIXTURE_RUNTIME_UNSUPPORTED";
                if (!Factories.TryGetValue(group.LifecyclePolicy.ProviderId, out var registration)
                    || group.UiSessionProviderId != registration.UiProviderId)
                    return "FLOW_FIXTURE_PROVIDER_RUNTIME_UNSUPPORTED";
                bool input = registration.Input, official = registration.Official;
                foreach (var operation in group.LifecyclePolicy.Acquire.Concat(group.LifecyclePolicy.Release))
                {
                    bool inputOperation = operation.Operation == FlowNativeResourceOperation.InputSetUp || operation.Operation == FlowNativeResourceOperation.CreateDevices
                        || operation.Operation == FlowNativeResourceOperation.DestroyDevices || operation.Operation == FlowNativeResourceOperation.InputTearDown;
                    if (inputOperation && !input) return "FLOW_FIXTURE_INPUT_RUNTIME_UNSUPPORTED";
                    if (operation.Resource == FlowNativeResourceKind.UiSession
                        && !EditorWindowFixtureResources.SupportsPlainSessionOperation(operation.Operation) && !(input && inputOperation)
                        && !(official && (operation.Operation == FlowNativeResourceOperation.EventSetUp
                            || operation.Operation == FlowNativeResourceOperation.EventTearDown
                            || operation.Operation == FlowNativeResourceOperation.FrameUpdate
                            || operation.Operation == FlowNativeResourceOperation.MenuFixtureCreate || operation.Operation == FlowNativeResourceOperation.MenuInitialize
                            || operation.Operation == FlowNativeResourceOperation.MenuSetUp || operation.Operation == FlowNativeResourceOperation.MenuTearDown
                            || operation.Operation == FlowNativeResourceOperation.MenuShutdown || operation.Operation == FlowNativeResourceOperation.MenuFixtureDispose)))
                        return "FLOW_FIXTURE_SESSION_RUNTIME_UNSUPPORTED";
                }
                if (official)
                {
                    var acquire = group.LifecyclePolicy.Acquire.ToList();
                    var release = group.LifecyclePolicy.Release.ToList();
                    int setup = acquire.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.EventSetUp);
                    int bind = acquire.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.Bind);
                    int detach = release.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.Detach);
                    int teardown = release.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.EventTearDown);
                    int dispose = release.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.Dispose);
                    if (setup < 0 || setup >= bind || teardown <= detach || teardown >= dispose
                        || acquire.Count(item => item.Operation == FlowNativeResourceOperation.EventSetUp) != 1
                        || release.Count(item => item.Operation == FlowNativeResourceOperation.EventTearDown) != 1)
                        return "FLOW_FIXTURE_SESSION_RUNTIME_UNSUPPORTED";
                }
            }
            return "";
        }
        // Immutable capability descriptions only: no factory, fixture, input device or Hook acquisition.
        public static FlowProviderCapability[] ObserveCapabilities()
        {
            EditorWindowFixtureResources.RequireMainThread();
            var packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
            string Package(string name) => packages.FirstOrDefault(x => x.name == name)?.version ?? "absent";
            bool Range(string value, Version min, Version max) => Version.TryParse(value.Split('-')[0], out var version)
                && version >= min && version < max;
            string ui = Package("com.unity.ui.test-framework"), input = Package("com.unity.inputsystem");
            bool utf = Package("com.unity.test-framework") != "absent";
            string unity = UnityEngine.Application.unityVersion.Replace('f', '.').Replace('a', '.').Replace('b', '.');
            bool official = utf && (
                Range(unity, new Version(6000, 3), new Version(6000, 4)) && Range(ui, new Version(6, 3), new Version(6, 4))
                || Range(unity, new Version(6000, 4), new Version(6000, 5)) && Range(ui, new Version(6, 4), new Version(6, 5)));
            return new[] {
                new FlowProviderCapability { provider = "uitkNative", packageVersion = ui,
                    requirement = "Unity 6000.3 with UI Test Framework 6.3, or Unity 6000.4 with UI Test Framework 6.4; UTF",
                    dependenciesPresent = ui != "absent" && utf, supported = official,
                    compiled = Factories.ContainsKey(FlowOfficialUiToolkit.Provider(FlowOfficialUiToolkit.EditorSdk)) },
                new FlowProviderCapability { provider = "inputSystem", packageVersion = input,
                    requirement = "Input System [1.19,1.20); UTF", dependenciesPresent = input != "absent" && utf,
                    supported = utf && Range(input, new Version(1,19), new Version(1,20)),
                    compiled = Factories.ContainsKey("unity.editor.ui-elements+input-system/1") },
                new FlowProviderCapability { provider = "imgui", packageVersion = "Unity built-in",
                    requirement = "内置 IMGUI；具体内部 API 和 Hook 所有权在实际执行时核验", dependenciesPresent = true, supported = true,
                    compiled = AppDomain.CurrentDomain.GetAssemblies().Any(x => x.GetName().Name == "UPilot.Flow.IMGUI.Actions.Editor") }
            };
        }
        public static bool IsRuntimeRejectionCode(string code) => code == "FLOW_FIXTURE_RUNTIME_UNSUPPORTED"
            || code == "FLOW_FIXTURE_PROVIDER_RUNTIME_UNSUPPORTED" || code == "FLOW_FIXTURE_INPUT_RUNTIME_UNSUPPORTED"
            || code == "FLOW_FIXTURE_SESSION_RUNTIME_UNSUPPORTED" || code == "FLOW_FIXTURE_PROVIDER_CAPABILITY_UNAVAILABLE";
        public static string CheckPlan(FlowPlan plan, string editorIdentity)
        {
            string support = CheckRuntimeSupport(plan);
            if (!string.IsNullOrEmpty(support)) return support;
            try
            {
                foreach (var group in plan.Suite.FixtureGroups) Create(group.LifecyclePolicy?.ProviderId ?? "", editorIdentity).ValidateDefinition(group);
                return "";
            }
            catch (Exception error)
            {
                FlowStepDiagnostics.Capture().Exception(error, "Flow fixture capability admission failed.");
                return "FLOW_FIXTURE_PROVIDER_CAPABILITY_UNAVAILABLE";
            }
        }
    }
    /// <summary>Routes the existing native port to explicit providers; no queue, retry or implicit disposal.</summary>
    public sealed class FlowFixtureNativeResources : IFlowFixtureNativeActionResources<UnityEngine.UIElements.VisualElement>,
        IFlowFixtureNativeHostResources<UnityEngine.UIElements.VisualElement, UnityEditor.EditorWindow>
    {
        private readonly string _editorIdentity;
        private readonly Dictionary<string, EditorWindowFixtureResources> _providers = new(StringComparer.Ordinal);
        public FlowFixtureNativeResources(string editorIdentity) { _editorIdentity = editorIdentity; }
        private EditorWindowFixtureResources Provider(FlowNativeResourceRequest request)
        {
            var payload = FlowJsonCodec.ParseObject(request.PayloadJson);
            XElement field = FlowJsonSchema.Property(payload, "providerId");
            if ((string)field?.Attribute("type") != "string") throw new FormatException("FLOW_FIXTURE_PROVIDER_ID_REQUIRED");
            if (!_providers.TryGetValue(field.Value, out var provider))
            { provider = FlowFixtureNativeProviders.Create(field.Value, _editorIdentity); _providers.Add(field.Value, provider); }
            return provider;
        }
        public UnityEngine.UIElements.VisualElement ResolveReadyRoot(string runId, string activationId,
            string hostFactsJson, string uiFactsJson)
        {
            EditorWindowFixtureResources.RequireMainThread();
            var host = FlowJsonCodec.ParseObject(hostFactsJson); var providerId = FlowJsonSchema.Property(host, "providerId");
            if ((string)providerId?.Attribute("type") != "string" || !_providers.TryGetValue(providerId.Value, out var provider))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_PROVIDER_LEASE_MISSING");
            return provider.ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
        }
        public UnityEditor.EditorWindow ResolveReadyHost(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            EditorWindowFixtureResources.RequireMainThread();
            var host = FlowJsonCodec.ParseObject(hostFactsJson); var providerId = FlowJsonSchema.Property(host, "providerId");
            if ((string)providerId?.Attribute("type") != "string" || !_providers.TryGetValue(providerId.Value, out var provider))
                throw new InvalidOperationException("FLOW_UI_READY_HOST_PROVIDER_LEASE_MISSING");
            return provider.ResolveReadyHost(runId, activationId, hostFactsJson, uiFactsJson);
        }
        public FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request) => Provider(request).Prepare(request);
        public IFlowNativeActionBinding<UnityEngine.UIElements.VisualElement> BindReadyAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            EditorWindowFixtureResources.RequireMainThread();
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner();
            var host = FlowJsonCodec.ParseObject(hostFactsJson); var id = FlowJsonSchema.Property(host, "providerId");
            if ((string)id?.Attribute("type") != "string" || !_providers.TryGetValue(id.Value, out var provider))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_PROVIDER_LEASE_MISSING");
            var binding = provider.BindReadyAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
            checkOriginalOwner();
            if (binding == null || !ReferenceEquals(binding.Root, provider.ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson)))
                throw new InvalidOperationException("FLOW_NATIVE_ACTION_ORIGINAL_ROOT_MISMATCH");
            return binding;
        }
        public FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson) => Provider(request).Observe(request, ownedFactsJson);
        public FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action checkOriginalOwner) => Provider(phase.Resource).ExecuteCommitted(phase, checkOriginalOwner);
    }
}
