using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private readonly bool _lifetimeStorageEnabled;
        private readonly string _lifetimeStoreBasePath, _preferredLifetimeStoreBasePath, _legacyLifetimeStoreBasePath;
        private bool _lifetimeStorageBound;
        private LifetimeStorageInputs _lifetimeRestoreInputs;
        // An old corrupt/full route index cannot retain execution occupation after an explicit reset.
        // Physical history discovery still finds every original lifetime/reset directory.
        private string LifetimeRouteKey => LifetimeRouteKeyFor(_lifetimeStoreBasePath);
        private string LifetimeRouteKeyFor(string basis) => "UPilot.Flow.StorageRoutes/2:" + Path.GetFullPath(basis)
            + (FlowStorageGeneration == "0" ? "" : ":reset/" + FlowStorageGeneration);

        // Pointers only. Neither this index nor a selected path grants execution eligibility.
        private sealed class LifetimeStorageInputs
        {
            internal string ServiceId, EditorId, IndexRaw, CurrentPath, UnboundLegacyPath;
            internal LifetimeStorageRoot[] Roots;
        }
        private sealed class LifetimeStorageRoot
        {
            internal string Path, FenceKey, RawFence, Basis;
            internal FlowV2SessionFence V2Fence;
        }
        private sealed class LifetimeStorageObservation
        {
            internal LifetimeStorageRoot Root;
            internal FlowSuiteCheckpointV2 V2;
            internal FlowCheckpointFileSnapshot ParentBytes;
            internal bool Current;
        }

        private string FlowStorageGeneration => (_host as IFlowStorageGenerationHost)?.FlowStorageGeneration ?? "0";
        private bool UsesLegacyFlowLayout => _legacyLifetimeStoreBasePath != null && _lifetimeStoreBasePath == _legacyLifetimeStoreBasePath;
        private string FlowRouteStatePath => UsesLegacyFlowLayout ? UPilotOutputPaths.LegacyFlowState : UPilotOutputPaths.FlowState;

        // Each existing SessionState route is written before its executor dispatches storage.
        // Keep that exact lifetime and reset generation on its original layout after reload.
        private string SelectLifetimeStoreBasePath()
        {
            if (_legacyLifetimeStoreBasePath == null) return _preferredLifetimeStoreBasePath;
            bool HasRoute(string basis)
            {
                string path = LifetimeStorePath(_host.ServiceLifecycleId, basis);
                string index = _host.GetSessionString(LifetimeRouteKeyFor(basis), "");
                if (index.Length > 1024 * 4096) throw new InvalidDataException("FLOW_STORAGE_ROUTE_INDEX_LIMIT");
                return index.Split('\n').Skip(1).Contains(path, StringComparer.Ordinal)
                    || _host.GetSessionString("UPilot.SuiteStorage:" + path + ".suite", "").Length != 0
                    || _host.GetSessionString(SourceBatchKeyFor(basis), "").Length != 0;
            }
            bool legacy = HasRoute(_legacyLifetimeStoreBasePath);
            if (legacy && HasRoute(_preferredLifetimeStoreBasePath))
                throw new InvalidDataException("FLOW_STORAGE_LAYOUT_AMBIGUOUS");
            return legacy ? _legacyLifetimeStoreBasePath : _preferredLifetimeStoreBasePath;
        }
        private string LifetimeDirectory(string basis) => _legacyLifetimeStoreBasePath != null && basis == _preferredLifetimeStoreBasePath
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(basis)), "lifetimes")
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(basis)), "Flow", "lifetimes");

        private string LifetimeStorePath(string serviceId, string storeBase = null)
        {
            if (string.IsNullOrWhiteSpace(serviceId)) throw new InvalidDataException("FLOW_STORAGE_LIFETIME_UNKNOWN");
            string basis = storeBase ?? _lifetimeStoreBasePath;
            string root = Path.Combine(LifetimeDirectory(basis), FlowStepRunStore.HashText(serviceId));
            string generation = FlowStorageGeneration;
            if (generation != "0")
            {
                if (!Guid.TryParseExact(generation, "N", out _)) throw new InvalidDataException("FLOW_RESET_GENERATION_INVALID");
                root = Path.Combine(root, "resets", generation);
            }
            return Path.Combine(root, Path.GetFileName(basis));
        }
        private void RequireLifetimeRoutePath(string value, string storeBase = null)
        {
            string basis = storeBase ?? _lifetimeStoreBasePath;
            string root = LifetimeDirectory(basis);
            string directory = Path.GetDirectoryName(value);
            if (Path.GetFileName(Path.GetDirectoryName(directory)) == "resets")
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) throw new InvalidDataException("FLOW_STORAGE_ROUTE_UNSAFE");
                directory = Path.GetDirectoryName(Path.GetDirectoryName(directory));
            }
            string hash = directory == null ? "" : Path.GetFileName(directory);
            if (value != Path.GetFullPath(value) || Path.GetFileName(value) != Path.GetFileName(basis)
                || Path.GetDirectoryName(directory) != root || hash.Length != 64
                || hash.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                throw new InvalidDataException("FLOW_STORAGE_ROUTE_UNSAFE");
        }
        private bool MatchesLifetimeNamespace(string path, string service, string storeBase = null)
        {
            RequireLifetimeRoutePath(path, storeBase);
            string directory = Path.GetDirectoryName(path);
            if (Path.GetFileName(Path.GetDirectoryName(directory)) == "resets")
                directory = Path.GetDirectoryName(Path.GetDirectoryName(directory));
            return Path.GetFileName(directory) == FlowStepRunStore.HashText(service);
        }
        private LifetimeStorageInputs CaptureLifetimeStorageInputs(bool includeHistoryFences = false)
        {
            if (!_lifetimeStorageEnabled) return null;
            RequireOwnerThread();
            var inputs = new LifetimeStorageInputs {
                ServiceId = _host.ServiceLifecycleId, EditorId = _host.EditorIdentity,
                IndexRaw = _host.GetSessionString(LifetimeRouteKey, ""), CurrentPath = LifetimeStorePath(_host.ServiceLifecycleId)
            };
            if (string.IsNullOrWhiteSpace(inputs.EditorId)) throw new InvalidDataException("FLOW_STORAGE_EDITOR_UNKNOWN");
            if (_legacyLifetimeStoreBasePath != null && !UsesLegacyFlowLayout)
                inputs.UnboundLegacyPath = LifetimeStorePath(inputs.ServiceId, _legacyLifetimeStoreBasePath);
            var paths = new List<string> { inputs.CurrentPath };
            if (inputs.IndexRaw.Length != 0)
            {
                if (inputs.IndexRaw.Length > 1024 * 4096) throw new InvalidDataException("FLOW_STORAGE_ROUTE_INDEX_LIMIT");
                string[] lines = inputs.IndexRaw.Split('\n');
                if (lines.Length < 2 || lines[0] != "2" || lines.Length > 1025
                    || lines.Skip(1).Any(string.IsNullOrEmpty) || lines.Skip(1).Distinct(StringComparer.Ordinal).Count() != lines.Length - 1)
                    throw new InvalidDataException("FLOW_STORAGE_ROUTE_INDEX_INVALID");
                foreach (string path in lines.Skip(1)) { RequireLifetimeRoutePath(path); paths.Add(path); }
            }
            inputs.Roots = paths.Distinct(StringComparer.Ordinal).Select(path => {
                RequireLifetimeRoutePath(path);
                string key = "UPilot.SuiteStorage:" + path + ".suite";
                var root = new LifetimeStorageRoot { Path = path, FenceKey = key, RawFence = _host.GetSessionString(key, "") };
                // Recovery belongs to the deterministic current lifetime path. Historical
                // formats are interpreted only by an explicitly requested history query.
                if (includeHistoryFences || path == inputs.CurrentPath) DecodeLifetimeFence(root);
                return root;
            }).ToArray();
            if (inputs.Roots.Length > 1024) throw new InvalidDataException("FLOW_STORAGE_ROUTE_INDEX_LIMIT");
            return inputs;
        }
        private void DecodeLifetimeFence(LifetimeStorageRoot root)
        {
            if (root.RawFence.Length == 0) return;
            var parsed = FlowJsonCodec.ParseObject(root.RawFence);
            var version = FlowJsonSchema.Property(parsed, "storageFormatVersion");
            if (version?.Value != "2") throw new InvalidDataException("FLOW_STORAGE_FENCE_VERSION_UNKNOWN");
            root.V2Fence = V2Host.DecodeV2SessionFence(root.RawFence);
            if (root.V2Fence == null || V2Host.EncodeV2SessionFence(root.V2Fence) != root.RawFence
                || root.V2Fence.storageFormatVersion != 2 || (root.V2Fence.phaseProtocolVersion != 1 && root.V2Fence.phaseProtocolVersion != 3)
                || root.V2Fence.storePath != Path.GetFullPath(root.Path + ".suite"))
                throw new InvalidDataException("FLOW_STORAGE_FENCE_INVALID");
            foreach (string name in new[] { "suiteRunId", "operationId", "serviceLifecycleId", "editorIdentity" })
                if (string.IsNullOrWhiteSpace(FlowJsonSchema.Property(parsed, name)?.Value))
                    throw new InvalidDataException("FLOW_STORAGE_FENCE_IDENTITY_UNKNOWN");
        }
        private void VerifyLifetimeStorageInputs(LifetimeStorageInputs inputs)
        {
            if (inputs == null) return;
            RequireOwnerThread();
            if (_host.ServiceLifecycleId != inputs.ServiceId || _host.EditorIdentity != inputs.EditorId
                || _host.GetSessionString(LifetimeRouteKey, "") != inputs.IndexRaw
                || inputs.Roots.Any(root => root.Path == inputs.CurrentPath
                    && _host.GetSessionString(root.FenceKey, "") != root.RawFence))
                throw new InvalidDataException("FLOW_STORAGE_ORIGINAL_OBSERVATION_CHANGED");
        }
        private void BindLifetimeStorage(string path, LifetimeStorageInputs inputs)
        {
            if (_lifetimeStorageBound) throw new InvalidOperationException("FLOW_STORAGE_ALREADY_BOUND");
            VerifyLifetimeStorageInputs(inputs);
            RequireLifetimeRoutePath(path);
            // Save only validated pointers before any execution can create durable records there.
            string raw = "2\n" + string.Join("\n", inputs.Roots.Select(root => root.Path).Distinct(StringComparer.Ordinal));
            if (raw != inputs.IndexRaw)
            {
                _host.SetSessionString(LifetimeRouteKey, raw);
                if (_host.GetSessionString(LifetimeRouteKey, "") != raw) throw new InvalidDataException("FLOW_STORAGE_ROUTE_INDEX_UNVERIFIED");
                inputs.IndexRaw = raw;
            }
            string boundPath = path;
            _suiteStoragePath = boundPath + ".suite";
            _captureStorePath = boundPath + ".capture";
            _lifetimeStorageBound = true;
        }

        // Worker-only reads. A fence can pin an unresolved path, but it cannot make its bytes valid.
        private LifetimeStorageObservation ObserveLifetimeRoot(LifetimeStorageRoot root, LifetimeStorageInputs inputs, Action guard)
        {
            var result = new LifetimeStorageObservation { Root = root };
            var services = new HashSet<string>(StringComparer.Ordinal);
            void Identity(string service, string editor)
            {
                guard();
                if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(editor))
                    throw new InvalidDataException("FLOW_STORAGE_RECORD_IDENTITY_UNKNOWN");
                if (!MatchesLifetimeNamespace(root.Path, service))
                    throw new InvalidDataException("FLOW_STORAGE_NAMESPACE_IDENTITY_MISMATCH");
                if (service == inputs.ServiceId && editor != inputs.EditorId)
                    throw new InvalidDataException("FLOW_STORAGE_CURRENT_EDITOR_CHANGED");
                services.Add(service);
                result.Current |= service == inputs.ServiceId && root.Path == inputs.CurrentPath;
            }
            if (root.V2Fence != null) Identity(root.V2Fence.serviceLifecycleId, root.V2Fence.editorIdentity);
            result.ParentBytes = new FlowCheckpointFileStore(root.Path + ".suite").Read(guard);
            if (result.ParentBytes.Exists)
            {
                string json = new UTF8Encoding(false, true).GetString(result.ParentBytes.GetBytes());
                var parsed = FlowJsonCodec.ParseObject(json);
                var version = FlowJsonSchema.Property(parsed, "storageFormatVersion");
                if (version?.Value != "2" && version?.Value != "3" && version?.Value != "4" && version?.Value != "5")
                    throw new InvalidDataException("FLOW_STORAGE_PARENT_FORMAT_UNKNOWN");
                result.V2 = result.ParentBytes.Decode(_evidenceProjectRoot, guard);
                var validation = result.ParentBytes.IsJournal ? null : FlowV2CheckpointValidator.ValidateSuite(result.V2);
                if (validation != null && !validation.StructurallyValid) throw new InvalidDataException("FLOW_STORAGE_PARENT_INVALID", validation.Exception);
                Identity(result.V2.suite.serviceLifecycleId, result.V2.suite.editorIdentity);
            }
            if (result.Current && services.Count > 1)
                throw new InvalidDataException("FLOW_STORAGE_CURRENT_ROOT_MIXED_LIFETIMES");
            guard(); return result;
        }
        private LifetimeStorageObservation SelectLifetimeStorage(LifetimeStorageInputs inputs, Action guard)
        {
            var current = inputs.Roots.SingleOrDefault(root => root.Path == inputs.CurrentPath)
                ?? throw new InvalidDataException("FLOW_STORAGE_CURRENT_ROOT_MISSING");
            if (inputs.UnboundLegacyPath != null && new FlowCheckpointFileStore(inputs.UnboundLegacyPath + ".suite").Read(guard).Exists)
                throw new InvalidDataException("FLOW_STORAGE_LEGACY_OWNER_UNVERIFIED");
            return ObserveLifetimeRoot(current, inputs, guard);
        }
        private void RequireLifetimeSelection(LifetimeStorageInputs inputs, string suitePath, Action guard)
        {
            if (inputs == null) return;
            var selected = SelectLifetimeStorage(inputs, guard);
            if (Path.GetFullPath(selected.Root.Path + ".suite") != suitePath)
                throw new InvalidDataException("FLOW_STORAGE_PINNED_PATH_CHANGED");
        }
    }
}
