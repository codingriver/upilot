using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    public partial class OfficialUiToolkitFixtureResources
    {
        // Exact SDK association only. The original parent retains all phase and outcome authority.
        private sealed class SimulatorBinding
        {
            internal readonly VisualElement Root;
            internal readonly IPanel Panel;
            internal SimulatorBinding(VisualElement root) { Root = root; Panel = root.panel; }
        }
        private readonly Dictionary<string, SimulatorBinding> _simulatorBindings = new(StringComparer.Ordinal);
        public override VisualElement ResolveReadyRoot(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            RequireThread(); var host = Object(hostFactsJson); var session = Object(uiFactsJson);
            ValidateReadyRootFacts(runId, activationId, host, session);
            var window = ExactHost(host); ObserveSession(session);
            string lease = Text(session, "sessionLease");
            if (!_simulators.TryGetValue(lease, out var simulator) || !_simulatorBindings.TryGetValue(lease, out var binding)
                || !Flag(session, "eventSetUp") || Flag(session, "eventTornDown") || !ReferenceEquals(simulator.window, window)
                || !ReferenceEquals(simulator.rootVisualElement, binding.Root) || !ReferenceEquals(simulator.panel, binding.Panel)
                || !ReferenceEquals(window.rootVisualElement, binding.Root) || !ReferenceEquals(binding.Root.panel, binding.Panel))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_REPLACED");
            RequireContext(host); RequireContext(session); return binding.Root;
        }
    }
}
