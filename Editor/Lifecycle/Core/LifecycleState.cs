// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    /// <summary>UPilot 服务生命周期状态。枚举值用于索引状态节点数组，并写入生命周期快照。</summary>
    public enum LifecycleState
    {
        /// <summary>读取并核验当前编辑器会话的操作记录，恢复原操作及其剩余期限。没有可恢复记录时进入离线状态。</summary>
        Restoring = 0,

        /// <summary>当前没有已验证的服务连接。可请求启动 Server 或连接已有实例；Server 进程是否仍在运行需单独检查。</summary>
        Offline = 1,

        /// <summary>Manager 已接纳操作，正在核验并固定本次使用的端口、运行环境或停止目标，随后按操作类型启动、连接、停止或断开服务。</summary>
        Preparing = 2,

        /// <summary>停止本次操作指定的 Server 并确认进程退出、端口释放。停止完成后，按请求进入离线、重新启动、应用更新或修复。</summary>
        Stopping = 3,

        /// <summary>按已固定的启动参数派发一次 Server 进程启动，记录进程回执；启动动作完成后进入连接阶段。</summary>
        Launching = 4,

        /// <summary>Unity Bridge 正在连接本次操作指定的 WebSocket 端点。连接失败时按原操作的重试安排和期限处理，连接建立后进入身份验证。</summary>
        Connecting = 5,

        /// <summary>连接已建立，正在核验项目身份与发布版本。认证成功后同步连接；认证期间断线则返回连接阶段。</summary>
        Authenticating = 6,

        /// <summary>核验当前连接的启动握手回执。回执有效且已派发的动作均已完成后，普通连接进入就绪，更新操作进入版本验证。</summary>
        Synchronizing = 7,

        /// <summary>当前服务操作已成功，连接身份和启动握手均已确认。重复的启动或连接请求可复用当前连接，掉线后可进入重连流程。</summary>
        Ready = 8,

        /// <summary>服务操作失败、超时，或恢复记录校验失败。主窗口显示“需修复”，可检查故障原因及尚待确认的动作，再决定如何恢复。</summary>
        Faulted = 9,

        /// <summary>在原操作期限内清理已核实归属的进程，并检查端口释放情况。清理结果与原始故障一并记录，原操作以失败结束。</summary>
        CleaningUp = 10,

        /// <summary>旧服务已停止，正在安装目标包或激活目标 Server。需要加载新包时等待重载；应用完成后按更新选项重新启动或保持离线。</summary>
        ApplyingUpdate = 11,

        /// <summary>包安装已派发，等待新的 Unity 脚本域加载目标版本。验证域标识和包版本后，继续同一更新操作。</summary>
        WaitingForReload = 12,

        /// <summary>更新后的服务已完成握手，正在核对实际加载的包与运行中的 Server 版本。目标版本验证通过后进入就绪。</summary>
        VerifyingUpdate = 13,

        /// <summary>旧服务已停止，正在修复并验证所选 Server 运行环境。确认修复完成后，使用已验证的参数启动服务。</summary>
        Repairing = 14,

        /// <summary>编译或脚本域重载打断了连接流程。编辑器恢复后，在原期限内继续挂起的操作，或按已记录的请求重新连接。</summary>
        WaitingForEditor = 15
    }
}
