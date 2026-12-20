# Built-in Flow focus requirements

Generated from the compiled catalog's `metadata.focus` by
`scripts/export_focus_matrix.py`. The package's `FlowFocusPolicies` is the
authoritative built-in policy; regenerate after changing a driver or Step.
Project/custom and test-only Steps are excluded. Missing metadata means unknown,
never focus-independent. This inventory is a declaration, not execution evidence.

`required`: verify before and during the dependent action. `notRequired`: do not
acquire as blanket setup. `arguments`: use the parameter contract below.
`callee`: the selected business method/menu/test must declare its requirements.
No row establishes physical desktop keyboard, IME or system-shortcut coverage.

| Step | OS foreground | Unity view | Control | Input path | Recovery limit |
| --- | --- | --- | --- | --- | --- |
| `upilot.assert_output.boolean` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.assert_output.integer` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.assert_output.null` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.assert_output.number` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.assert_output.string` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_copy` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_create_folder` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_delete` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_dependencies_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_move` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.asset_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.assetprobe.apply` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.report` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.sprite_apply` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.sprite_preview` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.texture_importer_preview` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.verify_sprite` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.assetprobe.verify_subassets` | notRequired | notRequired | notRequired | explicit-assets-api | 0 |
| `upilot.capture_snapshot` | notRequired | arguments | notRequired | target-specific-snapshot | 0 |
| `upilot.component_add` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.component_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.component_remove` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.component_set` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.component_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.console_capture_start` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.console_query` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.editor_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.editor_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.editor_drag_drop` | notRequired | notRequired | notRequired | editor-cross-window-drag | 0 |
| `upilot.editor_input` | arguments | arguments | arguments | unity-editor-keys-or-setter | 3 |
| `upilot.editor_keypress` | required | required | required | unity-editor-events | 3 |
| `upilot.editor_menu_execute` | callee | callee | callee | semantic-call | 0 |
| `upilot.editor_scroll` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.editor_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.ensure_focus` | arguments | arguments | arguments | explicit-editor-focus | 3 |
| `upilot.enter_edit_mode` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.enter_play_mode` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.fast_capture` | notRequired | arguments | notRequired | target-specific-fast-capture | 0 |
| `upilot.file_fingerprint` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.failure_snapshot` | notRequired | required | notRequired | observe-focused-failure-host | 0 |
| `upilot.flow.ui.assert_bound_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_disabled` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_enabled` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_menu_item` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_menu_item_disabled` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_not_visible` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_property` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_text` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_text_contains` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.assert_visible` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.click_popup_item` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.close_tab` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.double_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.drag` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.drag_reorder` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.drag_scroller` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.execute_command` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.focus` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.hover` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_assert_text` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.imgui_assert_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.imgui_assert_visible` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.imgui_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_double_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_focus` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.imgui_hover` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_press_key` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.imgui_press_key_combination` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.imgui_read_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.imgui_right_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_scroll` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.imgui_select_option` | arguments | arguments | arguments | imgui-native-or-explicit-field | 3 |
| `upilot.flow.ui.imgui_type` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.imgui_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.menu_item` | callee | callee | callee | semantic-call | 0 |
| `upilot.flow.ui.navigate_breadcrumb` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.open_context_menu` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.open_popup_menu` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.page_scroller` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.press_key` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.press_key_combination` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.probe_exists` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.read_breadcrumbs` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.resize_column` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.screenshot` | notRequired | arguments | notRequired | exact-window-snapshot | 0 |
| `upilot.flow.ui.scroll` | notRequired | notRequired | notRequired | explicit-wheel-or-scroll-offset | 0 |
| `upilot.flow.ui.select_context_menu_item` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.select_list_item` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.select_option` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.select_popup_menu_item` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.flow.ui.select_tab` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.select_tree_item` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.set_bound_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.set_slider` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.set_split_view_size` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.set_value` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.sort_column` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.toggle_foldout` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.toggle_mask_option` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.type_text` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.type_text_fast` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.flow.ui.validate_command` | required | required | required | unity-editor-events | 3 |
| `upilot.flow.ui.wait_for_element` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.material_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.material_assign` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.material_create` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.memory.analyze` | notRequired | notRequired | notRequired | snapshot-file-or-explicit-profiler-api | 0 |
| `upilot.method_call` | callee | callee | callee | semantic-call | 0 |
| `upilot.method_profiler_install` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.method_profiler_uninstall` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_create` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_delete` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_duplicate` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_modify` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_set_active` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.object_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.open_scene` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.pause_play_mode` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.prefab_create` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.prefab_instantiate` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.prefab_patch_apply` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.prefab_patch_preview` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.rendering.assert` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.rendering.associate` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.rendering.compare` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.rendering.overlay` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.rendering.sample` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.rendering.scan` | notRequired | notRequired | notRequired | rendering-semantic-or-observation | 0 |
| `upilot.resume_play_mode` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.runtime_ui_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.runtime_ui_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_double_click` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_drag` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_input` | notRequired | notRequired | arguments | unity-component-keys-or-setter | 3 |
| `upilot.runtime_ui_long_press` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_scroll` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_scroll_to` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.runtime_ui_swipe` | notRequired | notRequired | notRequired | explicit-pointer-events | 0 |
| `upilot.runtime_ui_wait` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.scene_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.scene_save` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.scene_set_active` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.selection_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.selection_clear` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.selection_set` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.shader_assert` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.tracer_events` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.tracer_install` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.tracer_status` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.tracer_uninstall` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.ugui.apply` | notRequired | notRequired | notRequired | explicit-ugui-semantic-or-observation | 0 |
| `upilot.ugui.assert_rect` | notRequired | notRequired | notRequired | explicit-ugui-semantic-or-observation | 0 |
| `upilot.ugui.capture` | notRequired | notRequired | notRequired | owned-preview-scene-camera | 0 |
| `upilot.ugui.preview` | notRequired | notRequired | notRequired | explicit-ugui-semantic-or-observation | 0 |
| `upilot.ugui.resolve_targets` | notRequired | notRequired | notRequired | explicit-ugui-semantic-or-observation | 0 |
| `upilot.unity_test_run` | callee | callee | callee | semantic-call | 0 |
| `upilot.wait_seconds` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.workspace_create` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |
| `upilot.workspace_release` | notRequired | notRequired | notRequired | semantic-or-observation | 0 |

## Driver and replay contracts

- `editor-cross-window-drag`: replay policy `none`. Editor-local input with a frozen payload and target receipt; no OS drag loop or retry after dispatch.
- `exact-window-snapshot`: replay policy `none`. Observe only; never acquire focus. An accepted fixture selects its exact host; without a fixture the explicit focused-window role requires an existing focused Unity window. No substitute target or fallback pixels.
- `explicit-assets-api`: replay policy `none`. Frozen explicit asset scope. Original Flow authorization and operation deadline; no replay, recovery or mode switch.
- `explicit-assets-api`: replay policy `none`. Writes the original Flow-owned report artifact; no window, foreground activation, replay or recovery.
- `explicit-editor-focus`: replay policy `none`. All three default true. OS requires view in this driver. Control-only supports audited UI Toolkit controls; mapped IMGUI requires all three and a text receiver. false does not blur or weaken a consumer. Window.Focus may also activate its native host.
- `explicit-pointer-events`: replay policy `none`. No prerequisite keyboard focus acquisition; native handling of the click/menu may naturally change focus.
- `explicit-ugui-semantic-or-observation`: replay policy `none`. Explicit object identities and the original Flow owner; no Selection, keyboard events, focus acquisition or action replay.
- `explicit-wheel-or-scroll-offset`: replay policy `none`. mode=wheel uses explicit pointer coordinates; mode=offset is semantic.
- `imgui-native-or-explicit-field`: replay policy `never-repeat-command`. Without fieldName: OS/view/control required for keyboard option selection. Explicit fieldName path is a semantic int write and requires none.
- `observe-focused-failure-host`: replay policy `none`. Focus is required for evidence, never acquired or recovered: preserve the failure scene. No failure, no focused window, or an unfocused selected fixture host records an allowed Skip with no pixels.
- `owned-preview-scene-camera`: replay policy `none`. Explicit object identities and the original Flow owner; no Selection, keyboard events, focus acquisition or action replay.
- `rendering-semantic-or-observation`: replay policy `none`. Direct read-only facts or owned rendering APIs. Explicit camera/SceneView identity does not acquire OS, view or control focus. No keyboard input and no replay.
- `semantic-call`: replay policy `none`. Dispatch itself does not acquire focus. The selected method/menu/test or modal interaction must declare and enforce any focus-dependent behavior.
- `semantic-or-observation`: replay policy `none`.
- `snapshot-file-or-explicit-profiler-api`: replay policy `never-repeat-capture`. No focus acquisition or physical input. Capture verifies the explicitly selected Editor Profiler target; interruption observes the original task and does not replay native capture.
- `target-specific-fast-capture`: replay policy `none`. Never acquire focus. Explicit camera capture needs none. GameView end-of-frame capture requires PlayMode, rejects batch mode and a focused SceneView, and never changes focus. Exact SceneView, EditorWindow and tooltip capture requires identity/geometry/pixel evidence. Screen-pixel fallback requires explicit policy opt-in and remains occlusion-sensitive; foreground activation is not performed. Observe the original capture task; never replay it.
- `target-specific-snapshot`: replay policy `none`. Observe only; never acquire focus. Camera/render texture capture needs none. GameView end-of-frame capture rejects a focused SceneView. Exact window capture requires verified identity/geometry/pixels, not foreground activation.
- `unity-component-keys-or-setter`: replay policy `keyboard-only-verified-unapplied-edge`. uGUI/TMP/UI Toolkit: keyboard (default) requires control focus with recovery. focus_set acquires once. set needs none. No setter replay.
- `unity-editor-events`: replay policy `text-only-verified-unapplied-edge;commands-never-replayed`. Current synthetic, official-6.4 and input-system UI bridges retain these requirements. No physical OS keyboard injection. Explicit focus has no input to replay.
- `unity-editor-keys-or-setter`: replay policy `keyboard-only-verified-unapplied-edge`. keyboard (default) requires all three layers with recovery. TextField only: focus_set requires all three once, set needs none. No setter replay.

Declared production built-ins: 163.
