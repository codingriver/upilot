using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal enum FlowRunTimingState { Unknown, Running, Recorded, Frozen }

    [Serializable] internal struct FlowRunTiming
    {
        internal long milliseconds;
        internal FlowRunTimingState state;
        internal string Text => FlowCurrentStepView.FormatElapsed(state == FlowRunTimingState.Unknown ? -1 : milliseconds / 1000);

        internal static FlowRunTiming FromTimes(long start, long finish, long observation = 0)
        {
            if (start <= 0) return default;
            if (finish >= start) return new FlowRunTiming { milliseconds = finish - start, state = FlowRunTimingState.Recorded };
            if (finish != 0 || observation < start) return default;
            return new FlowRunTiming { milliseconds = observation - start, state = FlowRunTimingState.Running };
        }

        internal FlowRunTiming Freeze()
        {
            if (state == FlowRunTimingState.Unknown) return this;
            return new FlowRunTiming { milliseconds = milliseconds, state = FlowRunTimingState.Frozen };
        }

        internal string Label(string prefix) => prefix + " " + Text
            + (state == FlowRunTimingState.Frozen ? " · 截至最后一次观察" : "");
    }

    [Serializable] internal sealed class FlowRunListNode
    {
        internal string key, parent, itemId, title, sourcePath, caseId, selectionId, caseInstanceId, runId;
        [System.Runtime.Serialization.OptionalField] internal string listTitle;
        internal string ListTitle => listTitle ?? selectionId ?? title ?? "Flow";
        internal string status, suiteRunId, operationId;
        internal bool group;
        // Only an observed terminal Suite/Run supplies this; a source status is not a test result.
        [System.Runtime.Serialization.OptionalField] internal FlowRunnerResultRow result;
        [System.Runtime.Serialization.OptionalField] internal bool pendingExpansion;
        [System.Runtime.Serialization.OptionalField] internal bool expectedFailureMatched;
        [System.Runtime.Serialization.OptionalField] internal FlowRunTiming timing;
    }
    [Serializable] internal sealed class FlowRunListView
    {
        internal int pane;
        internal bool follow;
        [System.Runtime.Serialization.OptionalField] internal bool failuresOnly;
        internal string selectedKey, search;
        internal string[] expandedKeys = Array.Empty<string>();
        internal float scrollX, scrollY;
    }
    [Serializable] internal sealed class FlowRunListSession
    {
        internal int version = 1;
        internal string key, projectRoot, status;
        internal long startedAtUtcMs, observedAtUtcMs;
        [System.Runtime.Serialization.OptionalField] internal long finishedAtUtcMs;
        [System.Runtime.Serialization.OptionalField] internal string resultTitle;
        internal bool terminal;
        [System.Runtime.Serialization.OptionalField] internal bool cleared;
        internal FlowSourceBatchCheckpoint batch;
        internal FlowRunListNode[] nodes = Array.Empty<FlowRunListNode>();
        internal FlowLastRunRecord[] records = Array.Empty<FlowLastRunRecord>();
        [System.Runtime.Serialization.OptionalField] internal FlowRunListView view;
    }

    // One disposable, bounded display inventory. Never read by the executor or admission.
    internal sealed class FlowRunSessionCache
    {
        private readonly string _root, _path;
        private readonly object _queue = new();
        private Task _writes = Task.CompletedTask;
        internal const int MaximumBytes = 32 * 1024 * 1024;
        internal FlowRunSessionCache(string root)
        {
            _root = Path.GetFullPath(root);
            _path = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowRunnerCache + "/runner-session.json", _root);
        }

        internal Task<FlowRunListSession> LoadAsync(CancellationToken token) => Task.Run(() => {
            token.ThrowIfCancellationRequested(); CheckPath();
            if (!File.Exists(_path)) return null;
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > MaximumBytes) throw new InvalidDataException("运行清单缓存大小无效。");
            var value = (FlowRunListSession)new DataContractJsonSerializer(typeof(FlowRunListSession)).ReadObject(stream);
            token.ThrowIfCancellationRequested();
            if (value?.version != 1 || string.IsNullOrEmpty(value.key) || value.projectRoot != _root
                || value.nodes == null || value.records == null || value.nodes.Length > 65536 || value.records.Length > 65536
                || Array.Exists(value.nodes, node => node == null || string.IsNullOrEmpty(node.key))
                || value.records.Any(record => record?.suite?.caseRuns?.Length != 1 || record.suite.caseRuns[0] == null
                    || string.IsNullOrEmpty(record.suite.suiteRunId) || string.IsNullOrEmpty(record.suite.caseRuns[0].runId)
                    || record.request != null && (string.IsNullOrEmpty(record.request.projectRoot)
                        || !string.Equals(Path.GetFullPath(record.request.projectRoot), _root,
                            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                || value.records.Select(record => record.suite.serviceLifecycleId + ":" + record.suite.operationId + ":"
                    + record.suite.suiteRunId + ":" + record.Result.caseInstanceId + ":" + record.Result.runId).Distinct().Count() != value.records.Length)
                throw new InvalidDataException("运行清单缓存身份或结构无效。");
            var keys = new HashSet<string>(value.nodes.Select(node => node.key), StringComparer.Ordinal);
            var groups = new HashSet<string>(value.nodes.Where(node => node.group).Select(node => node.key), StringComparer.Ordinal);
            if (keys.Count != value.nodes.Length || value.nodes.Any(node => node.parent != null
                && (node.group || node.parent == node.key || !groups.Contains(node.parent))))
                throw new InvalidDataException("运行清单缓存层级无效。");
            if (value.cleared || value.batch?.items == null || string.IsNullOrEmpty(value.batch.outputDirectory)) return value;
            if (value.terminal && value.batch.terminal && value.batch.items.All(item => item != null && FlowProgressProjection.IsTerminal(item.status)))
                return value.nodes.Any(node => node.status == "Running" || node.status == "Executing" || node.status == "Starting")
                    ? FlowManagementWindow.FromRecordedBatch(value.batch, value) : value;
            try { return ReadTerminalBatch(value, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "核对原批次终态：" + value.batch.batchId, error);
                return value;
            }
        }, token);

        // Only consult this cached submission's own output. A partial stream or another owner's footer cannot end it.
        private FlowRunListSession ReadTerminalBatch(FlowRunListSession cached, CancellationToken token)
        {
            var batch = cached.batch;
            if (string.IsNullOrEmpty(batch.serviceLifecycleId) || string.IsNullOrEmpty(batch.batchId) || string.IsNullOrEmpty(batch.operationId)
                || cached.key != batch.serviceLifecycleId + ":" + batch.operationId + ":batch:" + batch.batchId
                || !Path.IsPathRooted(batch.outputDirectory) || !UPilotOutputRetention.IsInside(batch.outputDirectory, _root)) return cached;
            bool jsonl = batch.outputLayoutVersion >= 7;
            string path = Path.Combine(batch.outputDirectory, jsonl ? "report-batch.jsonl" : "summary.json");
            UPilotOutputRetention.RequireSafePath(path);
            if (!File.Exists(path)) return cached;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = stream.Length;
            if (!FlowRunnerRecentReports.PositionAtLastRecord(stream, end, jsonl)) return cached;
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            int length = checked((int)(end - stream.Position));
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length || end != stream.Length) return cached;
            token.ThrowIfCancellationRequested();
            var footer = FlowStepJsonCodec.ParseObject(new UTF8Encoding(false, true).GetString(bytes));
            static string Field(XElement node, string name) => FlowSchemaApi.Property(node, name)?.Value;
            if (jsonl)
            {
                if (Field(footer, "recordType") != "batchResult" || Field(footer, "recordVersion") != "1"
                    || Field(footer, "batchId") != batch.batchId || Field(footer, "executionCommit") != batch.batchId
                    || Field(footer, "recordId") != batch.batchId + ":batchResult:" || Field(footer, "runId") != "" || Field(footer, "suiteRunId") != "") return cached;
                footer = FlowSchemaApi.Property(footer, "value");
            }
            if (footer == null || jsonl && Field(footer, "version") != "3"
                || Field(footer, "batchId") != batch.batchId || Field(footer, "operationId") != batch.operationId
                || Field(footer, "reportOutcome") != "Written" || !FlowProgressProjection.IsTerminal(Field(footer, "status"))
                || !long.TryParse(Field(footer, "startedAtUtcMs"), out long started) || started != batch.startedAtUtcMs
                || !long.TryParse(Field(footer, "finishedAtUtcMs"), out long finished) || finished < started || finished <= 0) return cached;
            var rows = FlowSchemaApi.Property(footer, "items")?.Elements().ToArray();
            if (rows == null || rows.Length != batch.items.Length) return cached;
            var summaries = new FlowReportArtifact[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                var item = batch.items[i]; var row = rows[i];
                if (item == null || string.IsNullOrEmpty(item.id) || item.id != Field(row, "id")
                    || !string.IsNullOrEmpty(item.suiteRunId) && item.suiteRunId != Field(row, "suiteRunId")) return cached;
                if (jsonl) summaries[i] = UPilotFlowReportService.BatchSuiteReference(row, path, Path.GetRelativePath(_root, path), end - length);
            }
            var diagnostics = FlowSchemaApi.Property(footer, "compileDiagnostics")?.Elements().Select(node => {
                var diagnostic = UnityEngine.JsonUtility.FromJson<FlowSourceCompileDiagnostic>(FlowStepJsonCodec.WriteJson(
                    new XElement("root", new XAttribute("type", "object"), node.Elements())));
                diagnostic.hasErrorCount = FlowSchemaApi.Property(node, "errorCount") != null;
                return diagnostic;
            }).ToArray();
            // The cache object has not been published. Apply only after the complete ordered item inventory matches.
            batch.compileDiagnostics = diagnostics;
            for (int i = 0; i < rows.Length; i++)
            {
                var item = batch.items[i]; var row = rows[i];
                item.status = Field(row, "status"); item.errorCode = Field(row, "errorCode");
                item.compileDiagnosticRef = Field(row, "compileDiagnosticRef");
                item.compileDiagnosticUnavailableReason = Field(row, "compileDiagnosticUnavailableReason");
                item.detail = Field(row, "detail") ?? item.detail; item.suiteRunId = Field(row, "suiteRunId");
                item.summary = summaries[i] ?? item.summary;
                item.cleanupOutcome = Field(row, "cleanupOutcome"); item.evidenceOutcome = Field(row, "evidenceOutcome");
                item.reportOutcome = Field(row, "reportOutcome");
                item.phase = FlowManagementWindow.RunNodeStatus(item.status);
            }
            batch.status = Field(footer, "status"); batch.errorCode = Field(footer, "errorCode");
            batch.finishedAtUtcMs = finished; batch.reportOutcome = "Written"; batch.reportPath = path; batch.terminal = true;
            batch.CloseUnfinishedItems(batch.errorCode);
            return FlowManagementWindow.FromRecordedBatch(batch, cached);
        }

        internal Task SaveAsync(FlowRunListSession value) => Enqueue(() => {
            CheckPath(); Directory.CreateDirectory(Path.GetDirectoryName(_path));
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(FlowRunListSession)).WriteObject(stream, value);
                    if (stream.Length > MaximumBytes) throw new InvalidDataException("运行清单缓存超过大小限制。");
                    stream.Flush(true);
                }
                CheckPath();
                if (File.Exists(_path)) File.Replace(temporary, _path, null); else File.Move(temporary, _path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });
        internal Task ClearAsync() => Enqueue(() => { CheckPath(); if (File.Exists(_path)) File.Delete(_path); });
        private Task Enqueue(Action action)
        {
            lock (_queue) return _writes = _writes.ContinueWith(previous => {
                _ = previous.Exception; action();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        private void CheckPath()
        {
            for (string path = _path; path != _root; path = Path.GetDirectoryName(path))
            {
                if (string.IsNullOrEmpty(path)) throw new IOException("运行清单缓存路径超出项目。");
                if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("运行清单缓存不能通过符号链接读写。");
            }
        }
    }
}
