using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private bool _suiteHistoryIsStep;
        private FlowStepRun _stepHistory;
        private Func<FlowStepRun> _stepHistoryRead;

        // Same physical history slot and fixed budget as Suite queries; no execution is adopted.
        private FlowStepRun ReadLifetimeStepHistory(string id, string operationId)
        {
            RequireOwnerThread();
            if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("STEP_ID_INVALID");
            ObserveSuiteHistory();
            if (_suiteHistoryIsStep && _suiteHistory?.suiteRunId == id && _suiteHistory.operationId == operationId)
                return _stepHistory == null ? null : _host.CloneRun(_stepHistory);
            if (_suiteHistoryTask != null) throw new InvalidOperationException("SUITE_HISTORY_READ_BUSY");
            var inputs = CaptureLifetimeStorageInputs(includeHistoryFences: true);
            _suiteHistoryIsStep = true;
            _suiteHistory = new FlowStepSuiteRun { suiteRunId = id, operationId = operationId, stage = "LoadingHistory", storageWorkPending = true };
            _stepHistory = new FlowStepRun { runId = id, operationId = operationId, stage = "LoadingHistory", status = "Unknown", recoveryRequired = true };
            _suiteHistoryDeadline = checked(_clock() + ReadTimeouts.historyReadMs); _suiteHistoryCompletedAt = 0;
            long deadline = _suiteHistoryDeadline; var clock = _clock;
            FlowStepRun result = null;
            _stepHistoryRead = () => result;
            _suiteHistoryFixtureSnapshot = null; _suiteHistoryFixtureRead = null;
            Func<FlowStepSuiteRun> read = () => {
                try
                {
                    void Guard() { if (clock() >= deadline) throw new TimeoutException("The original historical read observation deadline expired."); }
                    foreach (var root in DiscoverLifetimeHistoryRoots(inputs, Guard))
                    {
                        Guard();
                        string archiveRoot = root.Path + ".suite.history";
                        if (!HistoryDirectoryExistsSafely(archiveRoot, Guard)) continue;
                        int count = 0;
                        foreach (string directory in Directory.EnumerateDirectories(archiveRoot, "*", SearchOption.TopDirectoryOnly))
                        {
                            Guard();
                            if (++count > 1024) throw new InvalidDataException("FLOW_STORAGE_HISTORY_SUITE_LIMIT");
                            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || !HistoryDirectoryExistsSafely(directory, Guard)) continue;
                            var bytes = new FlowCheckpointFileStore(Path.Combine(directory, id + ".json")).Read(Guard);
                            if (!bytes.Exists) continue;
                            var archived = bytes.Decode(_evidenceProjectRoot, Guard);
                            var validation = bytes.IsJournal ? null : FlowV2CheckpointValidator.ValidateSuite(archived);
                            if (validation != null && !validation.StructurallyValid) throw new InvalidDataException("FLOW_STORAGE_HISTORY_INVALID", validation.Exception);
                            var found = archived.activeChild?.header;
                            if (found == null || found.runId != id || found.operationId != operationId
                                || archived.suite.operationId != operationId || archived.suite.suiteRunId != Path.GetFileName(directory))
                                throw new InvalidDataException("FLOW_STORAGE_HISTORY_CHILD_IDENTITY_MISMATCH");
                            RequireHistoricalNamespace(root, found.serviceLifecycleId, found.editorIdentity);
                            if (result != null) throw new InvalidDataException("FLOW_STORAGE_HISTORY_AMBIGUOUS");
                            result = found;
                        }
                    }
                    return new FlowStepSuiteRun { suiteRunId = id, operationId = operationId, stage = "Completed", terminal = true };
                }
                finally { System.Threading.Interlocked.Exchange(ref _suiteHistoryCompletedAt, clock()); }
            };
            _suiteHistoryTask = SuiteHistoryDispatch == null ? System.Threading.Tasks.Task.Run(read) : SuiteHistoryDispatch(read);
            return _host.CloneRun(_stepHistory);
        }
        private FlowStepSuiteRun ReadLifetimeSuiteHistory(string id, string operationId, LifetimeStorageInputs inputs,
            Action guard, out FlowFixtureSnapshot fixtures)
        {
            fixtures = null;
            FlowStepSuiteRun result = null;
            foreach (var root in DiscoverLifetimeHistoryRoots(inputs, guard))
            {
                guard();
                var archive = new FlowCheckpointFileStore(Path.Combine(root.Path + ".suite.history", id + ".json")).Read(guard);
                FlowFixtureSnapshot rootFixtures = null;
                FlowStepSuiteRun found = archive.Exists ? DecodeLifetimeSuiteHistory(archive, id, operationId, false, guard, out rootFixtures) : null;
                var v2 = root.V2Fence;
                bool fenceMatches = v2?.suiteRunId == id && v2.operationId == operationId;
                // Exact original parent is useful even when no terminal archive was produced.
                var parent = new FlowCheckpointFileStore(root.Path + ".suite").Read(guard);
                var parentRun = parent.Exists ? DecodeLifetimeSuiteHistory(parent, id, operationId, true, guard, out var parentFixtures) : null;
                if (found == null && parentRun != null)
                {
                    found = parentRun;
                    // Re-project from the original parent only; no index stores fixture/result facts.
                    if (parentRun.version == 2) rootFixtures = ProjectFixtureSnapshot(parent.Decode(_evidenceProjectRoot, guard));
                }
                if (fenceMatches)
                {
                    bool unverified = v2.storagePending || v2.storageFailed || !v2.prepareDispatched || !v2.writePermitted || !v2.writeDispatched
                            || string.IsNullOrEmpty(v2.terminationReceiptId) || string.IsNullOrEmpty(v2.workerIdentity)
                            || parentRun == null || (parent.IsJournal
                                ? parentRun.storageCommitId != v2.commitId
                                : parent.ByteCount != v2.preparedByteCount || parent.Sha256 != v2.preparedSha256);
                    if (unverified)
                    {
                        rootFixtures = null;
                        found = new FlowStepSuiteRun {
                            version = 2, suiteRunId = id, operationId = operationId,
                            serviceLifecycleId = v2.serviceLifecycleId,
                            editorIdentity = v2.editorIdentity,
                            deadlineUtcMs = v2.deadlineUtcMs,
                            storageCommitId = v2.commitId, planHash = v2?.planHash ?? "",
                            detail = v2.detail,
                            stage = "AcceptanceUnverified", status = "AcceptanceUnverified", terminal = false,
                            storageWorkPending = v2.storagePending,
                            errorCode = "FLOW_STORAGE_HISTORICAL_RECEIPT_UNVERIFIED", persistenceOutcome = "Unverified", reportOutcome = "Unverified"
                        };
                    }
                }
                if (found == null) continue;
                RequireHistoricalNamespace(root, found.serviceLifecycleId, found.editorIdentity);
                if (result != null) throw new InvalidDataException("FLOW_STORAGE_HISTORY_AMBIGUOUS");
                result = found; fixtures = rootFixtures;
            }
            guard();
            return result ?? throw new FileNotFoundException("SUITE_HISTORY_NOT_FOUND");
        }
        private void RequireHistoricalNamespace(LifetimeStorageRoot root, string service, string editor)
        {
            if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(editor)
                || _lifetimeStorageEnabled && !MatchesLifetimeNamespace(root.Path, service, root.Basis))
                throw new InvalidDataException("FLOW_STORAGE_HISTORY_NAMESPACE_IDENTITY_MISMATCH");
        }
        // Editor-process restart loses SessionState. Discover physical history paths in this
        // same worker only; a discovered directory is never an input to execution recovery.
        private LifetimeStorageRoot[] DiscoverLifetimeHistoryRoots(LifetimeStorageInputs inputs, Action guard)
        {
            if (inputs == null) return new[] { new LifetimeStorageRoot { Path = _suiteStoragePath.Substring(0, _suiteStoragePath.Length - 6), RawFence = "" } };
            var roots = new List<LifetimeStorageRoot>(inputs.Roots);
            foreach (string basis in new[] { _lifetimeStoreBasePath, _preferredLifetimeStoreBasePath, _legacyLifetimeStoreBasePath }
                .Where(value => value != null).Distinct(StringComparer.Ordinal))
            {
                string parent = LifetimeDirectory(basis);
                if (!HistoryDirectoryExistsSafely(parent, guard)) continue;
                string file = Path.GetFileName(basis);
                foreach (string directory in Directory.EnumerateDirectories(parent, "*", SearchOption.TopDirectoryOnly))
                {
                    guard();
                    string name = Path.GetFileName(directory);
                    if (name.Length != 64 || name.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) continue;
                    if (!HistoryDirectoryExistsSafely(directory, guard)) continue;
                    AddRoot(Path.Combine(directory, file), basis);
                    string resets = Path.Combine(directory, "resets");
                    if (!HistoryDirectoryExistsSafely(resets, guard)) continue;
                    foreach (string reset in Directory.EnumerateDirectories(resets, "*", SearchOption.TopDirectoryOnly))
                    {
                        guard();
                        if (!Guid.TryParseExact(Path.GetFileName(reset), "N", out _) || !HistoryDirectoryExistsSafely(reset, guard)) continue;
                        AddRoot(Path.Combine(reset, file), basis);
                    }
                }
            }
            guard(); return roots.ToArray();
            void AddRoot(string path, string basis)
            {
                RequireLifetimeRoutePath(path, basis);
                if (roots.Any(root => root.Path == path)) return;
                if (roots.Count >= 1024) throw new InvalidDataException("FLOW_STORAGE_HISTORY_ROOT_LIMIT");
                roots.Add(new LifetimeStorageRoot { Path = path, RawFence = "", Basis = basis });
            }
        }
        private static bool HistoryDirectoryExistsSafely(string path, Action guard)
        {
            bool exists = true;
            for (string current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                guard();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(current); }
                catch (FileNotFoundException) { exists = false; continue; }
                catch (DirectoryNotFoundException) { exists = false; continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new InvalidDataException("FLOW_STORAGE_HISTORY_DIRECTORY_UNSAFE");
            }
            guard(); return exists;
        }
        private FlowStepSuiteRun DecodeLifetimeSuiteHistory(FlowCheckpointFileSnapshot snapshot, string id, string operationId,
            bool parent, Action guard, out FlowFixtureSnapshot fixtures)
        {
            fixtures = null;
            string json = new UTF8Encoding(false, true).GetString(snapshot.GetBytes());
            var parsed = FlowJsonCodec.ParseObject(json);
            var version = FlowJsonSchema.Property(parsed, "storageFormatVersion");
            if (version?.Value != "2" && version?.Value != "3" && version?.Value != "4" && version?.Value != "5") throw new InvalidDataException("SUITE_HISTORY_FORMAT_UNSUPPORTED");
            var suiteNode = FlowJsonSchema.Property(parsed, "suite");
            if (suiteNode == null) throw new InvalidDataException("FLOW_STORAGE_HISTORY_FORMAT_UNKNOWN");
            if (FlowJsonSchema.Property(suiteNode, "suiteRunId")?.Value != id) return null;
            if (FlowJsonSchema.Property(suiteNode, "operationId")?.Value != operationId) throw new InvalidDataException("SUITE_IDENTITY_MISMATCH");
            var original = snapshot.Decode(_evidenceProjectRoot, guard);
            var validation = snapshot.IsJournal ? null : FlowV2CheckpointValidator.ValidateSuite(original);
            if (!snapshot.IsJournal && !validation.StructurallyValid) throw new InvalidDataException("FLOW_STORAGE_HISTORY_INVALID", validation.Exception);
            var suite = original.suite;
            fixtures = ProjectFixtureSnapshot(original);
            if (!parent && !suite.terminal) throw new InvalidDataException("SUITE_HISTORY_NOT_TERMINAL");
            return suite;
        }
    }
}
