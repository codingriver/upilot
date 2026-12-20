// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>The only writer of unified Unity/compile status, independent of Bridge/service lifetime.</summary>
    public sealed partial class UStatusService
    {
        private static readonly Lazy<UStatusService> Owner = new(CreateEditorOwner);
        private const int PersistIntervalMs = 2000;
        private readonly string _statePath, _stagingPath, _publishedSessionKey;
        private bool _publishedInSession;
        private readonly Func<long> _clock;
        private readonly int _ownerThread;
        private volatile UStatusSnapshot _snapshot;
        private object _compilerContext;
        private int _compiledAssemblies, _stableModeObservations;
        private bool _compilerFailed, _compilerCallbacksPending;
        private long _lastPersistedAt, _retryPersistAt;
        private string _persistenceError = "";
        private event Action<UStatusSnapshot> Observed;

        public static UStatus Current
        {
            get { var value = Owner.IsValueCreated ? Owner.Value._snapshot : null; return IsFresh(value, Now()) ? value.status : UStatus.Unknown; }
        }
        // Read-only callers may run on transport threads before Editor initialization.
        // They must never construct the owner or touch Unity APIs.
        public static UStatusSnapshot Snapshot => Owner.IsValueCreated ? Owner.Value._snapshot.Copy() : new UStatusSnapshot();
        /// <summary>Read-only Unity/compile detail; never initializes owners or decides command admission.</summary>
        public static UStatusView DetailedStatus => new(Snapshot, Now());
        public static string PersistenceError => Owner.IsValueCreated ? Owner.Value._persistenceError : "not_initialized";
        public static event Action<UStatusSnapshot> Changed
        {
            add => Owner.Value.Observed += value;
            remove { if (Owner.IsValueCreated) Owner.Value.Observed -= value; }
        }

        internal static void EnsureInitialized() { _ = Owner.Value; }
        internal static UStatusService EditorOwner => Owner.Value;
        internal static bool IsFresh(UStatusSnapshot value, long now) => value != null &&
            value.observedAt > 0 && now >= value.observedAt && now - value.observedAt <= UPilotCacheConfig.DefaultContextStaleMs;
        public static bool IsReloading(UStatus status) => status == UStatus.DomainReloading ||
            status == UStatus.CompileDomainReloading || status == UStatus.PlayModeDomainReloading ||
            status == UStatus.Reloading || status == UStatus.CompileReloading || status == UStatus.PlayModeReloading;

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            if (!UPilotEditorProcess.IsMainEditorProcess()) return;
            try { EnsureInitialized(); }
            catch (Exception ex) { Logger.ReportFailure("USTATUS", "初始化 Unity 状态失败", ex); }
        }

        [UnityEditor.Callbacks.DidReloadScripts]
        private static void ScriptsReloaded()
        {
            if (!UPilotEditorProcess.IsMainEditorProcess()) return;
            Owner.Value.AfterReload();
        }

        private static UStatusService CreateEditorOwner()
        {
            var project = Path.GetFullPath(Path.GetDirectoryName(Application.dataPath));
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var owner = new UStatusService(project, process.Id, UPilotEditorProcess.GetCurrentProcessCreatedAt(), Now);
            // The owner is initialized before CompileService/Bridge subscribe to these events.
            EditorApplication.update += owner.Sample;
            EditorApplication.playModeStateChanged += owner.PlayModeChanged;
            EditorApplication.pauseStateChanged += owner.PauseChanged;
            EditorApplication.quitting += owner.Quitting;
            CompilationPipeline.compilationStarted += owner.CompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += owner.AssemblyFinished;
            CompilationPipeline.compilationFinished += owner.CompilationFinished;
            AssemblyReloadEvents.beforeAssemblyReload += owner.BeforeReload;
            AssemblyReloadEvents.afterAssemblyReload += owner.AfterReload;
            owner.Sample();
            return owner;
        }

        // Isolated owner used by focused tests; it never subscribes to live Editor events.
        internal UStatusService(string project, int processId, long processCreatedAt, Func<long> clock)
        {
            project = Path.GetFullPath(project);
            _clock = clock; _ownerThread = Thread.CurrentThread.ManagedThreadId;
            _statePath = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, project);
            _stagingPath = _statePath + ".tmp";
            _publishedSessionKey = $"CodingRiver.UPilot.UStatus.Published|{project}|{processId}|{processCreatedAt}";
            _publishedInSession = SessionState.GetBool(_publishedSessionKey, false);
            _snapshot = new UStatusSnapshot { projectPath = project, processId = processId,
                processCreatedAt = processCreatedAt, producerEpoch = Guid.NewGuid().ToString("N"), domainGeneration = 1 };
            Restore();
        }

        internal UStatusSnapshot Read() => _snapshot.Copy();

        private void Sample()
        {
            var native = UStatusNativeCompiler.Read();
            ObserveFacts(EditorApplication.isPlaying, EditorApplication.isPaused,
                EditorApplication.isPlayingOrWillChangePlaymode, EditorApplication.isCompiling, EditorApplication.isUpdating,
                EditorPrefs.GetInt(UPilotUnityConfiguration.CompilationPreference, -1), BuildPipeline.isBuildingPlayer,
                EditorUtility.scriptCompilationFailed, native);
        }

        internal void ObserveFacts(bool playing, bool paused, bool willPlay, bool compiling, bool updating,
            int compilationDuringPlay = -1, bool buildingPlayer = false, bool scriptCompilationFailed = false,
            UStatusNativeCompiler.Facts native = default)
        {
            var next = Read();
            next.factsObserved = true;
            next.isPlaying = playing; next.isPaused = paused; next.playingOrWillChange = willPlay;
            next.unityIsCompiling = compiling; next.isUpdating = updating;
            if (!scriptCompilationFailed || ((compiling || (native.Available && native.Running)) && !_compilerCallbacksPending))
                next.failedCompileCycleId = "";
            next.isBuildingPlayer = buildingPlayer; next.scriptCompilationFailed = scriptCompilationFailed;
            next.scriptCompilationDuringPlay = compilationDuringPlay;
            next.nativeCompilerFactsAvailable = native.Available;
            next.compilationRequested = native.Requested; next.scriptsCompiledSinceReload = native.CompiledSinceReload;
            // Native snapshots repair missed callbacks without inventing an operation identity.
            if (native.Available) next.compilerRunning = native.Running;
            else if (!compiling) next.compilerRunning = false;
            if (native.Available)
                next.compileReloadPending = native.CompiledSinceReload && !native.Running && !scriptCompilationFailed;
            else if (scriptCompilationFailed) next.compileReloadPending = false;
            bool entering = next.modeTransition == "enteringPlay";
            bool exiting = next.modeTransition == "exitingPlay";
            if ((entering || exiting) && playing == entering && willPlay == playing &&
                !compiling && !updating && !next.reloadPending)
            {
                if (++_stableModeObservations >= 2) next.modeTransition = "";
            }
            else _stableModeObservations = 0;
            Commit(next);
        }

        private void PauseChanged(PauseState _) => Sample();
        internal void PlayModeChanged(PlayModeStateChange change)
        {
            var next = Read(); _stableModeObservations = 0;
            next.modeTransition = change == PlayModeStateChange.ExitingEditMode ? "enteringPlay" :
                change == PlayModeStateChange.ExitingPlayMode ? "exitingPlay" : "";
            if (change == PlayModeStateChange.EnteredPlayMode) next.isPlaying = next.playingOrWillChange = true;
            if (change == PlayModeStateChange.EnteredEditMode) next.isPlaying = next.isPaused = next.playingOrWillChange = false;
            Commit(next, true);
        }

        internal void CompilationStarted(object context)
        {
            if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
            _compilerContext = context; _compiledAssemblies = 0; _compilerFailed = false;
            _compilerCallbacksPending = true;
            var next = Read(); next.compileCycleId = Guid.NewGuid().ToString("N"); next.failedCompileCycleId = "";
            next.compilerRunning = true; next.compileReloadPending = false;
            Commit(next, true);
        }

        internal void AssemblyFinished(string assembly, CompilerMessage[] messages)
        {
            if (!_compilerCallbacksPending || UPilotDiagnosticModuleService.IsCompilationPath(assembly)) return;
            _compiledAssemblies++;
            if (messages != null)
                foreach (var message in messages) if (message.type == CompilerMessageType.Error) _compilerFailed = true;
        }

        internal void CompilationFinished(object context)
        {
            if (!_compilerCallbacksPending || !ReferenceEquals(context, _compilerContext)) return;
            var next = Read(); next.compilerRunning = false;
            // Changed Editor-assembly callbacks cover the interval before the next native sample.
            // A finished callback alone (including no-change compiles) never creates a pending reload.
            next.compileReloadPending = _compiledAssemblies > 0 && !_compilerFailed && !next.isBuildingPlayer;
            next.scriptCompilationFailed |= _compilerFailed;
            next.failedCompileCycleId = _compilerFailed ? next.compileCycleId : "";
            _compilerContext = null;
            _compilerCallbacksPending = false;
            Commit(next, true);
        }

        internal void BeforeReload()
        {
            var next = Read();
            if (next.reloadPending) return;
            bool compile = next.compileReloadPending && !string.IsNullOrEmpty(next.compileCycleId);
            bool mode = next.modeTransition == "enteringPlay" || next.modeTransition == "exitingPlay";
            next.reloadCause = compile && !mode ? "compilation" : mode && !compile ? "playmode" :
                compile && mode ? "ambiguous" : "unknown";
            next.reloadCompileCycleId = compile ? next.compileCycleId : "";
            next.reloadId = Guid.NewGuid().ToString("N"); next.reloadStartedAt = _clock(); next.reloadCompletedAt = 0;
            next.reloadPending = true;
            Commit(next, true);
        }

        internal void AfterReload()
        {
            var next = Read();
            // Both afterAssemblyReload and DidReloadScripts can report the same boundary.
            if (!next.reloadPending && next.reloadCompletedAt > 0) return;
            if (string.IsNullOrEmpty(next.reloadId))
            { next.reloadId = Guid.NewGuid().ToString("N"); next.reloadCause = "unknown"; }
            next.reloadPending = next.compilerRunning = next.compileReloadPending = false;
            next.reloadCompletedAt = _clock();
            next.factsObserved = false; // The new domain must sample current facts before publishing a stable mode.
            Commit(next, true);
        }

        private void Quitting()
        {
            var next = Read(); next.quitting = true; Commit(next, true);
            EditorApplication.update -= Sample;
        }

        // Unity can raise its native flag for a deferred request without starting a compiler.
        // Only a fresh stable PlayMode sample with the observed defer preference permits this.
        private static bool IsCompilationDeferred(UStatusSnapshot value) => value.nativeCompilerFactsAvailable
            && value.compilationRequested && value.unityIsCompiling
            && value.scriptCompilationDuringPlay == 1 && value.isPlaying && value.playingOrWillChange
            && string.IsNullOrEmpty(value.modeTransition) && !value.isUpdating && !value.quitting
            && !value.compilerRunning && !value.compileReloadPending && !value.reloadPending;

        private void Commit(UStatusSnapshot next, bool boundary = false)
        {
            if (Thread.CurrentThread.ManagedThreadId != _ownerThread) throw new InvalidOperationException("USTATUS_MAIN_THREAD_REQUIRED");
            var previous = _snapshot;
            next.compileDeferred = IsCompilationDeferred(next);
            next.status = Classify(next);
            next.playModeState = next.modeTransition.Length > 0 ? next.modeTransition :
                next.playingOrWillChange != next.isPlaying ? (next.isPlaying ? "exitingPlay" : "enteringPlay") :
                next.isPlaying ? (next.isPaused ? "pause" : "play") : "edit";
            next.sequence = previous.sequence + 1; next.observedAt = _clock();
            _snapshot = next;
            if (previous.observedAt <= 0 || previous.status != next.status)
            {
                var initialized = previous.observedAt <= 0;
                var transition = initialized ? "初始化 state=" + next.status : "状态切换 " + previous.status + " -> " + next.status;
                Logger.Lifecycle(initialized ? "ustatus.initialized" : "ustatus.changed",
                    "UStatus " + transition + " sequence=" + next.sequence + " domain=" + next.domainGeneration +
                    " compileCycleId=" + next.compileCycleId + " reloadId=" + next.reloadId + " reloadCause=" + next.reloadCause);
            }
            bool changed = boundary || previous.status != next.status || previous.playModeState != next.playModeState ||
                previous.unityIsCompiling != next.unityIsCompiling || previous.isUpdating != next.isUpdating
                || previous.compileDeferred != next.compileDeferred
                || previous.scriptCompilationDuringPlay != next.scriptCompilationDuringPlay
                || previous.scriptCompilationFailed != next.scriptCompilationFailed;
            if (changed || (next.observedAt >= _retryPersistAt && next.observedAt - _lastPersistedAt >= PersistIntervalMs))
                Persist(next);
            if (!changed || Observed == null) return;
            foreach (Action<UStatusSnapshot> observer in Observed.GetInvocationList())
            {
                try { observer(next.Copy()); }
                catch (Exception ex) { Logger.ReportFailure("USTATUS", "Unity 状态订阅者执行失败", ex); }
            }
        }

        private void Restore()
        {
            string path = _statePath;
            try
            {
                string json = ReadIfPresent(path);
                if (json == null && !_publishedInSession)
                {
                    // A package upgrade can reload the domain in the same Editor process.
                    path = Path.Combine(_snapshot.projectPath, UPilotOutputPaths.LegacyState, "EditorExecutionState.json");
                    json = ReadIfPresent(path);
                }
                if (json == null) return;
                var prior = JsonUtility.FromJson<UStatusSnapshot>(json);
                if (prior == null || prior.kind != "unity-status" || prior.version < 1 || prior.version > 3)
                    throw new InvalidDataException("Unsupported Unity status snapshot.");
                if (prior.processId != _snapshot.processId || prior.processCreatedAt != _snapshot.processCreatedAt ||
                    !string.Equals(prior.projectPath, _snapshot.projectPath, StringComparison.OrdinalIgnoreCase)) return;
                prior = prior.Copy(); prior.version = 3; prior.domainGeneration++; prior.sequence++;
                prior.status = UStatus.Unknown; prior.observedAt = 0;
                prior.factsObserved = false;
                _snapshot = prior;
            }
            catch (Exception ex) { Logger.ReportFailure("USTATUS", "读取 Unity 状态失败; path=" + path, ex); }
        }

        private static string ReadIfPresent(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(file);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private void Persist(UStatusSnapshot value)
        {
            try
            {
                string json = JsonUtility.ToJson(value, true);
                Directory.CreateDirectory(Path.GetDirectoryName(_statePath));
                File.WriteAllText(_stagingPath, json);
                UStatusSnapshotFile.Publish(_stagingPath, _statePath);
                _lastPersistedAt = value.observedAt;
                _retryPersistAt = 0;
                if (!_publishedInSession)
                {
                    SessionState.SetBool(_publishedSessionKey, true);
                    _publishedInSession = true;
                }
                if (_persistenceError.Length > 0) Logger.CloseDiagnostics(_statePath);
                _persistenceError = "";
            }
            catch (Exception ex)
            {
                _retryPersistAt = value.observedAt + PersistIntervalMs;
                _persistenceError = ex.GetType().Name;
                Logger.ReportFailure("USTATUS", "保存 Unity 状态失败; path=" + _statePath, ex, scope: _statePath,
                    fingerprint: "ustatus_persist|" + _statePath);
            }
        }

    }
}
