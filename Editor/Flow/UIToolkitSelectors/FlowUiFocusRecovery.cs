using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Original binding plus the Case receiver's budget. Only committed phases may acquire focus.</summary>
    public sealed class FlowUiFocusRecovery
    {
        public const int DefaultRetryLimit = FlowFocusBudget.DefaultRecoveryLimit;
        private readonly FlowUiRootBinding _root;
        private readonly EditorWindow _window;
        private readonly int _limit;
        private FlowFocusBudget _budget;
        public int RecoveryAttempts => _budget?.RecoveryAttempts ?? 0;
        public FlowUiFocusRecovery(FlowUiRootBinding root, int retryLimit = DefaultRetryLimit)
        {
            if (retryLimit < 1 || retryLimit > DefaultRetryLimit) throw new ArgumentOutOfRangeException(nameof(retryLimit));
            _root = root ?? throw new ArgumentNullException(nameof(root)); _limit = retryLimit;
            var hosts = Resources.FindObjectsOfTypeAll<EditorWindow>().Where(w => w != null
                && FlowUiRootBinding.Contains(w.rootVisualElement, root.Root)).ToArray();
            if (hosts.Length != 1) throw new InvalidOperationException("FLOW_UI_EXACT_FOCUS_HOST_REQUIRED");
            _window = hosts[0];
        }
        public bool HasFocus(VisualElement target)
        {
            _root.RequireTarget(target);
            if (_window == null || !FlowUiRootBinding.Contains(_window.rootVisualElement, _root.Root))
                throw new InvalidOperationException("FLOW_UI_FOCUS_HOST_CHANGED");
            return UPilotDesktopFocus.HasFocus(_window) && _root.HasFocus(target);
        }
        public void Ensure(VisualElement target, Action guard, Action restoreSelection = null)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            guard(); HasFocus(target);
            // Keyboard navigation may deliberately move to another receiver; keep this action's
            // original sequence key, rather than granting a new budget for every key edge.
            _budget ??= new FlowFocusBudget(UPilotFocusController.TargetKey(_window, target), _limit);
            UPilotFocusController.Ensure(_window, true, true, true, () => _root.HasFocus(target),
                () => { _root.RequireTarget(target); target.Focus(); }, _budget,
                () => { guard(); _root.RequireTarget(target); }, restoreSelection, "FLOW_UI_FOCUS_RETRY_LIMIT_EXCEEDED");
        }
    }
}
