using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Run diagnostics shared by official Flow entry points; unbound events use the daily journal.</summary>
    [InitializeOnLoad]
    internal static class FlowJournal
    {
        private const string PendingKey = "UPilot.Flow.Journal.Pending.v1";
        private static readonly object QueueLock = new();
        private static readonly ConcurrentDictionary<long, PendingLine> Pending = new();
        private static long _sequence;
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static readonly string BasePath = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowLog, UPilotProjectConfig.ProjectRoot);
        private static readonly UPilotDailyLogFile File = new(BasePath);
        private static readonly string SharedLockPath = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowJournalLock, UPilotProjectConfig.ProjectRoot);
        private static Task _tail = Task.CompletedTask;
        private static FlowJournalEvent _active, _context;
        private static string _lastOutputDirectory;
        internal static FlowDiagnosticLevel ProjectLevel => Enum.TryParse<FlowDiagnosticLevel>(
            UPilotProjectConfig.ProjectLogLevel, out var level) ? level : FlowDiagnosticLevel.Info;
        internal static FlowDiagnosticLevel EffectiveLevel => Enum.TryParse<FlowDiagnosticLevel>(_context?.minimumLevel, out var level)
            ? level : ProjectLevel;
        internal static bool Enabled(string level) => Enum.TryParse<FlowDiagnosticLevel>(level, true, out var parsed) && parsed >= EffectiveLevel;
        [ThreadStatic] private static bool _reporting;
        [ThreadStatic] private static bool _writing;
        [Serializable] private sealed class PendingLine { public string path, line; }
        [Serializable] private sealed class PendingLines { public string[] lines; public PendingLine[] records; }

        static FlowJournal()
        {
            UPilotFlowProjectSettings.ReadProjectLogLevel = () => ProjectLevel;
            UPilotConsoleCaptureService.BindJournal(ObserveConsole);
            AssemblyReloadEvents.beforeAssemblyReload += SavePending;
            string saved = SessionState.GetString(PendingKey, "");
            SessionState.EraseString(PendingKey);
            if (!string.IsNullOrEmpty(saved))
            {
                try {
                    var pending = JsonUtility.FromJson<PendingLines>(saved);
                    foreach (var record in pending.records ?? Array.Empty<PendingLine>()) Enqueue(record.line, record.path);
                    foreach (string line in pending.lines ?? Array.Empty<string>()) Enqueue(line);
                }
                catch (Exception error) { UnityEngine.Debug.LogException(new IOException("恢复 Flow 流水待写记录失败", error)); }
            }
        }

        internal static Task DrainAsync() { lock (QueueLock) return _tail; }
        internal static string CurrentPath => string.IsNullOrEmpty(_lastOutputDirectory) ? File.PathFor(DateTime.Now) : Path.Combine(_lastOutputDirectory, "flow.log");
        internal static void Open()
        {
            string path = CurrentPath;
            if (System.IO.File.Exists(path)) EditorUtility.RevealInFinder(path);
            else Logger.Log("Flow", "暂无流水日志：" + path);
        }

        internal static void Record(string operation, string kind, string detail = null, string level = "INFO", string source = "Unity") =>
            Write(new FlowJournalEvent { operationId = operation, eventType = kind, detail = detail, level = level, source = source });

        internal static void Write(FlowJournalEvent item)
        {
            if (_reporting) return;
            try
            {
                // Attribution is a read-only projection and survives filtered Step starts.
                bool starts = item.eventType == "suite.started" || item.eventType == "case.started"
                    || item.eventType == "step.started" || item.eventType == "execution.resumed";
                if (starts && !string.IsNullOrEmpty(item.outputDirectory)) _context = item;
                var context = !string.IsNullOrEmpty(item.outputDirectory) ? item
                    : string.IsNullOrEmpty(item.operationId) || item.operationId == _context?.operationId ? _context : null;
                string path = string.IsNullOrEmpty(context?.outputDirectory) ? File.PathFor(DateTime.Now) : Path.Combine(context.outputDirectory, "flow.log");
                if (!string.IsNullOrEmpty(context?.outputDirectory)) _lastOutputDirectory = context.outputDirectory;
                if (item.eventType == "case.started" || item.eventType == "step.started" || item.eventType == "execution.resumed") _active = item;
                if (item.eventType == "case.completed") _active = null;
                if (item.eventType == "suite.completed") { _active = null; _context = null; }
                if (item.level == "INFO" && (item.eventType.StartsWith("validation", StringComparison.Ordinal)
                    || item.eventType == "case.planned")) item.level = "DEBUG";
                var minimum = Enum.TryParse<FlowDiagnosticLevel>(item.minimumLevel ?? context?.minimumLevel, out var frozen)
                    ? frozen : ProjectLevel;
                if (!Enum.TryParse<FlowDiagnosticLevel>(item.level, true, out var severity) || severity < minimum) return;
                item.eventId ??= Guid.NewGuid().ToString("N");
                if (item.timestampUtcMs == 0) item.timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (Thread.CurrentThread.ManagedThreadId == MainThread)
                {
                    var lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot;
                    var unity = UStatusService.Snapshot;
                    item.fsm = lifecycle.State.ToString();
                    item.uStatus = UStatusService.Current.ToString();
                    item.stateEvidence = "fsmSequence=" + lifecycle.Sequence + ";fsmCapturedAtMs=" + lifecycle.CapturedAtMs
                        + ";uStatusSequence=" + unity.sequence + ";uStatusObservedAt=" + unity.observedAt
                        + ";lastObservedUStatus=" + unity.status;
                }
                else { item.fsm ??= "Unknown"; item.uStatus ??= "Unknown"; }
                string json = Format(item);
                string stamp = DateTimeOffset.FromUnixTimeMilliseconds(item.timestampUtcMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                Enqueue("[" + stamp + "] [" + item.level + "] [" + item.eventType + "] " + json + "\n", path);
            }
            catch (Exception error)
            {
                _reporting = true;
                try { UnityEngine.Debug.LogException(new IOException("记录 Flow 流水失败", error)); }
                finally { _reporting = false; }
            }
        }

        private static void ObserveConsole(string message, string stack, LogType type, string owner, Task<(long,long)> location)
        {
            if (_reporting || _writing || type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            var context = _active;
            if (context == null || message.Contains("Flow 流水") || message.Contains("[UPilot][File")) return;
            var entry = new FlowJournalEvent { eventType = "console.error_observed", source = "Console", level = type == LogType.Exception ? "EXCEPTION" : "ERROR",
                operationId = context.operationId, suiteRunId = context.suiteRunId, runId = context.runId,
                caseId = context.caseId, selectionId = context.selectionId, instanceId = context.instanceId,
                stepId = context.stepId, timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), outputDirectory = context.outputDirectory ?? _context?.outputDirectory,
                minimumLevel = context.minimumLevel ?? _context?.minimumLevel, detail = "执行期间观察到，未断言由此 Step 引起：" + message, diagnostic = stack };
            if (location == null || owner != context.runId || string.IsNullOrEmpty(entry.outputDirectory)) { Write(entry); return; }
            _ = WriteLocated(entry,location);
        }
        private static async Task WriteLocated(FlowJournalEvent entry, Task<(long,long)> location)
        {
            var (first,last) = await location.ConfigureAwait(false);
            if (first > 0) { entry.detail = $"执行期间观察到：unity.log:{first}-{last}"; entry.diagnostic = null; }
            // Freeze the diagnostic level with its owner; formatting on the worker must not read Unity settings.
            if (string.IsNullOrWhiteSpace(entry.minimumLevel)) entry.minimumLevel="Info"; Write(entry);
        }

        private static void SavePending()
        {
            SessionState.SetString(PendingKey, JsonUtility.ToJson(new PendingLines { records = Pending.OrderBy(item => item.Key).Select(item => item.Value).ToArray() }));
            // Replayed diagnostic records retain eventId; readers can identify a late-write duplicate.
        }

        private static void Enqueue(string line, string path = null)
        {
            lock (QueueLock)
            {
                long key = ++_sequence;
                path ??= File.PathFor(DateTime.Now);
                Pending[key] = new PendingLine { path = path, line = line };
                _tail = _tail.ContinueWith(previousTask => {
                    try { AppendShared(line, path); }
                    finally { Pending.TryRemove(key, out _); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        // Only the background writer waits for this byte-range lock. Python uses the same byte.
        private static void AppendShared(string line, string destination)
        {
            _writing = true;
            try
            {
                string path = SharedLockPath;
                UPilotDailyLogFile.RequireSafePath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var gate = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                var budget = Stopwatch.StartNew();
                while (true)
                {
                    try { gate.Lock(0, 1); break; }
                    catch (IOException) when (budget.ElapsedMilliseconds < 2000) { Thread.Sleep(10); }
                }
                try { UPilotDailyLogFile.RequireSafePath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)); System.IO.File.AppendAllText(destination, line, new System.Text.UTF8Encoding(false, true)); }
                finally { gate.Unlock(0, 1); }
            }
            catch (Exception error) { UPilotDailyLogFile.ReportError("Flow 流水追加", BasePath, error); }
            finally { _writing = false; }
        }

        internal static string RedactJson(string json)
        {
            var root = FlowStepJsonCodec.ParseObject(json);
            RedactNode(root);
            return FlowStepJsonCodec.WriteJson(root);
        }
        internal static string Format(FlowJournalEvent item)
        {
            var root = FlowStepJsonCodec.ParseObject(JsonUtility.ToJson(item));
            // JsonUtility expands a null inline class into its default fields. Do not log an invented sample.
            if (item.performance == null) root.Element(nameof(item.performance))?.Remove();
            RedactNode(root);
            foreach (var field in root.Elements().ToArray())
            {
                if ((string)field.Attribute("type") == "string" && field.Value.Length == 0) { field.Remove(); continue; }
                if (new[] { "argumentsJson", "inputsJson", "outputsJson" }.Contains(field.Name.LocalName) && field.Value.StartsWith("{"))
                {
                    var value = FlowStepJsonCodec.ParseObject(field.Value); value.Name = field.Name; field.ReplaceWith(value);
                }
            }
            return FlowStepJsonCodec.WriteJson(root);
        }
        private static bool Sensitive(string key) => Regex.IsMatch(key ?? "", "password|passwd|secret|token|authorization|cookie|api.?key", RegexOptions.IgnoreCase);
        private static void RedactNode(XElement node)
        {
            bool sensitiveTarget = node.Elements().Any(item => (item.Name.LocalName == "target" || item.Name.LocalName == "selector") && Sensitive(item.Value));
            foreach (var item in node.Elements())
            {
                if (Sensitive(item.Name.LocalName) || sensitiveTarget && (item.Name.LocalName == "text" || item.Name.LocalName == "value"))
                { item.RemoveNodes(); item.SetAttributeValue("type", "string"); item.Value = "<redacted>"; continue; }
                if ((string)item.Attribute("type") == "string")
                {
                    string text = item.Value;
                    if (text.TrimStart().StartsWith("{"))
                    {
                        try { item.Value = RedactJson(text); continue; }
                        catch (Exception) { /* Not a standalone JSON value; redact labelled text below. */ }
                    }
                    text = Regex.Replace(text, "(?i)((?:password|passwd|secret|token|authorization|cookie|api.?key)\\s*[=:]\\s*)([^\\s,;]+)", "$1<redacted>");
                    item.Value = text.Length <= 65536 ? text : text.Substring(0, 65536) + " [truncated; originalChars=" + text.Length + "]";
                }
                else RedactNode(item);
            }
        }

        internal static void Validation(string operation, FlowSourceValidationResult result)
        {
            Record(operation, "validation.completed", "来源=" + result.sourcePath + "；校验=" + (result.ok ? "通过" : "失败")
                + "；运行能力=" + result.executionSupported + "；待运行时检查=" + result.deferredChecks.Length
                + "；拒绝原因=" + result.executionRejectionCode, result.ok ? "INFO" : "ERROR");
            if (!Enabled("DEBUG")) return;
            foreach (var item in result.diagnostics)
                Record(operation, "validation.check", JsonUtility.ToJson(item), item.severity == "error" ? "ERROR" : "INFO");
            foreach (var item in result.deferredChecks)
                Record(operation, "validation.deferred", JsonUtility.ToJson(item));
            foreach (var selection in result.document?.selection ?? Array.Empty<FlowSourceSelectionSummary>())
            {
                bool failed = result.diagnostics.Any(item => item.severity == "error" && (item.selectionId == selection.selectionId || item.caseId == selection.caseId));
                Write(new FlowJournalEvent { operationId = operation, eventType = "validation.case", caseId = selection.caseId,
                    selectionId = selection.selectionId, outcome = result.ok ? "Passed" : failed ? "Failed" : "Unknown",
                    detail = result.ok ? "静态校验通过；动态绑定检查见 deferred 记录" : failed ? "校验失败，具体原因见 diagnostics" : "整体校验未通过，此用例的完整检查结果未确认" });
            }
            if (result.ok && result.compiledPlan != null) ValidatedPlan(operation, result.compiledPlan, result.deferredChecks);
        }
        internal static void Plan(string operation, FlowPlan plan)
        {
            if (!Enabled("DEBUG")) return;
            foreach (var selection in plan.Suite.Selection)
                Record(operation, "case.planned", "Case=" + selection.CaseId + "；Selection=" + selection.SelectionId + "；输入=" + RedactJson(selection.InputsJson));
        }
        internal static void ValidatedPlan(string operation, FlowPlan plan, FlowDeferredArgumentCheck[] deferred)
        {
            if (!Enabled("DEBUG")) return;
            Plan(operation, plan);
            foreach (var selection in plan.Suite.Selection)
            {
                var definition = plan.Cases.First(item => item.CaseId == selection.CaseId);
                void Visit(FlowNode node)
                {
                    if (node is FlowAction action)
                        Write(new FlowJournalEvent { operationId = operation, eventType = "validation.step", caseId = selection.CaseId,
                            selectionId = selection.SelectionId, nodeId = action.NodeId, stepId = action.StepId,
                            argumentsJson = action.ArgumentsJson, outcome = deferred.Any(item => item.nodeId == action.NodeId && item.selectionId == selection.SelectionId) ? "Deferred" : "Passed",
                            detail = "静态定义/参数校验；实际绑定值仍由运行时检查" });
                    if (node is FlowSequence sequence) foreach (var child in sequence.Children) Visit(child);
                    if (node is FlowIf branch) { Visit(branch.Then); Visit(branch.Else); }
                    if (node is FlowBoundedLoop loop) { Visit(loop.Probe); Visit(loop.Body); }
                }
                Visit(definition.Normal); Visit(definition.Finally);
            }
        }
    }
}
