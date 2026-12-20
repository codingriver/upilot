# UGUI Layout

以[模块契约](../../../../Editor/UGUILayout/README.md)和[工具边界](../../../../skills/upilot-mcp/references/ugui-layout.md)核对参考空间、四角、轴向、锚点和驱动属性。预览冻结文档、选择、几何与依赖，提交验证原身份和自有 Undo 组。与 AssetProbe 的 Prefab 写入核对文档占用。

测试跨层级布局、拉伸、不可逆变换、TMP 缺失、参考图和 PNG 取景。运行时带回要在编辑态记录基线，播放时显式采集，回编辑态再次预览提交。拒绝过期对象和已改变的基线，验证关闭与重载时释放。

## 按变化选择回归场景

anchors固定/伸展、各pivot、尺寸差、父旋转/非均匀/负缩放、z保留；非共面/奇异矩阵拒绝。分布覆盖n=0/1/2、同中心、小数排序、负gap与显式allowOverlap。driver/未稳定布局/祖孙选择不无提示跳过。

所有支持Unity Undo的单批Scene/Prefab作者对象编辑动作验证一次Undo/Redo、Prefab override、dirty、创建/销毁/重挂、失败回滚不吞用户历史；多批次与外部Undo变化不误合并。文件保存、参考图共享配置和PNG等持久化单列原hash、备份、读回、失败及条件恢复验证，不纳入“一次Unity Undo”承诺。组合/解组覆盖非连续选择、Mask/布局/自定义组件/引用保护和shear拒绝。

预览后对象删除、父级/CanvasScaler变化、资源导入、Undo、Stage切换、Auto Save策略变化、reload均过期；重复Apply仅一次。Prefab Stage Auto Save开/关、respectStage/editOnly、nested/Variant/Scene实例、多场景、未保存Scene、只读资产、保存后读回、外部改写冲突分别覆盖。

参考图覆盖格式损坏/超限/丢失/内容变化、非英文路径、小数文化；所有关闭路径无Texture/PreviewScene/事件泄漏。PNG三Canvas模式、Mask/字体/透明背景与两管线；无业务Layer/Undo/Scene污染。PlayMode四种reload组合、重复事件、基线冲突、关闭插件不自动回写。
