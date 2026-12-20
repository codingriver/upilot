using System;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowFocusMetadata
    {
        public string osForeground, unityView, control, inputPath, replayPolicy, notes;
        public int recoveryLimit;
        public FlowFocusMetadata Copy() => (FlowFocusMetadata)MemberwiseClone();
    }
    /// <summary>Audited built-in input paths. Catalog/export consumers use this one policy table.
    /// A provider or new Step must declare its actual requirements; absence means unknown.</summary>
    public static class FlowFocusPolicies
    {
        private static FlowFocusMetadata Policy(string os, string view, string control, string path,
            string replay, string notes = "") => new() {
                osForeground = os, unityView = view, control = control, inputPath = path,
                replayPolicy = replay, notes = notes,
                recoveryLimit = os == "required" || control == "required" || control == "arguments" ? 3 : 0
            };
        public static FlowFocusMetadata ForBuiltIn(string stepId)
        {
            switch (stepId)
            {
                case "upilot.ensure_focus":
                    return Policy("arguments", "arguments", "arguments", "explicit-editor-focus", "none",
                        "All three default true. OS requires view in this driver. Control-only supports audited UI Toolkit controls; mapped IMGUI requires all three and a text receiver. false does not blur or weaken a consumer. Window.Focus may also activate its native host.");
                case "upilot.runtime_ui_input":
                    return Policy("notRequired", "notRequired", "arguments", "unity-component-keys-or-setter", "keyboard-only-verified-unapplied-edge",
                        "uGUI/TMP/UI Toolkit: keyboard (default) requires control focus with recovery. focus_set acquires once. set needs none. No setter replay.");
                case "upilot.capture_snapshot":
                    return Policy("notRequired", "arguments", "notRequired", "target-specific-snapshot", "none",
                        "Observe only; never acquire focus. Camera/render texture capture needs none. GameView end-of-frame capture rejects a focused SceneView. Exact window capture requires verified identity/geometry/pixels, not foreground activation.");
                case "upilot.fast_capture":
                    return Policy("notRequired", "arguments", "notRequired", "target-specific-fast-capture", "none",
                        "Never acquire focus. Explicit camera capture needs none. GameView end-of-frame capture requires PlayMode, rejects batch mode and a focused SceneView, and never changes focus. Exact SceneView, EditorWindow and tooltip capture requires identity/geometry/pixel evidence. Screen-pixel fallback requires explicit policy opt-in and remains occlusion-sensitive; foreground activation is not performed. Observe the original capture task; never replay it.");
                case "upilot.flow.ui.screenshot":
                    return Policy("notRequired", "arguments", "notRequired", "exact-window-snapshot", "none",
                        "Observe only; never acquire focus. An accepted fixture selects its exact host; without a fixture the explicit focused-window role requires an existing focused Unity window. No substitute target or fallback pixels.");
                case "upilot.flow.failure_snapshot":
                    return Policy("notRequired", "required", "notRequired", "observe-focused-failure-host", "none",
                        "Focus is required for evidence, never acquired or recovered: preserve the failure scene. No failure, no focused window, or an unfocused selected fixture host records an allowed Skip with no pixels.");
                case "upilot.flow.ui.imgui_select_option":
                    return Policy("arguments", "arguments", "arguments", "imgui-native-or-explicit-field", "never-repeat-command",
                        "Without fieldName: OS/view/control required for keyboard option selection. Explicit fieldName path is a semantic int write and requires none.");
                case "upilot.flow.ui.scroll":
                    return Policy("notRequired", "notRequired", "notRequired", "explicit-wheel-or-scroll-offset", "none",
                        "mode=wheel uses explicit pointer coordinates; mode=offset is semantic.");
                case "upilot.editor_input":
                    return Policy("arguments", "arguments", "arguments", "unity-editor-keys-or-setter", "keyboard-only-verified-unapplied-edge",
                        "keyboard (default) requires all three layers with recovery. TextField only: focus_set requires all three once, set needs none. No setter replay.");
                case "upilot.editor_keypress":
                case "upilot.flow.ui.execute_command":
                case "upilot.flow.ui.focus":
                case "upilot.flow.ui.imgui_focus":
                case "upilot.flow.ui.imgui_press_key":
                case "upilot.flow.ui.imgui_press_key_combination":
                case "upilot.flow.ui.imgui_type":
                case "upilot.flow.ui.press_key":
                case "upilot.flow.ui.press_key_combination":
                case "upilot.flow.ui.type_text":
                case "upilot.flow.ui.validate_command":
                    return Policy("required", "required", "required", "unity-editor-events", "text-only-verified-unapplied-edge;commands-never-replayed", "Current synthetic, official-6.4 and input-system UI bridges retain these requirements. No physical OS keyboard injection. Explicit focus has no input to replay.");
                case "upilot.editor_drag_drop":
                    return Policy("notRequired", "notRequired", "notRequired", "editor-cross-window-drag", "none",
                        "Editor-local input with a frozen payload and target receipt; no OS drag loop or retry after dispatch.");
                case "upilot.editor_click":
                case "upilot.editor_scroll":
                case "upilot.flow.ui.click":
                case "upilot.flow.ui.double_click":
                case "upilot.flow.ui.drag":
                case "upilot.flow.ui.drag_scroller":
                case "upilot.flow.ui.hover":
                case "upilot.flow.ui.imgui_click":
                case "upilot.flow.ui.imgui_double_click":
                case "upilot.flow.ui.imgui_hover":
                case "upilot.flow.ui.imgui_right_click":
                case "upilot.flow.ui.imgui_scroll":
                case "upilot.flow.ui.navigate_breadcrumb":
                case "upilot.flow.ui.open_context_menu":
                case "upilot.flow.ui.open_popup_menu":
                case "upilot.flow.ui.select_context_menu_item":
                case "upilot.flow.ui.select_popup_menu_item":
                case "upilot.runtime_ui_drag":
                case "upilot.runtime_ui_swipe":
                case "upilot.runtime_ui_scroll":
                case "upilot.runtime_ui_long_press":
                case "upilot.runtime_ui_double_click":
                case "upilot.runtime_ui_click":
                    return Policy("notRequired", "notRequired", "notRequired", "explicit-pointer-events", "none", "No prerequisite keyboard focus acquisition; native handling of the click/menu may naturally change focus.");
                case "upilot.editor_menu_execute":
                case "upilot.flow.ui.menu_item":
                case "upilot.method_call":
                case "upilot.unity_test_run":
                    return Policy("callee", "callee", "callee", "semantic-call", "none", "Dispatch itself does not acquire focus. The selected method/menu/test or modal interaction must declare and enforce any focus-dependent behavior.");
                case "upilot.assert_output.boolean":
                case "upilot.assert_output.integer":
                case "upilot.assert_output.null":
                case "upilot.assert_output.number":
                case "upilot.assert_output.string":
                case "upilot.tracer_install":
                case "upilot.tracer_uninstall":
                case "upilot.method_profiler_install":
                case "upilot.method_profiler_uninstall":
                case "upilot.tracer_events":
                case "upilot.tracer_status":
                case "upilot.file_fingerprint":
                case "upilot.asset_assert":
                case "upilot.asset_copy":
                case "upilot.asset_create_folder":
                case "upilot.asset_delete":
                case "upilot.asset_dependencies_assert":
                case "upilot.asset_move":
                case "upilot.asset_wait":
                case "upilot.component_add":
                case "upilot.component_assert":
                case "upilot.component_remove":
                case "upilot.component_set":
                case "upilot.component_wait":
                case "upilot.console_capture_start":
                case "upilot.console_query":
                case "upilot.editor_assert":
                case "upilot.editor_wait":
                case "upilot.enter_edit_mode":
                case "upilot.enter_play_mode":
                case "upilot.flow.ui.assert_bound_value":
                case "upilot.flow.ui.assert_disabled":
                case "upilot.flow.ui.assert_enabled":
                case "upilot.flow.ui.assert_menu_item":
                case "upilot.flow.ui.assert_menu_item_disabled":
                case "upilot.flow.ui.assert_not_visible":
                case "upilot.flow.ui.assert_property":
                case "upilot.flow.ui.assert_text":
                case "upilot.flow.ui.assert_text_contains":
                case "upilot.flow.ui.assert_value":
                case "upilot.flow.ui.assert_visible":
                case "upilot.flow.ui.click_popup_item":
                case "upilot.flow.ui.close_tab":
                case "upilot.flow.ui.drag_reorder":
                case "upilot.flow.ui.imgui_assert_text":
                case "upilot.flow.ui.imgui_assert_value":
                case "upilot.flow.ui.imgui_assert_visible":
                case "upilot.flow.ui.imgui_read_value":
                case "upilot.flow.ui.imgui_wait":
                case "upilot.flow.ui.page_scroller":
                case "upilot.flow.ui.probe_exists":
                case "upilot.flow.ui.read_breadcrumbs":
                case "upilot.flow.ui.resize_column":
                case "upilot.flow.ui.select_list_item":
                case "upilot.flow.ui.select_option":
                case "upilot.flow.ui.select_tab":
                case "upilot.flow.ui.select_tree_item":
                case "upilot.flow.ui.set_bound_value":
                case "upilot.flow.ui.set_slider":
                case "upilot.flow.ui.set_split_view_size":
                case "upilot.flow.ui.set_value":
                case "upilot.flow.ui.sort_column":
                case "upilot.flow.ui.toggle_foldout":
                case "upilot.flow.ui.toggle_mask_option":
                case "upilot.flow.ui.type_text_fast":
                case "upilot.flow.ui.wait_for_element":
                case "upilot.material_assert":
                case "upilot.material_assign":
                case "upilot.material_create":
                case "upilot.object_assert":
                case "upilot.object_create":
                case "upilot.object_delete":
                case "upilot.object_duplicate":
                case "upilot.object_modify":
                case "upilot.object_set_active":
                case "upilot.object_wait":
                case "upilot.open_scene":
                case "upilot.pause_play_mode":
                case "upilot.prefab_create":
                case "upilot.prefab_instantiate":
                case "upilot.prefab_patch_apply":
                case "upilot.prefab_patch_preview":
                case "upilot.resume_play_mode":
                case "upilot.runtime_ui_assert":
                case "upilot.runtime_ui_scroll_to":
                case "upilot.runtime_ui_wait":
                case "upilot.scene_assert":
                case "upilot.scene_save":
                case "upilot.scene_set_active":
                case "upilot.selection_assert":
                case "upilot.selection_clear":
                case "upilot.selection_set":
                case "upilot.shader_assert":
                case "upilot.wait_seconds":
                case "upilot.workspace_create":
                case "upilot.workspace_release":
                    return Policy("notRequired", "notRequired", "notRequired", "semantic-or-observation", "none");
                default: return null;
            }
        }
    }
}
