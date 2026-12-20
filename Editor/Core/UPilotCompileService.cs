// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotCompileService
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompileRefresh = new("UPilot.Compile.Assets.Refresh");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompileRequest = new("UPilot.Compile.Request");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompileStarted = new("UPilot.Compile.Callback.Started");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompileFinished = new("UPilot.Compile.Callback.Finished");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompilePersist = new("UPilot.Compile.Evidence.Persist");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCompileVerify = new("UPilot.Compile.Evidence.Verify");

        private static readonly string CompileErrorsPath = UPilotStateLayout.PathFor(UPilotOutputPaths.CompileState);

        private readonly List<CompileErrorItemPayload> _lastErrors = new();
        private const int MaxPersistedWarnings = 1000;
        private readonly List<CompileErrorItemPayload> _lastWarnings = new();
        // Old persisted records have no warning detail list.  Keep that state
        // distinct from a newly observed compilation with zero warnings.
        private bool _warningDetailsAvailable = false;
        private bool _warningsTruncated;
        private int _lastWarningCount;
        private string _lastRequestId = string.Empty;
        private string _compileOperationId = string.Empty;
        private string _writeBatchId = string.Empty;
        private long _writeBatchCreatedAt;
        private string _compileOrigin = string.Empty;
        private string _reloadId = string.Empty;

        /// <summary>Active MCP compile.request id, or empty when compile was not started via MCP.</summary>
        public string LastRequestId => _lastRequestId;
        public string CompileOperationId => _compileOperationId;
        public string WriteBatchId => _writeBatchId;
        public long WriteBatchCreatedAt => _writeBatchCreatedAt;
        public string CompileOrigin => _compileOrigin;
        public string ReloadId => _reloadId;

        private TaskCompletionSource<bool> _compileTcs;

        // Task progress is read from its latest receipt. There is no second writable current-state enum.
        private bool _compileOperationActive => Phase == "queued" || Phase == "compiling" || Phase == "domain_reload";
        private object _compilerContext;
        private bool _compilerCallbackActive;
        private UStatusService _statusOwner;
        private string _unityCompileCycleId = "";
        public bool IsCompiling => UStatusService.IsCompiling(UStatusService.Current);
        public string Status => Phase == "completed" ? "finished" : Phase;
        public string Phase => LatestMilestone?.phase ?? "unknown";
        public long CompileStartedAt { get; private set; }
        public long CompileFinishedAt { get; private set; }
        public long LastProgressAt { get; private set; }
        public long LastCompileRequestedAt { get; private set; }
        public long LastCompileStartedAt { get; private set; }
        public long LastCompilerFinishedAt { get; private set; }
        public long LastCompileVerifiedAt { get; private set; }
        public long LastTerminalCompileAt { get; private set; }
        public int LastErrorCount => _lastErrors.Count;
        public int LastWarningCount => _lastWarningCount;
        public bool HasCompileErrors { get; private set; }
        public bool IsRequestCompileActive => _compileOperationActive && !string.IsNullOrEmpty(_lastRequestId);
        public bool Terminal => LatestMilestone?.terminal == true;
        public bool VerificationPending => Phase != "unknown" && !Terminal && string.IsNullOrEmpty(VerificationFailure);
        public bool ErrorsVerified => LatestMilestone?.errorsVerified == true && _compileEvidence?.persistenceVerified == true &&
            string.IsNullOrEmpty(VerificationFailure);
        internal string VerificationFailure { get; private set; } = "";
        public bool DomainReloadObserved { get; private set; }
        public string LastStartFailureCode { get; private set; } = string.Empty;

        private UPilotCompileService()
        {
            UStatusService.EnsureInitialized();
            _statusOwner = UStatusService.EditorOwner;
            Logger.Log("COMPILE", "CompileService 初始化");
            var projectPath = Path.GetFullPath(Path.GetDirectoryName(Application.dataPath) ?? Application.dataPath);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var processId = process.Id;
            var processCreatedAt = UPilotEditorProcess.GetCurrentProcessCreatedAt();
            ConfigureEvidenceIdentity(projectPath, processId, processCreatedAt,
                RestoreEditorProducerEpoch(projectPath, processId, processCreatedAt));
            // Always track compilation results so resource.editorState can report errors
            // even for compiles triggered outside of compile.request (e.g. AssetDatabase.Refresh).
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;

            EnableLocalVerificationObservation();
            EditorApplication.update += CaptureStartupObservation;
        }

        /// <summary>
        /// Restore compile errors from disk after domain reload.
        /// </summary>
        public void TryRestoreFromDisk()
        {
            lock (CompileEvidenceLock)
            {
                try
                {
                    if (!File.Exists(EvidencePath))
                    {
                        SetEvidenceUnavailable("compile_not_observed");
                        return;
                    }

                    var json = ReadEvidenceForReadback(EvidencePath);
                    var payload = ParsePersistedCompileRecord(json);

                    // A new Editor process starts without a compile task. Keep the old file
                    // as history, but never import its request, errors or verification into
                    // this process. Same-process reloads still use the normal restore path.
                    if (IsPreviousProcessRecord(payload))
                    {
                        SetEvidenceUnavailable("compile_not_observed");
                        Logger.Log("COMPILE", $"保留上一 Unity 进程的编译记录；当前无编译任务: path={EvidencePath}");
                        return;
                    }

                    _lastRequestId = payload.requestId ?? string.Empty;
                    _compileOperationId = payload.compileOperationId ?? string.Empty;
                    _writeBatchId = payload.writeBatchId ?? string.Empty;
                    _writeBatchCreatedAt = payload.writeBatchCreatedAt;
                    _compileOrigin = payload.compileOrigin ?? string.Empty;
                    _reloadId = payload.reloadId ?? string.Empty;
                    _unityCompileCycleId = payload.unityCompileCycleId ?? string.Empty;
                    DomainReloadObserved = payload.domainReloadObserved;
                    _lastWarningCount = payload.warningCount;
                    // JsonUtility uses false for a field absent from legacy payloads.
                    // Do not infer availability from an empty/missing list: it may mean
                    // that the historical compile only persisted its aggregate count.
                    _warningDetailsAvailable = payload.warningDetailsAvailable;
                    CompileStartedAt = payload.startedAt;
                    CompileFinishedAt = payload.finishedAt;
                    LastProgressAt = payload.lastProgressAt > 0
                        ? payload.lastProgressAt
                        : Math.Max(CompileStartedAt, CompileFinishedAt);
                    LastCompileRequestedAt = payload.lastCompileRequestedAt;
                    LastCompileStartedAt = payload.lastCompileStartedAt;
                    LastCompilerFinishedAt = payload.lastCompilerFinishedAt;
                    LastCompileVerifiedAt = payload.lastCompileVerifiedAt;
                    LastTerminalCompileAt = payload.lastTerminalCompileAt;
                    _lastErrors.Clear();
                    if (payload.errors != null)
                        _lastErrors.AddRange(payload.errors);
                    _lastWarnings.Clear();
                    if (_warningDetailsAvailable && payload.warnings != null)
                    {
                        var retained = Math.Min(payload.warnings.Count, MaxPersistedWarnings);
                        for (var index = 0; index < retained; index++)
                            _lastWarnings.Add(payload.warnings[index]);
                        _warningsTruncated = payload.warningsTruncated ||
                            payload.warnings.Count > retained || _lastWarningCount > retained;
                    }
                    else
                    {
                        // An unavailable legacy detail list is unknown, not truncated.
                        _warningsTruncated = false;
                    }
                    HasCompileErrors = _lastErrors.Count > 0;
                    ApplyRestoredEvidence(payload);
                    if (Phase == "unknown")
                        Logger.LogWarning("COMPILE", $"编译记录已读取，但当前证据不可用: reason={EvidenceUnavailableReason} path={EvidencePath} {EvidenceUnavailableMessage}");
                    else
                        Logger.Log("COMPILE", $"编译记录已恢复并通过校验: phase={Phase} errors={_lastErrors.Count} requestId={_lastRequestId}");
                }
                catch (Exception ex)
                {
                    SetEvidenceUnavailable("compile_evidence_read_failed");
                    Logger.ReportFailure("COMPILE", "恢复编译错误失败", ex);
                }

            }
        }

        /// <summary>
        /// Clear persistent compile errors on disk.
        /// </summary>
        public void ClearPersistentErrors()
        {
            lock (CompileEvidenceLock)
            {
                ++_evidenceFileWriteVersion;
                try
                {
                    if (File.Exists(EvidencePath))
                    {
                        File.Delete(EvidencePath);
                        Logger.Log("COMPILE", "已清除持久化编译错误");
                    }
                    _compileEvidence = null;
                    VerificationFailure = "";
                    EvidenceUnavailableReason = "compile_not_observed";
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("COMPILE", "清除持久化编译错误失败", ex);
                }

            }
            NotifyLocalState("evidence_cleared");
        }

        /// <summary>
        /// Tries to begin a new compilation. Must be called from the main thread.
        /// Returns false (EDITOR_BUSY) if a compile is already in progress.
        /// </summary>
        private static string GetFocusStateString()
        {
            try
            {
                var fw = EditorWindow.focusedWindow;
                if (fw != null)
                    return $"focused({fw.GetType().Name})";
                return "unfocused";
            }
            catch
            {
                return "unknown";
            }
        }

        public bool TryBeginCompile(
            string requestId,
            string writeBatchId = "",
            long writeBatchCreatedAt = 0,
            Func<bool> beforeRequest = null)
        {
            bool queuedPersisted;
            lock (CompileEvidenceLock)
            {
                LastStartFailureCode = string.Empty;
                if (UPilotPlayModeCompilePolicy.CurrentMode != "edit")
                {
                    LastStartFailureCode = "EditorInPlayMode";
                    return false;
                }
                if (_compileOperationActive || UStatusService.Snapshot.unityIsCompiling)
                {
                    LastStartFailureCode = "EditorBusy";
                    return false;
                }

                Logger.Log("COMPILE", $"开始编译: requestId={requestId} 焦点={GetFocusStateString()}");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _lastRequestId = requestId;
                _compileOperationId = Guid.NewGuid().ToString("N");
                _writeBatchId = writeBatchId ?? string.Empty;
                _writeBatchCreatedAt = Math.Max(0, writeBatchCreatedAt);
                _compileOrigin = "mcp";
                _reloadId = string.Empty;
                _unityCompileCycleId = "";
                VerificationFailure = "";
                DomainReloadObserved = false;
                EvidenceUnavailableReason = string.Empty;
                LastCompileRequestedAt = now;
                LastProgressAt = now;
                ResetCompileCompletionEvidence();
                _compileTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                // Replace prior evidence before notifying observers or requesting compilation.
                queuedPersisted = RecordMilestoneAndPersist("queued");
            }
            NotifyLocalState("queued");
            if (!queuedPersisted || (beforeRequest != null && !beforeRequest()))
            {
                lock (CompileEvidenceLock)
                {
                    LastTerminalCompileAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    LastProgressAt = LastTerminalCompileAt;
                    LastStartFailureCode = "StatePersistenceFailed";
                    RecordMilestoneAndPersist("terminal");
                    VerificationFailure = "queued_persistence_failed";
                    _compileTcs?.TrySetResult(false);
                }
                NotifyLocalState("terminal");
                Logger.LogError("COMPILE", $"编译未触发: queued 状态持久化失败 requestId={requestId}");
                return false;
            }
            using (ProfileCompileRefresh.Auto()) AssetDatabase.Refresh();
            using (ProfileCompileRequest.Auto()) CompilationPipeline.RequestScriptCompilation();
            return true;
        }

        /// <summary>
        /// Returns a Task that completes when the current compilation finishes.
        /// If no compile is running, returns an already-completed Task.
        /// </summary>
        public Task WaitForCompileAsync() =>
            _compileTcs?.Task ?? Task.CompletedTask;

        private void ResetCompileCompletionEvidence()
        {
            CompileStartedAt = 0;
            CompileFinishedAt = 0;
            LastCompileStartedAt = 0;
            LastCompilerFinishedAt = 0;
            LastCompileVerifiedAt = 0;
            LastTerminalCompileAt = 0;
            _lastErrors.Clear();
            _lastWarnings.Clear();
            _lastWarningCount = 0;
            _warningDetailsAvailable = true;
            _warningsTruncated = false;
            HasCompileErrors = false;
        }

        // Called when compilation starts (both auto and request-scoped)
        private void OnCompilationStarted(object context)
        {
            using var profile = ProfileCompileStarted.Auto();
            lock (CompileEvidenceLock)
            {
                if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
                _compilerContext = context; _compilerCallbackActive = true;
                if (!IsRequestCompileActive || string.IsNullOrEmpty(_compileOperationId))
                {
                    _lastRequestId = string.Empty;
                    _compileOperationId = Guid.NewGuid().ToString("N");
                    _writeBatchId = string.Empty;
                    _writeBatchCreatedAt = 0;
                    _compileOrigin = "unity_auto";
                    _reloadId = string.Empty;
                    LastCompileRequestedAt = 0;
                    DomainReloadObserved = false;
                }
                _unityCompileCycleId = _statusOwner?.Read().compileCycleId ?? "";
                VerificationFailure = "";
                ResetCompileCompletionEvidence();
                EvidenceUnavailableReason = string.Empty;
                CompileStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                LastCompileStartedAt = CompileStartedAt;
                LastProgressAt = CompileStartedAt;
                RecordMilestoneAndPersist("compiling");
                Logger.Log("COMPILE", "编译流水线开始");

            }
            NotifyLocalState("compiling");
        }

        // Called on main thread for each assembly as it finishes (both auto and request-scoped)
        private void OnAssemblyCompilationFinished(string assembly, CompilerMessage[] messages)
        {
            lock (CompileEvidenceLock)
            {
                if (!_compilerCallbackActive || UPilotDiagnosticModuleService.IsCompilationPath(assembly)) return;
                bool hadError = false;
                foreach (var msg in messages)
                {
                    if (msg.type == CompilerMessageType.Warning)
                    {
                        _lastWarningCount++;
                        if (_lastWarnings.Count < MaxPersistedWarnings)
                        {
                            _lastWarnings.Add(new CompileErrorItemPayload
                            {
                                assemblyName = assembly,
                                file = msg.file,
                                line = msg.line,
                                column = msg.column,
                                message = msg.message,
                                severity = "warning",
                            });
                        }
                        else _warningsTruncated = true;
                        continue;
                    }
                    if (msg.type != CompilerMessageType.Error) continue;

                    hadError = true;
                    _lastErrors.Add(new CompileErrorItemPayload
                    {
                        assemblyName = assembly,
                        file = msg.file,
                        line = msg.line,
                        column = msg.column,
                        message = msg.message,
                        severity = "error",
                    });
                }
                if (hadError)
                {
                    HasCompileErrors = true;
                }

            }
        }

        // Called on main thread when all assemblies are done (both auto and request-scoped)
        private void OnCompilationFinished(object context)
        {
            using var profile = ProfileCompileFinished.Auto();
            lock (CompileEvidenceLock)
            {
                if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
                if (!_compilerCallbackActive || !ReferenceEquals(context, _compilerContext)) return;
                _compilerCallbackActive = false; _compilerContext = null;
                CompileFinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                LastProgressAt = CompileFinishedAt;
                LastCompilerFinishedAt = CompileFinishedAt;
                var elapsed = CompileFinishedAt - CompileStartedAt;
                var focus = GetFocusStateString();
                Logger.Log("COMPILE", $"编译流水线完成: requestId={_lastRequestId} errors={_lastErrors.Count} warnings={_lastWarningCount} elapsed={elapsed}ms 焦点={focus}");

                RecordMilestoneAndPersist("compiler_finished");

                _compileTcs?.TrySetResult(true);

            }
            NotifyLocalState("compiler_finished");
        }

        public void MarkDomainReload()
        {
            lock (CompileEvidenceLock)
            {
                if (!MatchesEvidenceIdentity(_compileEvidence) || Phase == "domain_reload") return;
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var unity = _statusOwner?.Read() ?? UStatusService.Snapshot;
                if (Terminal || !VerificationPending || !unity.reloadPending ||
                    string.IsNullOrEmpty(_unityCompileCycleId) || unity.reloadCompileCycleId != _unityCompileCycleId) return;

                DomainReloadObserved = true;
                _reloadId = unity.reloadId;
                LastProgressAt = now;
                RecordMilestoneAndPersist("domain_reload");

            }
            NotifyLocalState("domain_reload");
        }

        public void MarkVerifyingAfterReload()
        {
            lock (CompileEvidenceLock)
            {
                if (!MatchesEvidenceIdentity(_compileEvidence) ||
                    !string.Equals(Phase, "domain_reload", StringComparison.OrdinalIgnoreCase))
                    return;
                var unity = _statusOwner?.Read() ?? UStatusService.Snapshot;
                if (unity.reloadPending || unity.reloadCompletedAt <= 0 ||
                    (!string.IsNullOrEmpty(_unityCompileCycleId) && unity.reloadCompileCycleId != _unityCompileCycleId)) return;

                DomainReloadObserved = true;
                LastProgressAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                RecordMilestoneAndPersist("verifying");

            }
            NotifyLocalState("verifying");
        }

        public bool CompleteVerification() => CompleteVerification(null, 0);

        private bool CompleteVerification(string expectedOperationId, long expectedRevision)
        {
            try { return CompleteVerificationCore(expectedOperationId, expectedRevision); }
            finally
            {
                if (!string.IsNullOrEmpty(VerificationFailure)) NotifyLocalState("verification_failed");
            }
        }

        private bool CompleteVerificationCore(string expectedOperationId, long expectedRevision)
        {
            lock (CompileEvidenceLock)
            {
                // A delayed local observation must never verify a newer compile or evidence revision.
                if (expectedOperationId != null && (expectedOperationId != _compileOperationId ||
                    expectedRevision != (_compileEvidence?.revision ?? 0))) return false;
                var source = expectedOperationId == null ? "requested" : "local_editor_update";
                if (!string.Equals(Phase, "verifying", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Phase, "domain_reload", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Phase, "compiler_finished", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (_compileOperationActive || (_statusOwner?.Read() ?? UStatusService.Snapshot).unityIsCompiling || !VerifyPersistedCompilerResult(source)) return false;
                if (_statusOwner != null && HasPendingUnityReload()) return false;

                // Build a candidate without publishing success in memory before its checked persistence.
                var candidate = BuildLastCompileErrorsPayload(includeWarnings: true);
                var verifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                candidate.status = _lastErrors.Count > 0 ? "failed" : "finished";
                candidate.phase = _lastErrors.Count > 0 ? "failed" : "completed";
                candidate.lastProgressAt = verifiedAt;
                candidate.lastCompileVerifiedAt = verifiedAt;
                candidate.lastTerminalCompileAt = verifiedAt;
                candidate.terminal = true;
                candidate.verificationPending = false;
                candidate.errorsVerified = true;
                var evidence = candidate.compileEvidence;
                var terminal = new CompileMilestonePayload
                {
                    stage = "terminal", phase = candidate.phase, revision = ++evidence.revision,
                    observedAt = verifiedAt, terminal = true, errorsVerified = true, errorCount = candidate.total,
                };
                var index = evidence.milestones.FindIndex(value => value.stage == "terminal");
                if (index < 0) evidence.milestones.Add(terminal); else evidence.milestones[index] = terminal;
                if (!PersistToDisk(candidate, source)) return false;

                LastProgressAt = verifiedAt; LastCompileVerifiedAt = verifiedAt; LastTerminalCompileAt = verifiedAt;
                VerificationFailure = "";
                EvidenceUnavailableReason = string.Empty;
                _compileEvidence = CloneEvidence(evidence);
            }
            NotifyLocalState("terminal");
            return true;
        }

        public CompileStatusPayload BuildStartedStatusPayload(string requestId) =>
            new CompileStatusPayload
            {
                requestId = requestId,
                status = "started",
                errorCount = 0,
                warningCount = 0,
                startedAt = CompileStartedAt,
                finishedAt = 0,
            };

        public CompileStatusPayload BuildFinishedStatusPayload(string requestId) =>
            new CompileStatusPayload
            {
                requestId = requestId,
                status = "finished",
                errorCount = _lastErrors.Count,
                warningCount = _lastWarningCount,
                startedAt = CompileStartedAt,
                finishedAt = CompileFinishedAt,
            };

        public CompileErrorsPayload BuildCompileErrorsPayload(string requestId, bool includeWarnings = false)
        {
            lock (CompileEvidenceLock) return new CompileErrorsPayload
            {
                requestId = requestId,
                unityCompileCycleId = _unityCompileCycleId,
                compileEvidence = BuildCompileEvidencePayload(),
                evidenceUnavailableReason = EvidenceUnavailableReason,
                startupObservation = CloneStartupObservation(),
                compileOperationId = _compileOperationId,
                writeBatchId = _writeBatchId,
                writeBatchCreatedAt = _writeBatchCreatedAt,
                compileOrigin = _compileOrigin,
                status = Status,
                phase = Phase,
                terminal = Terminal,
                verificationPending = VerificationPending,
                errorsVerified = ErrorsVerified,
                total = _lastErrors.Count,
                warningCount = _lastWarningCount,
                warningDetailsAvailable = _warningDetailsAvailable,
                warningsTruncated = _warningsTruncated,
                startedAt = CompileStartedAt,
                finishedAt = CompileFinishedAt,
                lastProgressAt = LastProgressAt,
                lastCompileRequestedAt = LastCompileRequestedAt,
                lastCompileStartedAt = LastCompileStartedAt,
                lastCompilerFinishedAt = LastCompilerFinishedAt,
                lastCompileVerifiedAt = LastCompileVerifiedAt,
                lastTerminalCompileAt = LastTerminalCompileAt,
                reloadId = _reloadId,
                domainReloadObserved = DomainReloadObserved,
                errors = new List<CompileErrorItemPayload>(_lastErrors),
                warnings = includeWarnings && _warningDetailsAvailable
                    ? new List<CompileErrorItemPayload>(_lastWarnings)
                    : null,
            };
        }

        public CompileErrorsPayload BuildLastCompileErrorsPayload(bool includeWarnings = false) =>
            BuildCompileErrorsPayload(_lastRequestId, includeWarnings);
    }
}
