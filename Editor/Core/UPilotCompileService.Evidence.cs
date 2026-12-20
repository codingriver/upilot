// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class CompileMilestonePayload
    {
        public string stage, phase;
        public long revision, observedAt;
        public bool terminal, errorsVerified;
        public int errorCount;
    }

    [Serializable]
    public sealed class CompileEvidencePayload
    {
        public int version = 1;
        public string projectPath, producerEpoch, compileOperationId;
        public int processId;
        public long processCreatedAt, revision;
        public bool persistenceVerified;
        public List<CompileMilestonePayload> milestones = new();
    }

    /// <summary>A frozen observation of state already committed by the compile owner.</summary>
    public sealed class UPilotCompileCommittedObservation
    {
        public string Transition { get; }
        public string Phase { get; }
        public string Status { get; }
        public string CompileOperationId { get; }
        public string RequestId { get; }
        public string WriteBatchId { get; }
        public string ReloadId { get; }
        public string CompileOrigin { get; }
        public long ObservedAt { get; }
        public long StartedAt { get; }
        public long CompilerFinishedAt { get; }
        public long VerifiedAt { get; }
        public long EvidenceRevision { get; }
        public int ErrorCount { get; }
        public int WarningCount { get; }
        public bool Terminal { get; }
        public bool ErrorsVerified { get; }
        public bool VerificationPending { get; }
        public bool EvidencePersisted { get; }
        public string ProjectPath { get; }
        public int ProcessId { get; }
        public long ProcessCreatedAt { get; }
        public string ProducerEpoch { get; }
        public string EvidenceUnavailableReason { get; }
        public string EvidenceUnavailableMessage { get; }
        public string UnityCompileCycleId { get; }
        public string VerificationFailure { get; }

        internal UPilotCompileCommittedObservation(string transition, UPilotCompileService owner,
            CompileEvidencePayload evidence)
        {
            Transition = transition ?? string.Empty;
            Phase = owner.Phase;
            Status = owner.Status;
            CompileOperationId = owner.CompileOperationId;
            RequestId = owner.LastRequestId;
            WriteBatchId = owner.WriteBatchId;
            ReloadId = owner.ReloadId;
            CompileOrigin = owner.CompileOrigin;
            ObservedAt = owner.LastProgressAt;
            StartedAt = owner.LastCompileStartedAt;
            CompilerFinishedAt = owner.LastCompilerFinishedAt;
            VerifiedAt = owner.LastCompileVerifiedAt;
            EvidenceRevision = evidence?.revision ?? 0;
            ErrorCount = owner.LastErrorCount;
            WarningCount = owner.LastWarningCount;
            Terminal = owner.Terminal;
            ErrorsVerified = owner.ErrorsVerified;
            VerificationPending = owner.VerificationPending;
            EvidencePersisted = evidence?.persistenceVerified ?? false;
            ProjectPath = owner.EvidenceProjectPath;
            ProcessId = owner.EvidenceProcessId;
            ProcessCreatedAt = owner.EvidenceProcessCreatedAt;
            ProducerEpoch = owner.ProducerEpoch;
            EvidenceUnavailableReason = owner.EvidenceUnavailableReason;
            EvidenceUnavailableMessage = owner.EvidenceUnavailableMessage;
            UnityCompileCycleId = owner.UnityCompileCycleId;
            VerificationFailure = owner.VerificationFailure;
        }
    }

    public sealed partial class UPilotCompileService
    {
        private string _evidencePath;
        private readonly Func<string, string> _evidenceReadback = ReadEvidenceForReadback;
        private bool _localVerificationObservationEnabled, _localVerificationUpdateScheduled;
        private string _localVerificationAttemptOperationId;
        private long _localVerificationAttemptRevision;
        private string _evidenceProjectPath, _evidenceProducerEpoch;
        private int _evidenceProcessId;
        private long _evidenceProcessCreatedAt;
        private bool _evidenceIdentityConfigured;
        private CompileEvidencePayload _compileEvidence;
        private object _compileEvidenceLock;
        private object CompileEvidenceLock => System.Threading.LazyInitializer.EnsureInitialized(ref _compileEvidenceLock);
        private string EvidencePath => _evidencePath ?? CompileErrorsPath;
        internal string EvidenceProjectPath => _evidenceProjectPath;
        internal int EvidenceProcessId => _evidenceProcessId;
        internal long EvidenceProcessCreatedAt => _evidenceProcessCreatedAt;
        internal string UnityCompileCycleId => _unityCompileCycleId;
        private CompileMilestonePayload LatestMilestone
        {
            get
            {
                lock (CompileEvidenceLock)
                    return _compileEvidence?.milestones?.Find(value => value.revision == _compileEvidence.revision);
            }
        }

        // This observation belongs to the Editor process, not to a network connection.
        internal event Action<string> LocalStateChanged;

        /// <summary>
        /// Read-only process observations. Subscribing never creates a compile service,
        /// requests a compile, verifies evidence, or changes connection admission.
        /// </summary>
        public static event Action<UPilotCompileCommittedObservation> CommittedStateObserved;

        /// <summary>Copies committed fields without IO, verification or event publication.</summary>
        public UPilotCompileCommittedObservation ReadCommittedObservation()
        {
            lock (CompileEvidenceLock)
                return new UPilotCompileCommittedObservation(string.Empty, this, _compileEvidence);
        }

        // Isolated persistence seam: no live Unity subscriptions or compiler invocation.
        internal UPilotCompileService(string evidencePath, string projectPath, int processId,
            long processCreatedAt, string producerEpoch, Func<string, string> evidenceReadback = null, UStatusService statusOwner = null)
        {
            _evidenceReadback = evidenceReadback ?? ReadEvidenceForReadback;
            _evidencePath = evidencePath ?? throw new ArgumentNullException(nameof(evidencePath));
            _statusOwner = statusOwner;
            ConfigureEvidenceIdentity(projectPath, processId, processCreatedAt, producerEpoch);
        }

        internal void ConfigureEvidenceIdentity(string projectPath, int processId,
            long processCreatedAt, string producerEpoch)
        {
            lock (CompileEvidenceLock)
            {
                if (string.IsNullOrWhiteSpace(projectPath) || processId <= 0 || processCreatedAt <= 0 ||
                    string.IsNullOrWhiteSpace(producerEpoch))
                    throw new ArgumentException("Compile evidence requires an exact project, process and producer identity.");
                var normalizedPath = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (_evidenceIdentityConfigured)
                {
                    if (_evidenceProcessId != processId || _evidenceProcessCreatedAt != processCreatedAt ||
                        _evidenceProducerEpoch != producerEpoch ||
                        !string.Equals(_evidenceProjectPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("An initialized compile owner cannot change its evidence identity.");
                    return;
                }
                _evidenceProjectPath = normalizedPath;
                _evidenceProcessId = processId;
                _evidenceProcessCreatedAt = processCreatedAt;
                _evidenceProducerEpoch = producerEpoch;
                _evidenceIdentityConfigured = true;
                TryRestoreFromDisk();
            }
            MarkVerifyingAfterReload();
            NotifyLocalState("evidence_restored");
            RefreshLocalVerificationObservation();
        }

        // Only the production instance opts in automatically. Tests can bind their own owner explicitly.
        internal void EnableLocalVerificationObservation()
        {
            if (_localVerificationObservationEnabled) return;
            _localVerificationObservationEnabled = true;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeLocalVerificationReload;
            UStatusService.Changed += OnUnityStatusObserved;
            EditorApplication.quitting += DisableLocalVerificationObservation;
            RefreshLocalVerificationObservation();
        }

        internal void DisableLocalVerificationObservation()
        {
            _localVerificationObservationEnabled = false;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeLocalVerificationReload;
            UStatusService.Changed -= OnUnityStatusObserved;
            EditorApplication.quitting -= DisableLocalVerificationObservation;
            RefreshLocalVerificationObservation();
        }

        private void OnUnityStatusObserved(UStatusSnapshot observation)
        {
            if (!observation.reloadPending && observation.reloadCompletedAt > 0) MarkVerifyingAfterReload();
        }

        private void OnBeforeLocalVerificationReload()
        {
            ++_evidenceFileWriteVersion;
            try { MarkDomainReload(); }
            finally { DisableLocalVerificationObservation(); }
        }

        // Called under CompileEvidenceLock; no disk access or elapsed-frame inference here.
        private bool NeedsLocalVerification() =>
            _evidenceIdentityConfigured && _compileEvidence != null && VerificationPending && !Terminal &&
            (Phase == "verifying" || (Phase == "compiler_finished" && (_lastErrors.Count > 0 || !HasPendingUnityReload()))) &&
            (_localVerificationAttemptOperationId != _compileOperationId ||
             _localVerificationAttemptRevision != _compileEvidence.revision);

        private bool HasPendingUnityReload()
        {
            var unity = _statusOwner?.Read() ?? UStatusService.Snapshot;
            return !string.IsNullOrEmpty(_unityCompileCycleId) && unity.compileCycleId == _unityCompileCycleId &&
                (unity.compileReloadPending || unity.reloadPending);
        }

        private void RefreshLocalVerificationObservation()
        {
            lock (CompileEvidenceLock)
            {
                var schedule = _localVerificationObservationEnabled && NeedsLocalVerification();
                if (schedule == _localVerificationUpdateScheduled) return;
                if (schedule) EditorApplication.update += OnLocalVerificationUpdate;
                else EditorApplication.update -= OnLocalVerificationUpdate;
                _localVerificationUpdateScheduled = schedule;
            }
        }

        private void OnLocalVerificationUpdate()
        {
            var unity = UStatusService.Snapshot;
            TryAdvanceLocalVerification(unity.unityIsCompiling, unity.isUpdating);
        }

        internal bool TryAdvanceLocalVerification(bool editorIsCompiling, bool editorIsUpdating)
        {
            // Busy observations neither touch the evidence file nor consume this revision's attempt.
            if (editorIsCompiling || editorIsUpdating) return false;
            string operationId;
            long revision;
            lock (CompileEvidenceLock)
            {
                if (!NeedsLocalVerification()) return false;
                operationId = _compileOperationId;
                revision = _compileEvidence.revision;
                _localVerificationAttemptOperationId = operationId;
                _localVerificationAttemptRevision = revision;
            }
            RefreshLocalVerificationObservation();
            try
            {
                // Keep the shared transaction's notifications outside its evidence lock.
                return CompleteVerification(operationId, revision);
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMPILE", "Local compile verification failed; source=local_editor_update" +
                    " compileOperationId=" + operationId, ex,
                    scope: "compile-evidence|" + operationId, fingerprint: "local_verification");
                return false;
            }
            finally { RefreshLocalVerificationObservation(); }
        }

        public CompileEvidencePayload BuildCompileEvidencePayload()
        {
            lock (CompileEvidenceLock) return CloneEvidence(_compileEvidence);
        }

        private static CompileEvidencePayload CloneEvidence(CompileEvidencePayload source) =>
            source == null ? null : JsonUtility.FromJson<CompileEvidencePayload>(JsonUtility.ToJson(source));

        private bool MatchesEvidenceIdentity(CompileEvidencePayload evidence) =>
            _evidenceIdentityConfigured && evidence != null && evidence.version == 1 &&
            evidence.processId == _evidenceProcessId && evidence.processCreatedAt == _evidenceProcessCreatedAt &&
            string.Equals(evidence.projectPath, _evidenceProjectPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(evidence.producerEpoch, _evidenceProducerEpoch, StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(_compileOperationId) && evidence.compileOperationId == _compileOperationId;

        private static bool IsMilestoneStage(string stage) => stage == "queued" || stage == "compiling" ||
            stage == "compiler_finished" || stage == "domain_reload" || stage == "verifying" || stage == "terminal";

        private static CompileMilestonePayload Milestone(CompileEvidencePayload evidence, string stage) =>
            evidence?.milestones?.Find(value => value != null && value.stage == stage);

        private static bool HasValidMilestones(CompileEvidencePayload evidence)
        {
            if (evidence == null || evidence.revision <= 0 || evidence.milestones == null ||
                evidence.milestones.Count == 0 || evidence.milestones.Count > 6) return false;
            var stages = new HashSet<string>(StringComparer.Ordinal);
            var revisions = new HashSet<long>();
            long latestRevision = 0;
            foreach (var item in evidence.milestones)
            {
                if (item == null || !IsMilestoneStage(item.stage) || !stages.Add(item.stage) ||
                    item.revision <= 0 || item.revision > evidence.revision || !revisions.Add(item.revision) ||
                    item.observedAt <= 0 || item.errorCount < 0) return false;
                if (item.stage == "terminal")
                {
                    if (!item.terminal || (item.phase != "completed" && item.phase != "failed")) return false;
                }
                else if (item.phase != item.stage || item.terminal || item.errorsVerified) return false;
                latestRevision = Math.Max(latestRevision, item.revision);
            }
            if (latestRevision != evidence.revision) return false;
            return true;
        }

        private bool RecordMilestoneAndPersist(string stage)
        {
            if (!_evidenceIdentityConfigured || string.IsNullOrEmpty(_compileOperationId))
            {
                Logger.ReportFailure("COMPILE", "Compile evidence identity is unavailable; phase=" + Phase,
                    scope: "compile-evidence|" + _compileOperationId, fingerprint: "identity_missing");
                return false;
            }
            if (!MatchesEvidenceIdentity(_compileEvidence))
                _compileEvidence = new CompileEvidencePayload
                {
                    projectPath = _evidenceProjectPath, processId = _evidenceProcessId,
                    processCreatedAt = _evidenceProcessCreatedAt, producerEpoch = _evidenceProducerEpoch,
                    compileOperationId = _compileOperationId,
                };
            var record = new CompileMilestonePayload
            {
                stage = stage, phase = stage == "terminal" ? "failed" : stage, revision = ++_compileEvidence.revision,
                observedAt = LastProgressAt, terminal = stage == "terminal", errorsVerified = false,
                errorCount = _lastErrors.Count,
            };
            var index = _compileEvidence.milestones.FindIndex(value => value.stage == stage);
            if (index < 0) _compileEvidence.milestones.Add(record);
            else _compileEvidence.milestones[index] = record;
            _compileEvidence.persistenceVerified = false;
            return PersistToDisk();
        }

        private void NotifyLocalState(string stage)
        {
            UPilotCompileCommittedObservation observation;
            lock (CompileEvidenceLock)
            {
                var transition = stage == "queued" ? "compile_queued" : stage == "compiling" ? "compile_started" :
                    stage == "domain_reload" ? "domain_reload_starting" : stage == "verifying" ? "domain_reload_recovered" :
                    stage == "terminal" ? (ErrorsVerified && Phase == "completed" ? "compile_completed" : "compile_failed") : stage;
                // Freeze before notifying existing observers: a callback may re-enter the owner.
                observation = new UPilotCompileCommittedObservation(transition, this, _compileEvidence);
            }
            RefreshLocalVerificationObservation();
            try { LocalStateChanged?.Invoke(observation.Transition); }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMPILE", "Local compile state observation failed; phase=" + Phase, ex,
                    scope: "compile-evidence|" + _compileOperationId, fingerprint: "local_observer");
            }
            var observers = CommittedStateObserved;
            if (observers == null) return;
            foreach (Action<UPilotCompileCommittedObservation> observer in observers.GetInvocationList())
            {
                try { observer(observation); }
                catch (Exception ex)
                {
                    Logger.ReportFailure("COMPILE", "Committed compile observation failed; phase=" + observation.Phase, ex,
                        scope: "compile-evidence|" + observation.CompileOperationId, fingerprint: "committed_observer");
                }
            }
        }

        private bool PersistToDisk(CompileErrorsPayload candidate = null, string source = "milestone")
        {
            using var profile = ProfileCompilePersist.Auto();
            ++_evidenceFileWriteVersion;
            string temporary = null;
            try
            {
                var payload = candidate ?? BuildLastCompileErrorsPayload(includeWarnings: true);
                if (!MatchesEvidenceIdentity(payload.compileEvidence) || !HasValidMilestones(payload.compileEvidence))
                    throw new InvalidDataException("Compile evidence identity or milestones are missing.");
                payload.compileEvidence.persistenceVerified = true;
                var json = JsonUtility.ToJson(payload, true);
                var directory = Path.GetDirectoryName(EvidencePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                temporary = EvidencePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, json);
                UStatusSnapshotFile.Publish(temporary, EvidencePath);
                if (!string.Equals(_evidenceReadback(EvidencePath), json, StringComparison.Ordinal))
                    throw new InvalidDataException("Compile evidence readback differs from the saved record.");
                var readback = JsonUtility.FromJson<CompileErrorsPayload>(json);
                if (!MatchesEvidenceIdentity(readback?.compileEvidence) ||
                    readback.compileEvidence.revision != payload.compileEvidence.revision)
                    throw new InvalidDataException("Compile evidence readback identity or revision differs.");
                _compileEvidence.persistenceVerified = true;
                return true;
            }
            catch (Exception ex)
            {
                if (_compileEvidence != null) _compileEvidence.persistenceVerified = false;
                VerificationFailure = "compile_evidence_persist_failed";
                Logger.ReportFailure("COMPILE", "Persist/readback compile evidence failed; path=" + EvidencePath +
                    " compileOperationId=" + _compileOperationId + " phase=" + Phase + " source=" + source, ex,
                    scope: "compile-evidence|" + _compileOperationId, fingerprint: "persist");
                return false;
            }
            finally
            {
                if (temporary != null && File.Exists(temporary))
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex)
                    {
                        Logger.ReportFailure("COMPILE", "Compile evidence temporary-file cleanup failed; path=" + temporary, ex,
                            scope: "compile-evidence|" + _compileOperationId, fingerprint: "temporary_cleanup");
                    }
                }
            }
        }

        private static string ReadEvidenceForReadback(string path)
        {
            // Startup readback runs off-thread while a newer milestone may atomically replace it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private static CompileErrorsPayload ParsePersistedCompileRecord(string json)
        {
            var payload = JsonUtility.FromJson<CompileErrorsPayload>(json);
            if (payload == null) throw new InvalidDataException("Compile evidence payload is empty.");
            // Unity fills absent inline DTOs, lists and their field initializers even during
            // FromJsonOverwrite. Inspect actual JSON fields before trusting those defaults.
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var root = XElement.Load(reader);
            var evidence = UPilotUserSettings.FindProperty(root, "compileEvidence");
            if ((string)evidence?.Attribute("type") != "object") payload.compileEvidence = null;
            else if (payload.compileEvidence != null)
            {
                var version = UPilotUserSettings.FindProperty(evidence, "version");
                if ((string)version?.Attribute("type") != "number" || version.Value != "1")
                    payload.compileEvidence.version = 0;
            }
            if ((string)UPilotUserSettings.FindProperty(root, "errors")?.Attribute("type") != "array")
                payload.errors = null;
            return payload;
        }

        private static bool ErrorsMatch(List<CompileErrorItemPayload> left, List<CompileErrorItemPayload> right)
        {
            if (left == null || right == null || left.Count != right.Count) return false;
            for (var index = 0; index < left.Count; index++)
            {
                var a = left[index]; var b = right[index];
                if (a == null || b == null || a.assemblyName != b.assemblyName || a.file != b.file ||
                    a.line != b.line || a.column != b.column || a.message != b.message || a.severity != b.severity) return false;
            }
            return true;
        }

        private bool HasMatchedCompilerResult(CompileErrorsPayload payload)
        {
            var evidence = payload?.compileEvidence;
            var started = Milestone(evidence, "compiling");
            var finished = Milestone(evidence, "compiler_finished");
            return MatchesEvidenceIdentity(evidence) && HasValidMilestones(evidence) && evidence.persistenceVerified &&
                evidence.compileOperationId == payload.compileOperationId &&
                started != null && finished != null && payload.startedAt > 0 && payload.lastCompileStartedAt == payload.startedAt &&
                started.observedAt == payload.startedAt && payload.lastCompilerFinishedAt >= payload.startedAt &&
                payload.lastCompilerFinishedAt > 0 && payload.finishedAt == payload.lastCompilerFinishedAt &&
                finished.observedAt == payload.lastCompilerFinishedAt && payload.errors != null &&
                payload.total == payload.errors.Count && finished.errorCount == payload.total;
        }

        private bool VerifyPersistedCompilerResult(string source)
        {
            using var profile = ProfileCompileVerify.Auto();
            try
            {
                if (!File.Exists(EvidencePath)) throw new FileNotFoundException("Compiler result evidence is missing.", EvidencePath);
                var persisted = ParsePersistedCompileRecord(ReadEvidenceForReadback(EvidencePath));
                if (!HasMatchedCompilerResult(persisted) || _compileEvidence == null ||
                    !_compileEvidence.persistenceVerified ||
                    JsonUtility.ToJson(persisted.compileEvidence) != JsonUtility.ToJson(_compileEvidence) ||
                    persisted.phase != Phase || persisted.terminal != Terminal ||
                    persisted.errorsVerified != ErrorsVerified || persisted.verificationPending != VerificationPending ||
                    persisted.requestId != _lastRequestId || persisted.writeBatchId != _writeBatchId ||
                    persisted.writeBatchCreatedAt != _writeBatchCreatedAt || persisted.lastCompilerFinishedAt != LastCompilerFinishedAt ||
                    persisted.finishedAt != CompileFinishedAt || !ErrorsMatch(persisted.errors, _lastErrors))
                    throw new InvalidDataException("Compiler result evidence does not match the current compile identity, finish or errors.");
                return true;
            }
            catch (Exception ex)
            {
                VerificationFailure = "compile_evidence_verification_failed";
                Logger.ReportFailure("COMPILE", "Compile verification refused; compileOperationId=" + _compileOperationId + " source=" + source, ex,
                    scope: "compile-evidence|" + _compileOperationId, fingerprint: "verification");
                return false;
            }
        }

        private bool IsPreviousProcessRecord(CompileErrorsPayload payload)
        {
            var evidence = payload.compileEvidence;
            // Missing/invalid identity is a diagnostic, not proof of an ordinary restart.
            return evidence != null && evidence.version == 1 && evidence.processId > 0 &&
                evidence.processCreatedAt > 0 && !string.IsNullOrWhiteSpace(evidence.producerEpoch) &&
                !string.IsNullOrEmpty(payload.compileOperationId) &&
                evidence.compileOperationId == payload.compileOperationId &&
                SameProject(evidence.projectPath, _evidenceProjectPath) &&
                (evidence.processId != _evidenceProcessId || evidence.processCreatedAt != _evidenceProcessCreatedAt) &&
                evidence.persistenceVerified && HasValidMilestones(evidence) &&
                payload.errors != null && payload.total == payload.errors.Count;
        }

        private void ApplyRestoredEvidence(CompileErrorsPayload payload)
        {
            _compileEvidence = CloneEvidence(payload.compileEvidence);
            if (_compileEvidence == null && payload.phase == "unknown" &&
                !payload.terminal && !payload.errorsVerified && string.IsNullOrEmpty(payload.compileOperationId) &&
                payload.startupObservation?.observedAt > 0)
            {
                // A diagnostic-only startup file still contains no observed compiler result.
                SetEvidenceUnavailable("compile_not_observed");
                return;
            }
            var identityMatched = MatchesEvidenceIdentity(_compileEvidence);
            var matched = identityMatched && HasValidMilestones(_compileEvidence) &&
                _compileEvidence.persistenceVerified;
            var latest = matched ? _compileEvidence.milestones.Find(value => value.revision == _compileEvidence.revision) : null;
            matched = matched && latest != null && latest.phase == payload.phase &&
                latest.terminal == payload.terminal && latest.errorsVerified == payload.errorsVerified &&
                latest.errorCount == payload.total && payload.total == _lastErrors.Count &&
                latest.observedAt == payload.lastProgressAt;
            var terminal = Milestone(_compileEvidence, "terminal");
            var verified = matched && payload.errorsVerified && HasMatchedCompilerResult(payload) &&
                terminal != null && terminal.errorsVerified && terminal.terminal &&
                terminal.phase == payload.phase && terminal.errorCount == payload.total &&
                terminal.revision == _compileEvidence.revision &&
                ((payload.total == 0 && payload.phase == "completed") || (payload.total > 0 && payload.phase == "failed")) &&
                terminal.observedAt == payload.lastCompileVerifiedAt && payload.lastCompileVerifiedAt >= payload.lastCompilerFinishedAt;
            if (!matched || (payload.errorsVerified && !verified) ||
                (payload.phase == "completed" && !verified))
            {
                // Keep diagnostics without claiming that a prior process compiled this session's code.
                var producerMismatch = _compileEvidence != null &&
                    (_compileEvidence.processId != _evidenceProcessId ||
                     _compileEvidence.processCreatedAt != _evidenceProcessCreatedAt ||
                     !string.Equals(_compileEvidence.projectPath, _evidenceProjectPath, StringComparison.OrdinalIgnoreCase) ||
                     _compileEvidence.producerEpoch != _evidenceProducerEpoch);
                SetEvidenceUnavailable(producerMismatch
                    ? "producer_identity_mismatch" : "compile_evidence_invalid");
            }
            else EvidenceUnavailableReason = string.Empty;
        }
    }
}
