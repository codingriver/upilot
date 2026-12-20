// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    // 编辑器恢复由同一个 FSM 接纳；网络回调不能结束等待或重开准入。
    internal sealed class WaitingForEditorState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.WaitingForEditor;
    }
}
