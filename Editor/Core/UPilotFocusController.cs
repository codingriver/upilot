using System;
using System.Runtime.CompilerServices;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    /// <summary>Shared acquisition/verification only. The calling action owns safe input replay.</summary>
    public static class UPilotFocusController
    {
        private sealed class Identity { internal readonly string Value = Guid.NewGuid().ToString("N"); }
        private static readonly ConditionalWeakTable<object, Identity> Identities = new();
        public static string RuntimeTargetKey(RuntimeUiBinding binding) => "runtime:" + binding.Backend + ":"
            + UPilotEntityIds.ToWireId(binding.Owner) + ":" + Identities.GetValue(binding.Control, _ => new Identity()).Value;
        public static string ImguiTargetKey(EditorWindow window, Rect rect, string type)
        {
            string Number(float value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            return UPilotWindowInputRegistry.Handle(window) + ":imgui:" + type.ToLowerInvariant()
                + ":" + Number(rect.x) + ":" + Number(rect.y) + ":" + Number(rect.width) + ":" + Number(rect.height);
        }
        public static string TargetKey(EditorWindow window, VisualElement control, string imguiName = "")
        {
            if (window == null) throw new InvalidOperationException("FLOW_FOCUS_TARGET_LOST");
            // A TextField and its internal keyboard receiver identify the same operation sequence.
            for (var parent = control; parent != null; parent = parent.parent)
                if (parent is TextField) { control = parent; break; }
            if (control != null) return UPilotWindowInputRegistry.Handle(window) + ":ui:" + Identities.GetValue(control, _ => new Identity()).Value;
            if (!string.IsNullOrEmpty(imguiName)) {
                if (!UPilotWindowInputRegistry.TryFind(window, imguiName, -1, out var entry, out var error))
                    throw new InvalidOperationException(error);
                return ImguiTargetKey(window, entry.localRect, entry.controlType);
            }
            return UPilotWindowInputRegistry.Handle(window) + ":host";
        }
        public static bool HasFocus(EditorWindow window, bool os, bool view, bool control, Func<bool> controlFocused)
        {
            if (window == null) return false;
            return (!os || UPilotDesktopFocus.HasFocus(window))
                && (!view || EditorWindow.focusedWindow == window) && (!control || controlFocused());
        }
        public static void Ensure(EditorWindow window, bool os, bool view, bool control,
            Func<bool> controlFocused, Action focusControl, FlowFocusBudget budget, Action guard, Action restoreSelection = null, string retryErrorCode = "FLOW_FOCUS_RETRY_LIMIT_EXCEEDED")
        {
            if (guard == null || budget == null || control && (controlFocused == null || focusControl == null))
                throw new ArgumentNullException("focus guard/budget/control callbacks");
            if (!os && !view && !control || os && !view) throw new InvalidOperationException("FLOW_FOCUS_LAYERS_UNSUPPORTED");
            guard();
            if (HasFocus(window, os, view, control, controlFocused)) { budget.ObserveFocused(); return; }
            while (true)
            {
                guard(); budget.BeforeAcquire(retryErrorCode);
                if (budget.RecoveryAttempts > 0) Flow.FlowStepDiagnostics.Capture().Warning($"[UPilot Flow] Focus recovery {budget.RecoveryAttempts}/3; input contents omitted.");
                if (os) UPilotDesktopFocus.Ensure(window, guard);
                else if (view && EditorWindow.focusedWindow != window) { guard(); window.Focus(); }
                guard();
                if (control && !controlFocused()) { guard(); focusControl(); }
                guard();
                if (!HasFocus(window, os, view, control, controlFocused)) continue;
                if (restoreSelection != null) { guard(); restoreSelection(); guard(); }
                if (HasFocus(window, os, view, control, controlFocused)) return;
            }
        }
    }
}
