using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal const int HistoryMaximumBytes = 16 * 1024 * 1024;
        private const string HistoryUnavailableNotice = "历史报告文件不可用，可能已被清理或移动；运行摘要仍保留，步骤详情不可用。";
        internal static int HistoryReadTimeoutMs => UPilotFlowProjectSettings.instance.RuntimeTimeouts.historyReadMs;
        private const int EvidenceDisplayCharacters = 8192;
        [Serializable] internal sealed class HistoryRequest
        {
            internal string key, projectRoot, reportDirectory, path, relativePath, sha256;
            internal string operationId, runId, caseInstanceId, parametersJson, planHash, templateHash, expectedOutcome;
            internal long bytes;
            [System.Runtime.Serialization.OptionalField] internal FlowReportArtifact recordReference;
            internal FlowStepItem[] steps;
            [System.Runtime.Serialization.OptionalField] internal PublicStepMembership[] publicGroups;
            [System.Runtime.Serialization.OptionalField] internal HistoryBranch[] branches;
            internal bool native;
        }
        [Serializable] internal sealed class HistoryBranch
        {
            internal string nodeId, phase;
            internal int actionIndex;
        }

        internal sealed class HistorySummary
        {
            internal HashSet<string> evaluatedPredicates;
            public string[] prepare = Array.Empty<string>();
            internal HistoryPreparation[] prepareDetails = Array.Empty<HistoryPreparation>();
            internal string runId, operationId, outcome;
            internal FlowReportCase[] steps;
            internal bool unavailable;
        }
        internal sealed class HistoryPreparation
        {
            internal string sequenceId, description;
        }

        // The worker only reads the frozen declaration. It cannot access the executor or Unity APIs.
        internal Func<HistoryRequest, CancellationToken, Task<HistorySummary>> ReadHistory =
            (request, token) => Task.Run(() => ReadHistoryFile(request, token), token);
        internal HistorySummary History { get; private set; }
        internal bool HistoryUnavailable { get; private set; }
        internal string HistoryNotice { get; private set; } = "";
        internal string SelectedHistoryStep { get; private set; } = "";
        private HistoryRequest _historyRequest, _guiHistoryRequest;
        private HistorySummary _guiHistory;
        private string _guiHistoryNotice, _historySuiteIdentity = "";
        private long _historyGeneration;
        private CancellationTokenSource _historyCancellation;
        private bool _historyDetached;
        private bool _guiHistoryUnavailable;
        private string _evidenceCheckpoint;
        private XElement _evidenceRoot;

        internal static string SuiteBudgetExplanation =>
            "Case 自动预算包含配置的调度预留；Suite 预留配置的报告预算。运行详情以已接纳计划的冻结值为准。";

        private static string SuiteHistoryIdentity(FlowStepSuiteRun suite) => suite == null ? ""
            : suite.serviceLifecycleId + ":" + suite.operationId + ":" + suite.suiteRunId;
        private static string CaseHistoryIdentity(FlowStepSuiteRun suite, FlowStepSuiteCaseResult item) =>
            SuiteHistoryIdentity(suite) + ":" + item.caseInstanceId + ":" + item.runId;

        private void AcceptHistorySnapshot(FlowExecutionService.CurrentSnapshot snapshot)
        {
            // The last-run tab owns a frozen declaration from an older submission.
            // A new current Suite cannot invalidate that read-only report.
            if (_historyDetached) return;
            var suite = snapshot?.initialized == true && string.IsNullOrEmpty(snapshot.error) ? snapshot.suite : null;
            string key = SuiteHistoryIdentity(suite);
            if (key != _historySuiteIdentity || _historyRequest != null && !HistoryDeclarationMatches(suite, _historyRequest))
                InvalidateHistory();
            _historySuiteIdentity = key;
        }
        internal void InvalidateHistory()
        {
            ++_historyGeneration;
            _historyCancellation?.Cancel();
            _historyCancellation = null;
            History = null;
            HistoryUnavailable = false;
            HistoryNotice = "";
            _historyRequest = null;
            _historyDetached = false;
            SelectedHistoryStep = "";
            _lastRunSteps = Array.Empty<LastRunStepDisplay>();
        }
        private void CaptureHistoryGui()
        {
            _guiHistory = History;
            _guiHistoryUnavailable = HistoryUnavailable;
            _guiHistoryRequest = _historyRequest;
            _guiHistoryNotice = HistoryNotice;
            _guiLastRunSteps = _lastRunSteps;
        }
        private static bool HistoryDeclarationMatches(FlowStepSuiteRun suite, HistoryRequest request)
        {
            var item = suite?.caseRuns?.SingleOrDefault(c => c.caseInstanceId == request.caseInstanceId);
            var summaries = item?.artifacts?.Where(a => a.kind == "summary").ToArray();
            return item != null && CaseHistoryIdentity(suite, item) == request.key && summaries?.Length == 1
                && summaries[0].path == request.path && summaries[0].bytes == request.bytes
                && summaries[0].sha256 == request.sha256 && item.summarySha256 == request.sha256
                && (request.recordReference == null ? summaries[0].referenceVersion == 0
                    : summaries[0].referenceVersion == 1 && summaries[0].offset == request.recordReference.offset
                        && summaries[0].recordId == request.recordReference.recordId && summaries[0].executionCommit == request.recordReference.executionCommit);
        }
        internal static HistoryRequest CreateHistoryRequest(FlowStepSuiteRun suite, FlowStepSuiteCaseResult item, string projectRoot, FlowPlan acceptedPlan = null)
        {
            if (suite == null || item == null || string.IsNullOrEmpty(suite.operationId) || string.IsNullOrEmpty(suite.suiteRunId)
                || string.IsNullOrEmpty(item.runId) || string.IsNullOrEmpty(item.caseInstanceId))
                throw new InvalidDataException("Historical Case identity is missing.");
            var declarations = (item.artifacts ?? Array.Empty<FlowReportArtifact>()).Where(a => a.kind == "summary").ToArray();
            if (declarations.Length != 1) throw new InvalidDataException("Historical Case must declare exactly one child summary.");
            var artifact = declarations[0];
            if (artifact.instanceId != item.caseInstanceId + "/" || string.IsNullOrEmpty(artifact.sha256)
                || artifact.sha256.Length != 64 || artifact.sha256.Any(c => !Uri.IsHexDigit(c))
                || artifact.sha256 != item.summarySha256 || artifact.bytes <= 0 || artifact.bytes > HistoryMaximumBytes)
                throw new InvalidDataException("Historical child summary identity, hash or bounded size is unverified.");
            var plan = suite.plan?.cases?.SingleOrDefault(c => c.caseInstanceId == item.caseInstanceId);
            // JsonUtility materializes a null legacy plan as an empty object in detached snapshots.
            // The accepted native plan determines this format; validate its hash and exact selection below.
            if (acceptedPlan != null)
            {
                if (acceptedPlan.PlanHash != suite.planHash
                    || !acceptedPlan.Suite.Selection.Any(row => row.SelectionId == item.rowId && row.CaseId == item.caseId))
                    throw new InvalidDataException("Historical Case does not match the accepted native plan.");
                var definition = acceptedPlan.Cases.Single(row => row.CaseId == item.caseId);
                var branches = new List<HistoryBranch>();
                var memberships = PublicGroupMembership(definition, acceptedPlan.SourceMapJson, branches);
                return new HistoryRequest {
                    key = CaseHistoryIdentity(suite, item), projectRoot = projectRoot, reportDirectory = item.reportDirectory,
                    path = artifact.path, relativePath = artifact.projectRelativePath, sha256 = artifact.sha256, bytes = artifact.bytes, recordReference = artifact.referenceVersion == 1 ? artifact : null,
                    operationId = suite.operationId, runId = item.runId, caseInstanceId = item.caseInstanceId,
                    planHash = acceptedPlan.PlanHash, native = true,
                    expectedOutcome = item.originalStatus == "NotRun" ? item.status : item.originalStatus,
                    parametersJson = acceptedPlan.Suite.Selection.Single(row => row.SelectionId == item.rowId && row.CaseId == item.caseId).InputsJson,
                    branches = branches.ToArray(),
                    publicGroups = memberships
                        .Where(pair => pair.Value.Length > 0).Select(pair => new PublicStepMembership { nodeId = pair.Key, groups = pair.Value }).ToArray(),
                    steps = PlanActions(definition.Normal).Select(action => new FlowStepItem { instanceId = action.NodeId, stepId = action.StepId, phase = "Normal", timeoutSeconds = action.TimeoutMs / 1000d })
                        .Concat(PlanActions(definition.Finally).Select(action => new FlowStepItem { instanceId = action.NodeId, stepId = action.StepId, phase = "Finally", timeoutSeconds = action.TimeoutMs / 1000d })).ToArray()
                };
            }
            if (plan?.plan?.steps == null || plan.caseId != item.caseId || plan.rowId != item.rowId)
                throw new InvalidDataException("Historical Case has no matching frozen plan.");
            return new HistoryRequest
            {
                key = CaseHistoryIdentity(suite, item), projectRoot = projectRoot, reportDirectory = item.reportDirectory,
                path = artifact.path, relativePath = artifact.projectRelativePath, sha256 = artifact.sha256, bytes = artifact.bytes, recordReference = artifact.referenceVersion == 1 ? artifact : null,
                operationId = suite.operationId, runId = item.runId, caseInstanceId = item.caseInstanceId,
                parametersJson = plan.parametersJson, planHash = plan.planHash, templateHash = plan.templateHash,
                expectedOutcome = item.originalStatus == "NotRun" ? item.status : item.originalStatus,
                steps = plan.plan.steps.Select(s => new FlowStepItem { instanceId = s.instanceId, stepId = s.stepId, phase = s.phase, timeoutSeconds = s.timeoutSeconds }).ToArray(),
            };
        }
        internal Task LoadHistoryAsync(FlowStepSuiteRun suite, FlowStepSuiteCaseResult item, string projectRoot, FlowPlan acceptedPlan = null) =>
            LoadHistoryCoreAsync(() => CreateHistoryRequest(suite, item, projectRoot, acceptedPlan), false);

        private Task LoadLastRunHistoryAsync(FlowLastRunRecord record, int timeoutMs) => LoadHistoryCoreAsync(() => {
            if (record.request == null || !HistoryDeclarationMatches(record.suite, record.request))
                throw new InvalidDataException("上次运行缺少匹配的报告声明，无法加载步骤详情。");
            if (record.request.operationId != record.suite.operationId || record.request.native && record.request.planHash != record.suite.planHash
                || record.request.steps == null || record.request.steps.Length > FlowStepSuiteLimits.MaximumSteps)
                throw new InvalidDataException("上次运行的计划、步骤或操作身份无效。");
            return record.request;
        }, true, timeoutMs);

        private async Task LoadHistoryCoreAsync(Func<HistoryRequest> createRequest, bool detached, int timeoutMs = 0)
        {
            if (timeoutMs == 0) timeoutMs = HistoryReadTimeoutMs;
            InvalidateHistory();
            _historyDetached = detached;
            long generation = _historyGeneration;
            var cancellation = new CancellationTokenSource();
            _historyCancellation = cancellation;
            Task<HistorySummary> pending = null;
            HistoryRequest request = null;
            bool observed = false;
            try
            {
                request = _historyRequest = createRequest();
                HistoryNotice = "正在只读核验历史 Case 报告…";
                Repaint();
                pending = ReadHistory(_historyRequest, cancellation.Token);
                if (pending == null) throw new InvalidOperationException("History reader returned no task.");
                var deadline = Task.Delay(timeoutMs, cancellation.Token);
                await Task.WhenAny(pending, deadline);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!pending.IsCompleted) throw new TimeoutException("历史报告读取超时；后台读取是否结束尚未确认。");
                observed = true;
                var result = await pending;
                if (generation != _historyGeneration || !detached && !HistoryDeclarationMatches(Latest?.suite, request)) return;
                if (result == null || result.runId != request.runId || result.operationId != request.operationId)
                    throw new InvalidDataException("历史报告读取结果的运行身份不匹配。");
                if (result.unavailable)
                {
                    HistoryUnavailable = true;
                    HistoryNotice = HistoryUnavailableNotice;
                    return;
                }
                if (detached) PrepareLastRunStepDisplay(request, result);
                History = result;
                SelectedHistoryStep = result.steps.FirstOrDefault(s => !string.IsNullOrEmpty(s.errorCode)
                    || s.outcome == "Failed" || s.outcome == "TimedOut")?.id ?? result.steps.FirstOrDefault()?.id ?? "";
                if (detached && !result.steps.Any(step => step.id == _selectedWorkspaceStep)) _selectedWorkspaceStep = "";
                HistoryNotice = "已核验声明的路径、大小、SHA256 和 Case / Run / Operation / Step 身份；仅供历史查看。";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (generation == _historyGeneration) HistoryNotice = "历史报告未验证：" + ex.Message;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun",
                    "读取或核验历史报告，runId=" + (request?.runId ?? "<unknown>") + "，path=" + (request?.path ?? "<unknown>"), ex);
            }
            finally
            {
                cancellation.Cancel();
                cancellation.Dispose();
                if (ReferenceEquals(_historyCancellation, cancellation)) _historyCancellation = null;
                // A timed-out or canceled read can finish later, but can never publish its stale result.
                if (pending != null && !observed) _ = ObserveDetachedHistoryRead(pending, request);
                if (this != null && generation == _historyGeneration) Repaint();
            }
        }
        private static async Task ObserveDetachedHistoryRead(Task<HistorySummary> task, HistoryRequest request)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { CodingRiver.UPilot.Logger.LogException(new InvalidDataException("历史报告在视图关闭或超时后读取失败，runId="
                + request?.runId + "，path=" + request?.path, ex)); }
        }

        internal static HistorySummary ReadHistoryFile(HistoryRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string root = Path.GetFullPath(request.projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path = ContainedHistoryPath(root, request.path);
            string expected = Path.Combine(ContainedHistoryPath(root, request.reportDirectory), "summary.json");
            string compact = Path.Combine(ContainedHistoryPath(root, request.reportDirectory), "evidence", "summary-" + request.sha256 + ".json");
            bool streamRecord = request.recordReference?.referenceVersion == 1;
            if ((!streamRecord && !string.Equals(path, expected, HistoryPathComparison) && !string.Equals(path, compact, HistoryPathComparison))
                || !string.Equals(path, ContainedHistoryPath(root, request.relativePath), HistoryPathComparison))
                throw new InvalidDataException("Historical summary path does not match the declared Case directory.");
            // Retained pointers can outlive report retention. Absence is not verified report evidence.
            string resolved = streamRecord ? FlowExecutionService.ResolveFlowReportPath(request.recordReference) : path;
            if (!File.Exists(resolved) && !Directory.Exists(resolved))
                return new HistorySummary { runId = request.runId, operationId = request.operationId,
                    unavailable = true, steps = Array.Empty<FlowReportCase>() };
            CheckHistoryRegularPath(root, resolved);
            var before = new FileInfo(resolved);
            long modified = before.LastWriteTimeUtc.Ticks;
            byte[] bytes;
            if (streamRecord)
            {
                var reference = request.recordReference;
                if (reference.path != path || reference.projectRelativePath != request.relativePath
                    || reference.bytes != request.bytes || reference.sha256 != request.sha256
                    || reference.runId != request.runId || reference.recordType != "caseResult")
                    throw new InvalidDataException("Historical record identity differs from its declaration.");
                bytes = new UTF8Encoding(false, true).GetBytes(FlowExecutionService.ReadFlowReportRecordValue(reference, token.ThrowIfCancellationRequested));
            }
            else using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length != request.bytes || stream.Length <= 0 || stream.Length > HistoryMaximumBytes)
                    throw new InvalidDataException("Historical summary size differs from its declaration.");
                bytes = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int count = stream.Read(bytes, offset, Math.Min(65536, bytes.Length - offset));
                    if (count == 0) throw new EndOfStreamException("Historical summary changed during reading.");
                    offset += count;
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("Historical summary grew during reading.");
                using var hash = SHA256.Create();
                string digest = string.Concat(hash.ComputeHash(bytes).Select(b => b.ToString("x2")));
                if (digest != request.sha256) throw new InvalidDataException("Historical summary SHA256 differs from its declaration.");
                before.Refresh();
                CheckHistoryRegularPath(root, path);
                if (!before.Exists || before.Length != bytes.Length || before.LastWriteTimeUtc.Ticks != modified)
                    throw new IOException("Historical summary changed during verification.");
            }
            token.ThrowIfCancellationRequested();
            string json = new UTF8Encoding(false, true).GetString(bytes);
            if (json.Length > 0 && json[0] == '\uFEFF') json = json.Substring(1);
            FlowStepJsonCodec.ValidateArtifactJson(json);
            XElement document = FlowStepJsonCodec.ParseObject(json);
            if (HistoryLong(document, "version") != 1 || HistoryString(document, "runId") != request.runId
                || HistoryString(document, "operationId") != request.operationId)
                throw new InvalidDataException("Historical summary Run / Operation identity differs from the selected Case.");
            var rows = FlowSchemaApi.Property(document, "cases");
            if (rows == null || (string)rows.Attribute("type") != "array")
                throw new InvalidDataException("Historical summary has no Step rows.");
            var nodes = rows.Elements().Take(FlowStepSuiteLimits.MaximumSteps + 1).ToArray();
            if ((!request.native && nodes.Length != request.steps.Length) || nodes.Length > FlowStepSuiteLimits.MaximumSteps)
                throw new InvalidDataException("Historical summary Step membership differs from its frozen plan.");
            var result = new HistorySummary { runId = request.runId, operationId = request.operationId,
                outcome = HistoryString(document, "outcome"), steps = new FlowReportCase[nodes.Length] };
            if (!string.IsNullOrEmpty(request.expectedOutcome) && result.outcome != request.expectedOutcome)
                throw new InvalidDataException("历史报告的原始结果与所选运行摘要不一致。");
            var instanceIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < nodes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var node = nodes[i];
                FlowStepJsonCodec.RequireType(node, "object");
                var row = new FlowReportCase();
                // Pure managed projection of the declared report DTO; absent legacy evidence remains null.
                foreach (var field in typeof(FlowReportCase).GetFields())
                {
                    var value = FlowSchemaApi.Property(node, field.Name);
                    if (value == null || (string)value.Attribute("type") == "null") continue;
                    if (field.FieldType == typeof(string)) field.SetValue(row, HistoryString(node, field.Name));
                    else if (field.FieldType == typeof(long)) field.SetValue(row, HistoryLong(node, field.Name));
                    else if (field.FieldType == typeof(bool))
                    { FlowStepJsonCodec.RequireType(value, "boolean"); field.SetValue(row, value.Value == "true"); }
                }
                bool matches = request.native
                    ? IsNativeHistoryRow(request, row) && instanceIds.Add(row.id)
                    : row.id == request.steps[i].instanceId && row.stepId == request.steps[i].stepId && row.phaseId == request.steps[i].phase;
                if (!matches)
                    throw new InvalidDataException("Historical summary Step identity differs from its frozen plan.");
                result.steps[i] = row;
            }
            var predicates = FlowSchemaApi.Property(document, "evaluatedPredicateNodeIds");
            if ((string)predicates?.Attribute("type") == "array")
                result.evaluatedPredicates = new HashSet<string>(predicates.Elements().Select(value => value.Value), StringComparer.Ordinal);
            result.prepareDetails = (FlowSchemaApi.Property(document, "prepare")?.Elements() ?? Enumerable.Empty<XElement>()).Select(item => new HistoryPreparation {
                sequenceId = HistoryString(item, "sequenceId"),
                description = "命中=" + (HistoryString(item, "matchedNodeId") == "" ? "无" : HistoryString(item, "matchedNodeId"))
                + " → " + HistoryString(item, "entryNodeId")
                + "; 省略=" + string.Join(", ", FlowSchemaApi.Property(item, "skipped")?.Elements().Select(value => value.Value) ?? Enumerable.Empty<string>())
                + "; 未检查=" + string.Join(", ", FlowSchemaApi.Property(item, "notChecked")?.Elements().Select(value => value.Value) ?? Enumerable.Empty<string>()) }).ToArray();
            result.prepare = result.prepareDetails.Select(item => item.sequenceId + ": " + item.description).ToArray();
            token.ThrowIfCancellationRequested();
            return result;
        }
        private static bool IsNativeHistoryRow(HistoryRequest request, FlowReportCase row)
        {
            string prefix = request.runId + "/";
            return row.id != null && row.id.StartsWith(prefix, StringComparison.Ordinal)
                && long.TryParse(row.id.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) && ordinal >= 0
                && request.steps.Any(step => step.instanceId == row.nodeId && step.stepId == row.stepId && step.phase == row.phaseId);
        }
        private static StringComparison HistoryPathComparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static string ContainedHistoryPath(string root, string requested)
        {
            if (string.IsNullOrWhiteSpace(requested)) throw new InvalidDataException("Historical artifact path is missing.");
            string path = Path.GetFullPath(Path.IsPathRooted(requested) ? requested : Path.Combine(root, requested));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, HistoryPathComparison))
                throw new InvalidDataException("Historical artifact is outside the current project.");
            return path;
        }
        private static void CheckHistoryRegularPath(string root, string path)
        {
            for (string current = path; !string.Equals(current, root, HistoryPathComparison); current = Path.GetDirectoryName(current))
            {
                if (string.IsNullOrEmpty(current)) throw new IOException("Historical artifact has no project root.");
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || current == path && (attributes & FileAttributes.Directory) != 0)
                    throw new IOException("Historical artifact must be a regular file without symbolic links or junctions.");
            }
        }
        private static string HistoryString(XElement root, string name)
        {
            var node = FlowSchemaApi.Property(root, name);
            if (node == null || (string)node.Attribute("type") == "null") return null;
            FlowStepJsonCodec.RequireType(node, "string");
            return node.Value;
        }
        private static long HistoryLong(XElement root, string name)
        {
            var node = FlowSchemaApi.Property(root, name);
            if (node == null) return 0;
            FlowStepJsonCodec.RequireType(node, "number");
            return long.Parse(node.Value, CultureInfo.InvariantCulture);
        }

        internal void SelectHistoryStep(string id)
        {
            if (History?.steps.Any(s => s.id == id) == true) SelectedHistoryStep = _selectedWorkspaceStep = id;
        }
        private void DrawStepEvidence(string checkpoint, string inputs, string sources)
        {
            if (_evidenceCheckpoint != checkpoint)
            {
                _evidenceCheckpoint = checkpoint;
                _evidenceRoot = null;
                if (!string.IsNullOrWhiteSpace(checkpoint) && checkpoint.Length <= 65536)
                    try { _evidenceRoot = FlowStepJsonCodec.ParseObject(checkpoint); }
                    catch (FormatException ex) { CodingRiver.UPilot.Logger.LogException(new InvalidDataException("Step checkpoint evidence could not be read.", ex)); }
            }
            DrawEvidenceValue("期望值（checkpoint）", EvidenceProperty(_evidenceRoot, "expected"));
            DrawEvidenceValue("实际值（checkpoint）", EvidenceProperty(_evidenceRoot, "actual"));
            DrawEvidenceValue("冻结输入", inputs);
            DrawEvidenceValue("输入来源", sources);
            if (SuiteFoldout("evidence:checkpoint", "原始 checkpoint")) DrawEvidenceValue("Checkpoint", checkpoint);
        }
        internal static string EvidenceProperty(XElement root, string name)
        {
            var value = FlowSchemaApi.Property(root, name);
            return value == null || (string)value.Attribute("type") == "null" ? "未知（未记录观察证据）"
                : FlowStepJsonCodec.WriteJson(new XElement("root", new XAttribute("type", (string)value.Attribute("type")), value.Nodes()));
        }
        private void DrawEvidenceValue(string label, string value)
        {
            string text = Recorded(value);
            if (text.Length > EvidenceDisplayCharacters) text = text.Substring(0, EvidenceDisplayCharacters) + "\n…显示已截断，请查看原始报告。";
            EditorGUILayout.LabelField(label, EditorStyles.boldLabel);
            EditorGUILayout.SelectableLabel(text, EditorStyles.textArea, GUILayout.Height(EditorGUIUtility.singleLineHeight * 3));
            Observe(label, text);
        }
    }
}
