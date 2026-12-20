// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot
{
    /// <summary>The single committed Editor mode/activity/compile state. Only Unity facts determine this projection; service and task lifetimes are separate.</summary>
    public enum UStatus
    {
        Unknown = 0,
        // Version 1 wire values only. The owner never commits these five legacy states.
        EditMode = 1,
        EnteringPlayMode = 2,
        Playing = 3,
        Paused = 4,
        ExitingPlayMode = 5,
        UpdatingAssets = 6,
        Compiling = 7,
        Reloading = 8,
        CompileReloading = 9,
        PlayModeReloading = 10,
        Quitting = 11,
        EditModeIdle = 12,
        EditModeCompileUnverified = 13,
        EditModeCompileQueued = 14,
        EditModeCompiling = 15,
        EditModeCompilerFinished = 16,
        EditModeCompileVerifying = 17,
        EditModeCompileFailed = 18,
        EditModeCompileVerificationFailed = 19,
        EditModeUpdatingAssets = 20,
        EditModePausedIdle = 21,
        EditModePausedCompileUnverified = 22,
        EditModePausedCompileQueued = 23,
        EditModePausedCompiling = 24,
        EditModePausedCompilerFinished = 25,
        EditModePausedCompileVerifying = 26,
        EditModePausedCompileFailed = 27,
        EditModePausedCompileVerificationFailed = 28,
        EditModePausedUpdatingAssets = 29,
        PlayModeIdle = 30,
        PlayModeCompileUnverified = 31,
        PlayModeCompileQueued = 32,
        PlayModeCompiling = 33,
        PlayModeCompilerFinished = 34,
        PlayModeCompileVerifying = 35,
        PlayModeCompileFailed = 36,
        PlayModeCompileVerificationFailed = 37,
        PlayModeUpdatingAssets = 38,
        PlayModeCompileDeferred = 39,
        PlayModePausedIdle = 40,
        PlayModePausedCompileUnverified = 41,
        PlayModePausedCompileQueued = 42,
        PlayModePausedCompiling = 43,
        PlayModePausedCompilerFinished = 44,
        PlayModePausedCompileVerifying = 45,
        PlayModePausedCompileFailed = 46,
        PlayModePausedCompileVerificationFailed = 47,
        PlayModePausedUpdatingAssets = 48,
        PlayModePausedCompileDeferred = 49,
        BuildingPlayer = 50,
        // V3 states. Earlier numeric values stay reserved for wire compatibility.
        EditModeCompileReloadPending = 51,
        EditModePausedCompileReloadPending = 52,
        PlayModeCompileReloadPending = 53,
        PlayModePausedCompileReloadPending = 54,
        DomainReloading = 55,
        CompileDomainReloading = 56,
        PlayModeDomainReloading = 57,
    }

    /// <summary>A detached observation. Modifying a returned copy cannot change the owner.</summary>
    [Serializable]
    public sealed class UStatusSnapshot
    {
        public int version = 3;
        public string kind = "unity-status";
        public UStatus status;
        public string projectPath, producerEpoch;
        public int processId, domainGeneration;
        public long processCreatedAt, sequence, observedAt;
        public bool isPlaying, isPaused, isUpdating, unityIsCompiling, playingOrWillChange;
        public string playModeState = "unknown";
        public string modeTransition = "";
        public string compileCycleId = "";
        public string failedCompileCycleId = ""; // Only an observed failed compiler callback binds this identity.
        public bool compilerRunning, compileReloadPending;
        public int scriptCompilationDuringPlay = -1;
        public bool compileDeferred;
        public string reloadId = "", reloadCause = "", reloadCompileCycleId = "";
        public long reloadStartedAt, reloadCompletedAt;
        public bool reloadPending, quitting;
        public bool isBuildingPlayer;
        public bool factsObserved, scriptCompilationFailed;
        public bool nativeCompilerFactsAvailable, compilationRequested, scriptsCompiledSinceReload;

        internal UStatusSnapshot Copy() => (UStatusSnapshot)MemberwiseClone();
    }
}
