using System;
using System.Reflection;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only admission for synchronous UI effects on an already attached panel. Does not own or open the dispatcher.</summary>
    public static class FlowUiDispatcherGuard
    {
        // UnityCsReference contracts: 2022.3, 2023.1/2, 6000.0/1/2/3/4 EventDispatcher.cs.
        // Only this exact field is read. No internal dispatch method or Unity field is written.
        private static readonly FieldInfo GateCountField = typeof(EventDispatcher).GetField("m_GateCount",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        public static void RequireOpen(VisualElement target)
        {
#if UNITY_2022_3 || UNITY_2023_1 || UNITY_2023_2 || UNITY_6000_0 || UNITY_6000_1 || UNITY_6000_2 || UNITY_6000_3 || UNITY_6000_4
            if (target == null || target.panel == null)
                throw new InvalidOperationException("FLOW_UI_DISPATCHER_ATTACHED_PANEL_REQUIRED");
            var panel = target.panel;
            var dispatcher = panel.dispatcher;
            if (dispatcher == null || dispatcher.GetType() != typeof(EventDispatcher)
                || GateCountField == null || GateCountField.DeclaringType != typeof(EventDispatcher)
                || GateCountField.FieldType != typeof(uint) || GateCountField.IsStatic || !GateCountField.IsPrivate)
                throw new NotSupportedException("FLOW_UI_DISPATCHER_GATE_CONTRACT_UNSUPPORTED");
            object observed;
            try { observed = GateCountField.GetValue(dispatcher); }
            catch (Exception error) { throw new InvalidOperationException("FLOW_UI_DISPATCHER_GATE_UNVERIFIABLE", error); }
            if (observed is not uint count)
                throw new NotSupportedException("FLOW_UI_DISPATCHER_GATE_CONTRACT_UNSUPPORTED");
            if (count != 0) throw new InvalidOperationException("FLOW_UI_DISPATCHER_GATE_CLOSED");
            if (!ReferenceEquals(target.panel, panel) || !ReferenceEquals(panel.dispatcher, dispatcher))
                throw new InvalidOperationException("FLOW_UI_DISPATCHER_PANEL_CHANGED");
#else
            throw new NotSupportedException("FLOW_UI_DISPATCHER_EDITOR_VERSION_UNSUPPORTED");
#endif
        }
    }
}
