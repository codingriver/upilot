# 内置 Flow Step 索引

由编译目录生成；这不是当前项目的准入或执行证明。
见[选型指南](builtin-steps.md)。字段、输出、平台和项目扩展以目标项目实时目录为准。

## Editor UI Toolkit 与窗口证据

| Step ID | 用途 |
| --- | --- |
| `upilot.flow.failure_snapshot` | 采集失败界面截图 |
| `upilot.flow.ui.assert_bound_value` | 验证 UI Toolkit 绑定值 |
| `upilot.flow.ui.assert_disabled` | 验证 UI Toolkit 元素禁用 |
| `upilot.flow.ui.assert_enabled` | 验证 UI Toolkit 元素启用 |
| `upilot.flow.ui.assert_not_visible` | 验证 UI Toolkit 元素不可见 |
| `upilot.flow.ui.assert_property` | 验证 UI Toolkit 元素属性 |
| `upilot.flow.ui.assert_text` | 验证 UI Toolkit 文本 |
| `upilot.flow.ui.assert_text_contains` | 验证 UI Toolkit 文本包含内容 |
| `upilot.flow.ui.assert_value` | 验证 UI Toolkit 控件值 |
| `upilot.flow.ui.assert_visible` | 验证 UI Toolkit 元素可见 |
| `upilot.flow.ui.click` | 点击 UI Toolkit 元素 |
| `upilot.flow.ui.click_popup_item` | 选择 UI Toolkit 下拉项 |
| `upilot.flow.ui.close_tab` | 关闭 UI Toolkit 页签 |
| `upilot.flow.ui.double_click` | 双击 UI Toolkit 元素 |
| `upilot.flow.ui.drag` | 拖拽 UI Toolkit 元素 |
| `upilot.flow.ui.drag_reorder` | 调整 UI Toolkit 列表顺序 |
| `upilot.flow.ui.drag_scroller` | 拖动 UI Toolkit 滚动条 |
| `upilot.flow.ui.execute_command` | 发送 UI Toolkit 执行命令 |
| `upilot.flow.ui.focus` | 聚焦 UI Toolkit 元素 |
| `upilot.flow.ui.hover` | 悬停 UI Toolkit 元素 |
| `upilot.flow.ui.navigate_breadcrumb` | 点击 UI Toolkit 面包屑 |
| `upilot.flow.ui.page_scroller` | 翻页 UI Toolkit 滚动条 |
| `upilot.flow.ui.press_key` | 发送 UI Toolkit 按键 |
| `upilot.flow.ui.press_key_combination` | 发送 UI Toolkit 组合键 |
| `upilot.flow.ui.probe_exists` | 探测 UI Toolkit 元素是否存在 |
| `upilot.flow.ui.read_breadcrumbs` | 读取 UI Toolkit 面包屑路径 |
| `upilot.flow.ui.resize_column` | 设置 UI Toolkit 列宽 |
| `upilot.flow.ui.screenshot` | 采集界面截图 |
| `upilot.flow.ui.scroll` | 滚动 UI Toolkit 视图 |
| `upilot.flow.ui.select_list_item` | 选择 UI Toolkit 列表项 |
| `upilot.flow.ui.select_option` | 选择 UI Toolkit 下拉选项 |
| `upilot.flow.ui.select_tab` | 切换 UI Toolkit 页签 |
| `upilot.flow.ui.select_tree_item` | 选择 UI Toolkit 树节点 |
| `upilot.flow.ui.set_bound_value` | 设置 UI Toolkit 绑定值 |
| `upilot.flow.ui.set_slider` | 设置 UI Toolkit 滑块值 |
| `upilot.flow.ui.set_split_view_size` | 设置 UI Toolkit 分栏大小 |
| `upilot.flow.ui.set_value` | 设置 UI Toolkit 控件值 |
| `upilot.flow.ui.sort_column` | 设置 UI Toolkit 列排序 |
| `upilot.flow.ui.toggle_foldout` | 切换 UI Toolkit 折叠状态 |
| `upilot.flow.ui.toggle_mask_option` | 切换 UI Toolkit 掩码选项 |
| `upilot.flow.ui.type_text` | 输入 UI Toolkit 文本 |
| `upilot.flow.ui.type_text_fast` | 直接赋值 UI Toolkit 文本 |
| `upilot.flow.ui.validate_command` | 发送 UI Toolkit 命令校验事件 |
| `upilot.flow.ui.wait_for_element` | 等待 UI Toolkit 元素 |

## Editor 操作与模式

| Step ID | 用途 |
| --- | --- |
| `upilot.editor_assert` | 验证编辑器控件状态 |
| `upilot.editor_click` | 点击编辑器控件 |
| `upilot.editor_drag_drop` | 跨窗口拖放 Unity 对象 |
| `upilot.editor_input` | 输入编辑器文本 |
| `upilot.editor_keypress` | 发送编辑器按键 |
| `upilot.editor_menu_execute` | 执行编辑器菜单命令 |
| `upilot.editor_scroll` | 滚动编辑器控件 |
| `upilot.editor_wait` | 等待编辑器控件状态 |
| `upilot.ensure_focus` | 获取并验证交互焦点 |
| `upilot.enter_edit_mode` | 返回编辑模式 |
| `upilot.enter_play_mode` | 进入运行模式 |
| `upilot.pause_play_mode` | 暂停运行模式 |
| `upilot.resume_play_mode` | 恢复运行模式 |

## IMGUI 输入与观察

| Step ID | 用途 |
| --- | --- |
| `upilot.flow.ui.imgui_assert_text` | 验证 IMGUI 文本 |
| `upilot.flow.ui.imgui_assert_value` | 验证 IMGUI 控件值 |
| `upilot.flow.ui.imgui_assert_visible` | 验证 IMGUI 控件可见 |
| `upilot.flow.ui.imgui_click` | 点击 IMGUI 控件 |
| `upilot.flow.ui.imgui_double_click` | 双击 IMGUI 控件 |
| `upilot.flow.ui.imgui_focus` | 聚焦 IMGUI 控件 |
| `upilot.flow.ui.imgui_hover` | 悬停 IMGUI 控件 |
| `upilot.flow.ui.imgui_press_key` | 发送 IMGUI 按键 |
| `upilot.flow.ui.imgui_press_key_combination` | 发送 IMGUI 组合键 |
| `upilot.flow.ui.imgui_read_value` | 读取 IMGUI 控件值 |
| `upilot.flow.ui.imgui_right_click` | 右键点击 IMGUI 控件 |
| `upilot.flow.ui.imgui_scroll` | 滚动 IMGUI 控件 |
| `upilot.flow.ui.imgui_select_option` | 选择 IMGUI 选项 |
| `upilot.flow.ui.imgui_type` | 输入 IMGUI 文本 |
| `upilot.flow.ui.imgui_wait` | 等待 IMGUI 控件状态 |

## PlayMode 运行时 UI

| Step ID | 用途 |
| --- | --- |
| `upilot.runtime_ui_assert` | 验证运行时界面状态 |
| `upilot.runtime_ui_click` | 点击运行时界面控件 |
| `upilot.runtime_ui_double_click` | 双击运行时 UI 控件 |
| `upilot.runtime_ui_drag` | 拖拽运行时 UI 控件 |
| `upilot.runtime_ui_input` | 输入运行时界面文本 |
| `upilot.runtime_ui_long_press` | 长按运行时 UI 控件 |
| `upilot.runtime_ui_scroll` | 滚动运行时 UI 控件 |
| `upilot.runtime_ui_scroll_to` | 定位运行时 UI 列表 |
| `upilot.runtime_ui_swipe` | 滑动运行时 UI 控件 |
| `upilot.runtime_ui_wait` | 等待运行时界面状态 |

## 场景、选择、对象与组件

| Step ID | 用途 |
| --- | --- |
| `upilot.component_add` | 添加组件 |
| `upilot.component_assert` | 验证组件状态 |
| `upilot.component_remove` | 移除组件 |
| `upilot.component_set` | 设置组件属性 |
| `upilot.component_wait` | 等待组件状态 |
| `upilot.object_assert` | 验证场景对象状态 |
| `upilot.object_create` | 创建场景对象 |
| `upilot.object_delete` | 删除场景对象 |
| `upilot.object_duplicate` | 复制场景对象 |
| `upilot.object_modify` | 修改场景对象属性 |
| `upilot.object_set_active` | 设置场景对象激活状态 |
| `upilot.object_wait` | 等待场景对象状态 |
| `upilot.open_scene` | 打开场景 |
| `upilot.scene_assert` | 验证场景状态 |
| `upilot.scene_save` | 保存场景 |
| `upilot.scene_set_active` | 设置活动场景 |
| `upilot.selection_assert` | 验证编辑器选择对象 |
| `upilot.selection_clear` | 清空编辑器选择对象 |
| `upilot.selection_set` | 设置编辑器选择对象 |

## 断言、工作区、证据与通用动作

| Step ID | 用途 |
| --- | --- |
| `upilot.assert_output.boolean` | 验证布尔输出 |
| `upilot.assert_output.integer` | 验证整数输出 |
| `upilot.assert_output.null` | 验证空值输出 |
| `upilot.assert_output.number` | 验证数值输出 |
| `upilot.assert_output.string` | 验证字符串输出 |
| `upilot.assetprobe.apply` | 执行冻结资源计划 |
| `upilot.assetprobe.report` | 导出本次资源配方报告 |
| `upilot.assetprobe.sprite_apply` | 执行冻结 Sprite 替换 |
| `upilot.assetprobe.sprite_preview` | 预览 Sprite 引用替换 |
| `upilot.assetprobe.texture_importer_preview` | 预览 TextureImporter 修改 |
| `upilot.assetprobe.verify_sprite` | 显式验证 Sprite 替换结果 |
| `upilot.assetprobe.verify_subassets` | 显式验证导入后子资源 |
| `upilot.capture_snapshot` | 采集并验证截图证据 |
| `upilot.console_capture_start` | 开始采集控制台日志 |
| `upilot.console_query` | 查询本次控制台日志 |
| `upilot.fast_capture` | 截图并等待保存 |
| `upilot.memory.analyze` | 内存快照分析 |
| `upilot.method_call` | 调用指定静态方法 |
| `upilot.rendering.assert` | 渲染诊断结果断言 |
| `upilot.rendering.associate` | 关联原Capture证据 |
| `upilot.rendering.compare` | 原测量兼容比较 |
| `upilot.rendering.overlay` | 捕获Bounds叠加 |
| `upilot.rendering.sample` | 隔离渲染实验 |
| `upilot.rendering.scan` | 只读渲染诊断 |
| `upilot.ugui.apply` | 应用冻结的 UGUI 计划 |
| `upilot.ugui.assert_rect` | 断言 UGUI 矩形 |
| `upilot.ugui.capture` | UGUI 离屏 PNG |
| `upilot.ugui.preview` | UGUI 布局预览 |
| `upilot.ugui.resolve_targets` | 解析 UGUI 布局目标 |
| `upilot.unity_test_run` | 运行 Unity 原生测试 |
| `upilot.wait_seconds` | 等待指定时长 |
| `upilot.workspace_create` | 创建临时验收工作区 |
| `upilot.workspace_release` | 释放临时验收工作区 |

## 菜单

| Step ID | 用途 |
| --- | --- |
| `upilot.flow.ui.assert_menu_item` | 验证菜单项可用 |
| `upilot.flow.ui.assert_menu_item_disabled` | 验证菜单项禁用 |
| `upilot.flow.ui.menu_item` | 操作或验证菜单项 |
| `upilot.flow.ui.open_context_menu` | 打开右键菜单 |
| `upilot.flow.ui.open_popup_menu` | 打开弹出菜单 |
| `upilot.flow.ui.select_context_menu_item` | 选择右键菜单项 |
| `upilot.flow.ui.select_popup_menu_item` | 选择弹出菜单项 |

## 资源、文件与 Prefab

| Step ID | 用途 |
| --- | --- |
| `upilot.asset_assert` | 验证资源状态 |
| `upilot.asset_copy` | 复制资源 |
| `upilot.asset_create_folder` | 创建资源文件夹 |
| `upilot.asset_delete` | 删除资源 |
| `upilot.asset_dependencies_assert` | 验证资源依赖 |
| `upilot.asset_move` | 移动资源 |
| `upilot.asset_wait` | 等待资源状态 |
| `upilot.file_fingerprint` | 读取单文件字节指纹 |
| `upilot.material_assert` | 验证材质属性 |
| `upilot.material_assign` | 设置对象材质 |
| `upilot.material_create` | 创建材质 |
| `upilot.prefab_create` | 创建预制体 |
| `upilot.prefab_instantiate` | 实例化预制体 |
| `upilot.prefab_patch_apply` | 应用预制体修改 |
| `upilot.prefab_patch_preview` | 预览预制体修改 |
| `upilot.shader_assert` | 验证着色器状态 |

## 追踪与方法计时

| Step ID | 用途 |
| --- | --- |
| `upilot.method_profiler_install` | 安装方法耗时监控 |
| `upilot.method_profiler_uninstall` | 卸载本次监控并生成报告 |
| `upilot.tracer_events` | 读取方法追踪事件 |
| `upilot.tracer_install` | 安装本 Case 追踪点 |
| `upilot.tracer_status` | 读取方法追踪状态 |
| `upilot.tracer_uninstall` | 卸载本 Case 追踪点 |
