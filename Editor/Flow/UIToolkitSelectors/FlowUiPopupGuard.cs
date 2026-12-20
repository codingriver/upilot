using System;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Prevent ordinary pointer Steps from entering builtin native popup modal loops.</summary>
    public static class FlowUiPopupGuard
    {
        public static void RequireOrdinaryPointerTarget(VisualElement target)
        {
            int depth = 0;
            for (var current = target; current != null; current = current.parent)
            {
                if (++depth > 4096) throw new InvalidOperationException("FLOW_UI_POINTER_ANCESTOR_LIMIT");
                if (current is ToolbarMenu || current is DropdownField || current is EnumField || current is EnumFlagsField
                    || current is MaskField || current is LayerMaskField || current is TagField || current is LayerField)
                    throw new NotSupportedException("FLOW_UI_NATIVE_POPUP_REQUIRES_MENU_STEP: use open_popup_menu/menu_item with the explicit owned SDK menu lifecycle.");
                for (var type = current.GetType(); type != null; type = type.BaseType)
                    if (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "UnityEngine.UIElements.BasePopupField`2")
                        throw new NotSupportedException("FLOW_UI_NATIVE_POPUP_REQUIRES_MENU_STEP: use open_popup_menu/menu_item with the explicit owned SDK menu lifecycle.");
            }
        }
    }
}
