// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Flow
{
    /// <summary>Flow 推进业务回调时统一使用的编辑器状态策略。</summary>
    public static class FlowRuntimeState
    {
        /// <summary>
        /// 仅根据可信 UStatus 判断当前是否允许推进。编译延期仍可使用已加载程序集。
        /// false 表示暂不可推进，不代表用例失败；实际编译中断、原始时限和所有权仍由执行器处理。
        /// </summary>
        public static bool CanContinueFlow() => Evaluate(UStatusService.Current);

        // 准入在一次捕获的权威状态上复用同一策略，避免诊断与决策读取不同帧。
        internal static bool Evaluate(UStatus status) => status == UStatus.EditModeIdle
            || status == UStatus.EditModePausedIdle || status == UStatus.PlayModeIdle
            || status == UStatus.PlayModePausedIdle || status == UStatus.PlayModeCompileDeferred
            || status == UStatus.PlayModePausedCompileDeferred;
    }
}
