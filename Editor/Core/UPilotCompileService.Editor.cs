// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotCompileService
    {
        private static readonly Lazy<UPilotCompileService> EditorInstance = new(() => new UPilotCompileService());
        private CompileStartupObservationPayload _startupObservation;
        // Local file mutation counter, never a compile or service lifecycle revision.
        private long _evidenceFileWriteVersion;
        internal Task<bool> StartupObservationPersistence { get; private set; }

        /// <summary>The Editor-owned collector. Its lifetime does not depend on a Bridge connection.</summary>
        public static UPilotCompileService Instance => EditorInstance.Value;
        internal string ProducerEpoch => _evidenceProducerEpoch;
        public string EvidenceUnavailableReason { get; private set; } = "compile_not_observed";
        public string EvidenceUnavailableMessage => EvidenceUnavailableReason switch
        {
            "" => string.Empty,
            "compile_not_observed" => "尚未记录当前 Unity 进程的完整编译结果，启动编译可能早于监听建立。",
            "producer_identity_mismatch" => "磁盘编译记录的来源与当前 Unity 进程不匹配，当前进程尚无有效编译记录。",
            "compile_evidence_read_failed" => "无法读取编译记录，请查看 Console 中的文件读取或解析错误。",
            "compile_evidence_invalid" => "编译记录缺少完整、匹配且经过持久化验证的编译证据。",
            _ => "当前编译结果尚未验证。",
        };

        [InitializeOnLoadMethod]
        private static void InitializeEditorOwner()
        {
            if (!UPilotEditorProcess.IsMainEditorProcess()) return;
            try { _ = Instance; }
            catch (Exception ex) { Logger.ReportFailure("COMPILE", "初始化 Unity 编译记录失败", ex); }
        }

        internal static string RestoreEditorProducerEpoch(string projectPath, int processId, long processCreatedAt)
        {
            var key = "CodingRiver.UPilot.CompileProducerEpoch|" + projectPath + "|" + processId + "|" + processCreatedAt;
            var epoch = SessionState.GetString(key, string.Empty);
            if (!string.IsNullOrEmpty(epoch)) return epoch;

            epoch = Guid.NewGuid().ToString("N");
            SessionState.SetString(key, epoch);
            return epoch;
        }

        private static bool SameProject(string recorded, string current) =>
            !string.IsNullOrWhiteSpace(recorded) && string.Equals(
                Path.GetFullPath(recorded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        private void CaptureStartupObservation()
        {
            EditorApplication.update -= CaptureStartupObservation;
            try
            {
                // These APIs read current flags, not assets or historical compiler messages.
                // A busy first observation is recorded as busy; it is never retried into a success.
                var unity = UStatusService.Snapshot;
                ObserveStartup(unity.unityIsCompiling, unity.isUpdating, unity.scriptCompilationFailed);
                StartupObservationPersistence = PersistStartupObservationAsync();
            }
            catch (Exception ex) { Logger.ReportFailure("COMPILE", "读取 Unity 启动编译状态失败", ex); }
        }

        internal void ObserveStartup(bool editorIsCompiling, bool editorIsUpdating, bool scriptCompilationFailed)
        {
            lock (CompileEvidenceLock)
            {
                if (_startupObservation != null) return;
                _startupObservation = new CompileStartupObservationPayload
                {
                    projectPath = _evidenceProjectPath,
                    processId = _evidenceProcessId,
                    processCreatedAt = _evidenceProcessCreatedAt,
                    producerEpoch = _evidenceProducerEpoch,
                    evidenceUnavailableReason = EvidenceUnavailableReason,
                    observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    isCompiling = editorIsCompiling,
                    isUpdating = editorIsUpdating,
                    scriptCompilationFailed = scriptCompilationFailed,
                };
            }
            // This diagnostic never creates a compile operation or changes verification/admission.
            // The Editor callback persists it separately without rewriting historical evidence.
            NotifyLocalState("startup_observed");
        }

        private CompileStartupObservationPayload CloneStartupObservation() => _startupObservation == null ? null :
            new CompileStartupObservationPayload
            {
                projectPath = _startupObservation.projectPath,
                processId = _startupObservation.processId,
                processCreatedAt = _startupObservation.processCreatedAt,
                producerEpoch = _startupObservation.producerEpoch,
                evidenceUnavailableReason = _startupObservation.evidenceUnavailableReason,
                observedAt = _startupObservation.observedAt,
                isCompiling = _startupObservation.isCompiling,
                isUpdating = _startupObservation.isUpdating,
                scriptCompilationFailed = _startupObservation.scriptCompilationFailed,
            };

        // Called on the Editor thread. Await keeps that thread free during file preparation and
        // readback; only the final atomic rename runs here with the other compile file writers.
        internal async Task<bool> PersistStartupObservationAsync(Func<Task> beforeCommit = null)
        {
            CompileStartupObservationPayload observation;
            long writeVersion;
            lock (CompileEvidenceLock)
            {
                observation = CloneStartupObservation();
                writeVersion = _evidenceFileWriteVersion;
            }
            if (observation == null) return false;
            var path = EvidencePath;
            var temporary = path + ".startup-" + Guid.NewGuid().ToString("N") + ".tmp";
            var editorThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            try
            {
                var preparedJson = await Task.Run(() =>
                {
                    // Reuse only the strict JSON codec. No user settings are read or changed.
                    var root = UPilotUserSettings.ReadDocument(path);
                    var existed = File.Exists(path);
                    foreach (var obj in root.DescendantsAndSelf().Where(node => (string)node.Attribute("type") == "object"))
                        if (obj.Elements().GroupBy(UPilotUserSettings.PropertyName).Any(group => group.Count() > 1))
                            throw new InvalidDataException("Compile record contains duplicate JSON properties.");
                    if (!existed)
                    {
                        UPilotUserSettings.SetProperty(root, "phase", StartupJsonValue("string", "unknown"));
                        UPilotUserSettings.SetProperty(root, "status", StartupJsonValue("string", "unknown"));
                        UPilotUserSettings.SetProperty(root, "terminal", StartupJsonValue("boolean", "false"));
                        UPilotUserSettings.SetProperty(root, "errorsVerified", StartupJsonValue("boolean", "false"));
                        UPilotUserSettings.SetProperty(root, "evidenceUnavailableReason", StartupJsonValue("string", observation.evidenceUnavailableReason));
                    }
                    var diagnostic = new XElement("item", new XAttribute("type", "object"));
                    UPilotUserSettings.SetProperty(diagnostic, "projectPath", StartupJsonValue("string", observation.projectPath));
                    UPilotUserSettings.SetProperty(diagnostic, "processId", UPilotUserSettings.Number(observation.processId));
                    UPilotUserSettings.SetProperty(diagnostic, "processCreatedAt", UPilotUserSettings.Number(observation.processCreatedAt));
                    UPilotUserSettings.SetProperty(diagnostic, "producerEpoch", StartupJsonValue("string", observation.producerEpoch));
                    UPilotUserSettings.SetProperty(diagnostic, "evidenceUnavailableReason", StartupJsonValue("string", observation.evidenceUnavailableReason));
                    UPilotUserSettings.SetProperty(diagnostic, "observedAt", UPilotUserSettings.Number(observation.observedAt));
                    UPilotUserSettings.SetProperty(diagnostic, "isCompiling", StartupJsonValue("boolean", observation.isCompiling ? "true" : "false"));
                    UPilotUserSettings.SetProperty(diagnostic, "isUpdating", StartupJsonValue("boolean", observation.isUpdating ? "true" : "false"));
                    UPilotUserSettings.SetProperty(diagnostic, "scriptCompilationFailed", StartupJsonValue("boolean", observation.scriptCompilationFailed ? "true" : "false"));
                    UPilotUserSettings.SetProperty(root, "startupObservation", diagnostic);
                    var json = UPilotUserSettings.SerializeDocument(root);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(temporary, json);
                    return json;
                });
                if (beforeCommit != null) await beforeCommit();
                if (System.Threading.Thread.CurrentThread.ManagedThreadId != editorThread)
                    throw new InvalidOperationException("Startup observation commit must return to its Editor thread.");
                lock (CompileEvidenceLock)
                {
                    // A newer milestone already includes the observation. Never replace its file
                    // with our older candidate, or undo an explicit ClearPersistentErrors call.
                    if (writeVersion != _evidenceFileWriteVersion) return false;
                    writeVersion = ++_evidenceFileWriteVersion;
                    UStatusSnapshotFile.Publish(temporary, path);
                }
                var readback = await Task.Run(() =>
                {
                    try { return (json: _evidenceReadback(path), error: (Exception)null); }
                    catch (Exception ex) { return (json: (string)null, error: ex); }
                });
                lock (CompileEvidenceLock)
                {
                    if (writeVersion != _evidenceFileWriteVersion) return false;
                }
                if (readback.error != null) throw new IOException("Startup observation readback failed.", readback.error);
                if (!string.Equals(readback.json, preparedJson, StringComparison.Ordinal))
                    throw new InvalidDataException("Startup observation readback differs from the saved record.");
                return true;
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMPILE", "保存启动编译观测失败; path=" + path, ex,
                    scope: "compile-startup|" + observation.producerEpoch, fingerprint: "startup_persist");
                return false;
            }
            finally
            {
                try { await Task.Run(() => { if (File.Exists(temporary)) File.Delete(temporary); }); }
                catch (Exception ex)
                {
                    Logger.ReportFailure("COMPILE", "清理启动编译观测临时文件失败; path=" + temporary, ex,
                        scope: "compile-startup|" + observation.producerEpoch, fingerprint: "startup_temporary_cleanup");
                }
            }
        }

        private static XElement StartupJsonValue(string type, string value) =>
            new XElement("item", new XAttribute("type", type), value ?? string.Empty);

        private void SetEvidenceUnavailable(string reason)
        {
            EvidenceUnavailableReason = reason;
            VerificationFailure = "";
            _compileEvidence = null;
        }
    }
}
