# 对象身份和版本

[UPilotEntityIds](../../../../Editor/Core/UPilotEntityIds.cs) 在 UNITY_6000_4_OR_NEWER 使用 64 位 EntityId 转换，旧版本保留原 int 的完整位模式。检查 RenderingFacts、FastCapture 和插件自有转换，避免在 6000.3 绑定仅 6000.4 提供的 API。SceneHandle 对照实际场景和各版本可用类型，避免直接比较不同装箱类型。传输大整数见[Wire ID](../../upilot-server-development/references/wire-contracts.md)。

覆盖零、已销毁、负实例 ID 位模式、大 ID、同名对象和场景身份。TreeView、URP、TMP、Input System 和原生菜单各自核对版本条件。按[验收矩阵](../../upilot-acceptance/references/compatibility.md)声明验证范围。
