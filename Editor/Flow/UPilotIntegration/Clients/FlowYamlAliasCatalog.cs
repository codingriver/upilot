using System;
using System.Collections.Generic;
using System.Linq;
namespace CodingRiver.UPilot.Flow
{
    /// <summary>Input vocabulary, not a registry of executable types. Custom behavior uses FlowStep.</summary>
    public sealed class FlowYamlAliasCatalog
    {
        private static readonly string[] Names = new[] { "assert_bound_value", "assert_disabled", "assert_enabled", "assert_menu_item", "assert_menu_item_disabled", "assert_not_visible", "assert_property", "assert_text", "assert_text_contains", "assert_value", "assert_visible", "click", "click_popup_item", "close_tab", "double_click", "drag", "drag_reorder", "drag_scroller", "execute_command", "focus", "hover", "imgui_assert_text", "imgui_assert_value", "imgui_assert_visible", "imgui_click", "imgui_double_click", "imgui_focus", "imgui_hover", "imgui_press_key", "imgui_press_key_combination", "imgui_read_value", "imgui_right_click", "imgui_scroll", "imgui_select_option", "imgui_type", "imgui_wait", "menu_item", "navigate_breadcrumb", "open_context_menu", "open_popup_menu", "page_scroller", "press_key", "press_key_combination", "read_breadcrumbs", "resize_column", "screenshot", "scroll", "select_context_menu_item", "select_list_item", "select_option", "select_popup_menu_item", "select_tab", "select_tree_item", "set_bound_value", "set_slider", "set_split_view_size", "set_value", "sort_column", "toggle_foldout", "toggle_mask_option", "type_text", "type_text_fast", "validate_command", "wait", "wait_for_element" };
        public IReadOnlyCollection<ActionDescriptor> Descriptors => Names.Select(name => ActionDescriptorFactory.Create(name, null)).ToArray();
        public bool HasAction(string alias) => alias != null && Array.IndexOf(Names, alias) >= 0;
    }
}
