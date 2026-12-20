using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    // Disposable presentation data, never an accepted plan or validation receipt.
    internal sealed class FlowSourceCatalogCache
    {
        [DataContract]
        internal sealed class Snapshot
        {
            [DataMember] internal int schemaVersion = 3;
            [DataMember] internal string rootDirectory;
            [DataMember] internal bool scanComplete;
            [DataMember] internal long lastScanUtcMs;
            [DataMember] internal bool scanJsonYaml = true;
            [DataMember] internal bool scanCSharp = true;
            [DataMember] internal string[] paths = Array.Empty<string>();
            [DataMember] internal Entry[] files;
            [DataMember] internal FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
            [DataMember] internal string[] collapsedKeys = Array.Empty<string>();
            [DataMember] internal string[] expandedKeys = Array.Empty<string>();
            [DataMember] internal string[] selectedKeys = Array.Empty<string>();
            [DataMember] internal string focusedKey;
            [DataMember] internal int catalogMode;
            [DataMember] internal FlowCatalogViewState caseView, suiteView;
        }

        [DataContract]
        internal sealed class Entry
        {
            [DataMember] internal string sourcePath, sourceFormat;
            [DataMember] internal FlowCSharpPlanSource csharpSource;
            [DataMember] internal FlowSourcePreview preview;
            [DataMember] internal bool reading;

            internal static Entry From(FlowSourceCatalogFile file) => new() {
                sourcePath = file.sourcePath, sourceFormat = file.sourceFormat,
                csharpSource = file.csharpSource, preview = file.preview, reading = file.validationPending
            };
            internal FlowSourceCatalogFile Restore() => csharpSource != null
                ? new FlowSourceCatalogFile { sourcePath = sourcePath, sourceFormat = "csharp",
                    csharpSource = csharpSource, pending = preview == null && csharpSource.valid, unvalidated = true,
                    preview = preview,
                    selection = (preview?.document?.selection ?? Array.Empty<FlowSourceSelectionSummary>())
                        .Select(row => new FlowSourceSelectionStatus { selection = row }).ToArray(),
                    validation = new FlowSourceValidationResult { sourcePath = sourcePath, diagnostics = csharpSource.diagnostics } }
                : preview != null ? FlowExecutionService.PresentationFile(sourcePath, preview)
                : new FlowSourceCatalogFile { sourcePath = sourcePath, sourceFormat = sourceFormat, unvalidated = true };
        }

        private sealed class Store
        {
            internal Snapshot Snapshot;
            internal Task Writes = Task.CompletedTask;
        }
        private static readonly object StoresLock = new();
        private static readonly Dictionary<string, Store> Stores = new(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly Store _store;
        private readonly string _projectRoot;
        private const int MaximumBytes = 64 * 1024 * 1024;
        internal const string RelativeCachePath = UPilotOutputPaths.FlowRunnerCache + "/source-catalog.json";
        internal string CachePath { get; }
        internal Task PendingWrites { get { lock (_store) return _store.Writes; } }
        internal string ProjectRoot => _projectRoot;
        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal FlowSourceCatalogCache(string projectRoot)
        {
            _projectRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar);
            CachePath = UPilotOutputPaths.Resolve(RelativeCachePath, _projectRoot);
            lock (StoresLock)
            {
                if (!Stores.TryGetValue(_projectRoot, out var store)) Stores.Add(_projectRoot, store = new Store());
                _store = store;
            }
        }

        internal Snapshot ReadMemory() { lock (_store) return _store.Snapshot; }
        internal void Remember(Snapshot snapshot) { lock (_store) _store.Snapshot = snapshot; }
        internal void ForgetMemory() { lock (_store) _store.Snapshot = null; }

        internal string NormalizeRoot(string root)
        {
            try { return FlowSourcePaths.Normalize(_projectRoot, root); }
            catch (ArgumentException error) { throw new InvalidDataException("Flow cache root must be Assets or a package source.", error); }
        }

        private string NormalizePath(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
                throw new InvalidDataException("Flow cache entries must be project-relative file paths.");
            string absolute = Path.GetFullPath(Path.Combine(_projectRoot, path));
            string prefix = Path.GetFullPath(Path.Combine(_projectRoot, root)) + Path.DirectorySeparatorChar;
            if (!absolute.StartsWith(prefix, PathComparison)
                || !(absolute.EndsWith(".flow.json", StringComparison.OrdinalIgnoreCase) || absolute.EndsWith(".flow.yaml", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Flow cache entry is outside the configured root or has an invalid suffix.");
            return root + "/" + absolute.Substring(prefix.Length).Replace('\\', '/');
        }

        internal Task<Snapshot> LoadAsync(string configuredRoot, CancellationToken token = default) => Task.Run(() => {
            token.ThrowIfCancellationRequested();
            CheckCacheDirectory();
            if (!File.Exists(CachePath)) return null;
            using var stream = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > MaximumBytes) throw new InvalidDataException("Flow presentation cache size is invalid.");
            var snapshot = (Snapshot)new DataContractJsonSerializer(typeof(Snapshot)).ReadObject(stream);
            if (snapshot == null || (snapshot.schemaVersion != 1 && snapshot.schemaVersion != 2 && snapshot.schemaVersion != 3))
                throw new InvalidDataException("Unsupported Flow presentation cache version.");
            snapshot.rootDirectory = NormalizeRoot(snapshot.rootDirectory);
            if (snapshot.lastScanUtcMs < 0 || snapshot.lastScanUtcMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                throw new InvalidDataException("Invalid Flow cache timestamp.");
            snapshot.paths = (snapshot.paths ?? Array.Empty<string>()).Select(path => NormalizePath(path, snapshot.rootDirectory))
                .Distinct(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
            if (snapshot.schemaVersion >= 2 && snapshot.files == null)
                throw new InvalidDataException("Flow presentation cache has no display entries.");
            foreach (var file in snapshot.files ?? Array.Empty<Entry>())
            {
                token.ThrowIfCancellationRequested();
                if (file == null) throw new InvalidDataException("Null Flow presentation cache entry.");
                if (file.csharpSource == null) file.sourcePath = NormalizePath(file.sourcePath, snapshot.rootDirectory);
                else if (file.sourcePath == null || !file.sourcePath.StartsWith("csharp:", StringComparison.Ordinal)
                    || file.csharpSource.sourceKey != file.sourcePath)
                    throw new InvalidDataException("Invalid C# declaration in Flow presentation cache.");
            }
            snapshot.diagnostics ??= Array.Empty<FlowSourceDiagnostic>();
            token.ThrowIfCancellationRequested();
            return snapshot;
        }, token);

        internal Task SaveAsync(Snapshot snapshot)
        {
            // Entry arrays are detached; published previews are frozen presentation values.
            snapshot.rootDirectory = NormalizeRoot(snapshot.rootDirectory);
            snapshot.paths = (snapshot.paths ?? Array.Empty<string>()).Select(path => NormalizePath(path, snapshot.rootDirectory)).ToArray();
            snapshot.files ??= Array.Empty<Entry>();
            Remember(snapshot);
            lock (_store)
                return _store.Writes = _store.Writes.ContinueWith(previous => {
                    _ = previous.Exception;
                    Write(snapshot);
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private void CheckCacheDirectory()
        {
            for (string path = Path.GetDirectoryName(CachePath); path != _projectRoot; path = Path.GetDirectoryName(path))
                if (string.IsNullOrEmpty(path)) throw new IOException("Flow cache path escapes the project.");
                else if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Flow cache directories cannot be links: " + path);
            if (File.Exists(CachePath) && (File.GetAttributes(CachePath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Flow cache cannot be a link: " + CachePath);
        }

        private void Write(Snapshot snapshot)
        {
            CheckCacheDirectory();
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath));
            string temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(Snapshot)).WriteObject(stream, snapshot);
                    if (stream.Length > MaximumBytes) throw new InvalidDataException("Flow presentation cache exceeds its size limit.");
                    stream.Flush(true);
                }
                CheckCacheDirectory();
                if (File.Exists(CachePath)) File.Replace(temporary, CachePath, null);
                else File.Move(temporary, CachePath);
            }
            catch (Exception error)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception cleanup) { throw new AggregateException("Flow cache write and cleanup failed: " + CachePath, error, cleanup); }
                throw;
            }
        }
    }
}
