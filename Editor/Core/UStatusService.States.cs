// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot
{
    public sealed partial class UStatusService
    {
        public static bool IsIdle(UStatus status) => status == UStatus.EditModeIdle ||
            status == UStatus.EditModePausedIdle || status == UStatus.PlayModeIdle || status == UStatus.PlayModePausedIdle;

        public static bool IsCompiling(UStatus status) => status == UStatus.EditModeCompiling ||
            status == UStatus.EditModePausedCompiling || status == UStatus.PlayModeCompiling || status == UStatus.PlayModePausedCompiling;

        // Enum predicates are projections, not operation admission policies.
        public static bool IsBusy(UStatus status) => status == UStatus.Unknown || IsReloading(status) ||
            status == UStatus.EnteringPlayMode || status == UStatus.ExitingPlayMode || status == UStatus.Quitting ||
            status == UStatus.BuildingPlayer || IsCompiling(status) || Activity(status) == "reload_pending" ||
            Activity(status) == "updating" || Activity(status) == "deferred";

        internal static string Activity(UStatus status) => status switch
        {
            UStatus.EditModeIdle or UStatus.EditModePausedIdle or UStatus.PlayModeIdle or UStatus.PlayModePausedIdle => "idle",
            UStatus.EditModeCompiling or UStatus.EditModePausedCompiling or UStatus.PlayModeCompiling or UStatus.PlayModePausedCompiling => "compiling",
            UStatus.EditModeCompileReloadPending or UStatus.EditModePausedCompileReloadPending or
                UStatus.PlayModeCompileReloadPending or UStatus.PlayModePausedCompileReloadPending => "reload_pending",
            UStatus.EditModeCompileFailed or UStatus.EditModePausedCompileFailed or UStatus.PlayModeCompileFailed or UStatus.PlayModePausedCompileFailed => "failed",
            UStatus.EditModeUpdatingAssets or UStatus.EditModePausedUpdatingAssets or UStatus.PlayModeUpdatingAssets or UStatus.PlayModePausedUpdatingAssets => "updating",
            UStatus.PlayModeCompileDeferred or UStatus.PlayModePausedCompileDeferred => "deferred",
            _ => "transition",
        };

        public static string Describe(UStatus status)
        {
            var name = status.ToString();
            var mode = name.StartsWith("EditModePaused", StringComparison.Ordinal) ? "编辑模式（暂停开启）" :
                name.StartsWith("EditMode", StringComparison.Ordinal) ? "编辑模式" :
                name.StartsWith("PlayModePaused", StringComparison.Ordinal) ? "播放已暂停" :
                name.StartsWith("PlayMode", StringComparison.Ordinal) ? "播放中" : "";
            var activity = Activity(status);
            if (activity != "transition") return mode + " · " + (activity switch
            {
                "idle" => "空闲", "compiling" => "正在编译", "reload_pending" => "等待编译后域重载",
                "failed" => "存在编译错误", "updating" => "正在刷新资源",
                "deferred" => "Unity 编译已延期", _ => "状态待确认",
            });
            return status switch
            {
                UStatus.EnteringPlayMode => "正在进入播放模式", UStatus.ExitingPlayMode => "正在退出播放模式",
                UStatus.CompileDomainReloading => "编译后域重载中", UStatus.PlayModeDomainReloading => "播放模式切换域重载中",
                UStatus.DomainReloading => "域重载中，原因未确认", UStatus.Quitting => "Unity 正在退出",
                UStatus.BuildingPlayer => "正在构建 Player", _ => "Unity 状态待确认",
            };
        }

        private static UStatus InMode(UStatusSnapshot value, UStatus edit, UStatus editPaused, UStatus play, UStatus playPaused) =>
            value.isPlaying ? (value.isPaused ? playPaused : play) : (value.isPaused ? editPaused : edit);

        internal static UStatus Classify(UStatusSnapshot value)
        {
            if (value.quitting) return UStatus.Quitting;
            if (value.reloadPending) return value.reloadCause == "compilation" ? UStatus.CompileDomainReloading :
                value.reloadCause == "playmode" ? UStatus.PlayModeDomainReloading : UStatus.DomainReloading;
            if (!value.factsObserved) return UStatus.Unknown;
            // Unity 的 isCompiling 也包含排队请求。已确认尚未运行的请求不能把模式切换误报为编译开始。
            bool pendingModeTransition = value.nativeCompilerFactsAvailable && value.compilationRequested && !value.compilerRunning
                && (value.modeTransition == "enteringPlay" || value.modeTransition == "exitingPlay"
                    || value.playingOrWillChange != value.isPlaying);
            if (value.compilerRunning || value.unityIsCompiling && !pendingModeTransition && !IsCompilationDeferred(value) && !value.compileReloadPending) return InMode(value, UStatus.EditModeCompiling, UStatus.EditModePausedCompiling,
                UStatus.PlayModeCompiling, UStatus.PlayModePausedCompiling);
            if (value.modeTransition == "enteringPlay") return UStatus.EnteringPlayMode;
            if (value.modeTransition == "exitingPlay") return UStatus.ExitingPlayMode;
            if (value.playingOrWillChange != value.isPlaying)
                return value.isPlaying ? UStatus.ExitingPlayMode : UStatus.EnteringPlayMode;
            if (value.isBuildingPlayer) return UStatus.BuildingPlayer;
            if (value.isUpdating) return InMode(value, UStatus.EditModeUpdatingAssets, UStatus.EditModePausedUpdatingAssets,
                UStatus.PlayModeUpdatingAssets, UStatus.PlayModePausedUpdatingAssets);
            if (value.compileReloadPending) return InMode(value, UStatus.EditModeCompileReloadPending, UStatus.EditModePausedCompileReloadPending,
                UStatus.PlayModeCompileReloadPending, UStatus.PlayModePausedCompileReloadPending);
            if (IsCompilationDeferred(value)) return value.isPaused ? UStatus.PlayModePausedCompileDeferred : UStatus.PlayModeCompileDeferred;

            return value.scriptCompilationFailed
                ? InMode(value, UStatus.EditModeCompileFailed, UStatus.EditModePausedCompileFailed, UStatus.PlayModeCompileFailed, UStatus.PlayModePausedCompileFailed)
                : InMode(value, UStatus.EditModeIdle, UStatus.EditModePausedIdle, UStatus.PlayModeIdle, UStatus.PlayModePausedIdle);
        }

        // A downgrade for pre-v2 Servers, never read back into the owner or used for new admission.
        internal static UStatusSnapshot LegacySnapshot(UStatusSnapshot value)
        {
            var legacy = value.Copy(); legacy.version = 1;
            legacy.status = value.status == UStatus.Unknown ? UStatus.Unknown :
                value.quitting ? UStatus.Quitting : IsReloading(value.status) ? (value.status == UStatus.CompileDomainReloading ? UStatus.CompileReloading :
                    value.status == UStatus.PlayModeDomainReloading ? UStatus.PlayModeReloading : UStatus.Reloading) :
                value.compilerRunning ? UStatus.Compiling : value.compileReloadPending ? UStatus.Unknown :
                value.isUpdating ? UStatus.UpdatingAssets :
                value.modeTransition == "enteringPlay" ? UStatus.EnteringPlayMode :
                value.modeTransition == "exitingPlay" ? UStatus.ExitingPlayMode :
                value.playingOrWillChange != value.isPlaying ? (value.isPlaying ? UStatus.ExitingPlayMode : UStatus.EnteringPlayMode) :
                value.isPaused ? UStatus.Paused : value.isPlaying ? UStatus.Playing : UStatus.EditMode;
            return legacy;
        }
    }
}
