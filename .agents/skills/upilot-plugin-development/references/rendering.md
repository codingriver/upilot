# 渲染诊断

[Rendering Facts](../../../../Editor/RenderingFacts/README.md) 保持无窗口、无服务状态。按[渲染模块契约](../../../../Editor/RenderingDiagnostics/README.md)区分通用事实、URP 专属适配、合批候选和实际事件。缺 marker 或管线不支持时保留未知。Overlay 仅清理自身回调和临时对象。

真实采样核对原 Profiler、样本组、隔离场景、相机蒙版、runInBackground 恢复及资源计数。报告预热与采样帧、丢样和限制。单帧事件见[Frame Debugger](frame-debugger.md)，短采样不能推出每对象 GPU 成本。

## 按变化选择回归场景

Mesh拓扑/子网格/空材质/同名不同资源/共享去重/不可读Mesh，MPB未知、lightmap/阴影/排序/负缩放与LOD因素。每条规则验证unknown与unsupported，不把候选判成真实batch。

身份覆盖未保存Scene、PrefabStage、多Scene、对象删除重建、资源移动重导入、Scene卸载、域变化。受控静态夹具中扫描前后对象、Mesh/材质实例数、dirty和ProjectSettings不变；另用动态夹具证明业务外部变化被如实记录，不误判成扫描写入或一致快照。

相机覆盖透视/正交/自定义矩阵/layer mask、SceneView与Game、多相机、URP stack、skinned bounds；几何相交不误称遮挡结果。Overlay多窗口隔离、回调/Handles状态恢复与清理失败占用。

Profiler覆盖已有capture不抢占、marker缺失/抑制不记0、单位/环境不匹配。样例覆盖实例数量/分块/颜色、无逐帧Mesh创建、Combine只对自有Root、成功/取消/失败均销毁资源。A/B报告含完整环境与原capture身份。
