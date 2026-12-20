using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>执行器独占的增量日志。写入完成后接纳内存草稿，恢复时才读取日志。</summary>
    internal sealed class FlowExecutionJournal
    {
        internal const int Format = 5;
        internal static bool IsJournal(int format) => format == 4 || format == 5;
        internal const string FileName = "journal.jsonl";
        internal const string LegacyFileName = "execution-checkpoint.jsonl";
        internal const string PlanFileName = "plan.json";
        private readonly int _format;
        private string PlanName => _format == 4 ? "execution-plan.json" : PlanFileName;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly string _path;
        private readonly Dictionary<string, XElement> _entities = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _outputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _resources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, object> _objects = new(StringComparer.Ordinal);
        private long _sequence;

        private readonly FlowReportStream _reports;
        internal FlowExecutionJournal(string directory, int format = Format) : this(directory, format, new FlowReportStream()) { }
        internal FlowExecutionJournal(string directory, int format, FlowReportStream reports)
        { _reports = reports; _format = format; _path = Path.Combine(directory, format == 4 ? LegacyFileName : FileName); }
        internal string PathName => _path;

        internal static bool IsPointer(string json)
        {
            if (json == null || !json.Contains("\"journal\"")) return false;
            var root = Parse(json);
            return (Value(root, "storageFormatVersion") == "4" || Value(root, "storageFormatVersion") == "5") && Property(root, "journal") != null;
        }

        internal sealed class Pending
        {
            internal byte[] Bytes;
            internal long Sequence;
            internal FlowSuiteCheckpointV2 Parent;
            internal List<(string id, XElement value, object source)> Entities = new();
            internal Dictionary<string, long> Outputs = new();
            internal Dictionary<string, string> Resources = new();
            internal List<(string id, string json)> ResourceEvents = new();
        }

        internal Pending Prepare(FlowSuiteCheckpointV2 parent, Action guard)
        {
            guard();
            var pending = new Pending { Sequence = parent.revision, Parent = parent };
            var updates = new List<XElement>();
            void Entity(string id, string node, object source, XElement value)
            {
                if (source != null && _objects.TryGetValue(id, out var priorObject) && ReferenceEquals(priorObject, source)) return;
                _entities.TryGetValue(id, out var before);
                var delta = Object(("id", Text(id)));
                if (before == null) Set(delta, "node", Text(node));
                foreach (var field in value.Elements())
                {
                    string name = FlowJsonSchema.Name(field);
                    if (before == null && Empty(field)) continue;
                    if (name == "data" && Property(before, name) is XElement priorData)
                    {
                        var changed = Object();
                        foreach (var item in field.Elements())
                            if (!XNode.DeepEquals(item, Property(priorData, FlowJsonSchema.Name(item)))) Set(changed, FlowJsonSchema.Name(item), item);
                        var removed = priorData.Elements().Select(FlowJsonSchema.Name).Where(key => Property(field, key) == null).ToArray();
                        if (changed.HasElements) Set(delta, "data", changed);
                        if (removed.Length > 0) Set(delta, "removeData", Array(removed.Select(Text)));
                    }
                    else if (!XNode.DeepEquals(field, Property(before, name))) Set(delta, name, field);
                }
                if (before != null)
                    foreach (var field in before.Elements())
                        if (Property(value, FlowJsonSchema.Name(field)) == null)
                            Set(delta, FlowJsonSchema.Name(field), Text(null));
                if (delta.Elements().Count() > 1)
                {
                    updates.Add(delta);
                    pending.Entities.Add((id, value, source));
                }
            }
            string Resource(string id, object value)
            {
                string json = Json(value);
                if (_resources.TryGetValue(id, out var previous) && previous == json)
                    return id;
                pending.ResourceEvents.Add((id, json)); pending.Resources[id] = json;
                return id;
            }
            var suite = parent.suite;
            var suiteValue = Fields(suite, "version budgetPolicyVersion acceptanceSnapshotContractVersion acceptanceSnapshotOutcome acceptanceSnapshot suiteRunId operationId serviceLifecycleId editorIdentity planHash plan caseRuns startedAtUtcMs deadlineUtcMs storageWorkPending storagePhase storageCommitId persistenceOutcome artifacts");
            Set(suiteValue, "pause", Encode(parent.pause));
            Set(suiteValue, "active", Text(parent.activeChild?.header.runId));
            Set(suiteValue, "phaseProtocol", Number(parent.phaseProtocolVersion));
            if (suite.artifacts?.Length > 0)
                Set(suiteValue, "reportRef", Text(Resource(suite.suiteRunId + "/report", Object(("artifacts", Encode(FlowRunOutput.Slim(parent) ? suite.artifacts.Where(a => string.IsNullOrEmpty(a.instanceId)).ToArray() : suite.artifacts))))));
            Entity(suite.suiteRunId, "$suite", null, suiteValue);
            foreach (var row in suite.caseRuns)
            {
                var selection = Fields(row, "runId summarySha256 artifacts");
                if (row.artifacts?.Length > 0 || !string.IsNullOrEmpty(row.summarySha256))
                    Set(selection, "reportRef", Text(Resource(row.runId + "/result", Fields(row, "", name => name == "artifacts" || name == "summarySha256"))));
                Entity(row.runId + "/selection", "$selection", row, selection);
            }
            if (parent.fixtureGroups != null)
                foreach (var group in parent.fixtureGroups)
                {
                    var value = Fields(group, "runtime");
                    if (group.runtime != null) Set(value, "resourceRef", Text(Resource("fixture/" + group.groupId, group.runtime)));
                    Entity("fixture/" + group.groupId, "$fixture", group, value);
                }
            var child = parent.activeChild;
            if (child != null)
            {
                var run = child.header;
                var value = Fields(run, "version runId operationId editorIdentity serviceLifecycleId planHash plan steps inputBindings gizmosState captureSessionId captureOwned captureStartIntent captureStopVerified captureStartSequence captureEndSequence snapshots registeredArtifacts artifacts intervals intervalStartSequence logSummary reportCommitJson sharedCheckpointJson");
                Set(value, "data", Parse(run.sharedCheckpointJson));
                Set(value, "control", Fields(child.control, "planHash runId"));
                Set(value, "prepare", Encode(child.prepareSelections));
                var resourceState = Object(("receipts", Encode(child.resourceReceipts)),
                    ("capture", Fields(run, "", name => name.StartsWith("capture", StringComparison.Ordinal))),
                    ("gizmos", Encode(run.gizmosState)), ("snapshots", Encode(run.snapshots)));
                Set(value, "resourceRef", Text(Resource(run.runId, resourceState)));
                // 报告数据保留在原证据文件；普通步骤不重复写入已结束的日志区间和报告。
                var evidence = Object(("intervals", Encode(run.intervals)), ("intervalStartSequence", Number(run.intervalStartSequence)),
                    ("registeredArtifacts", Encode(run.registeredArtifacts)), ("artifacts", Encode(run.artifacts)),
                    ("logSummary", Encode(run.logSummary)), ("consolePolicyJson", Text(child.consolePolicyJson)));
                if (_format >= 5 && !string.IsNullOrEmpty(run.reportCommitJson))
                {
                    // Persist each frozen draft before its first receipt. Later resource rows
                    // reuse its identity even when their other evidence has changed.
                    string draft = ReportDraftId(run.runId, run.reportCommitJson);
                    if (!_resources.ContainsKey(draft)) Resource(draft, Object(("json", Text(run.reportCommitJson))));
                    Set(evidence, "reportDraftRef", Text(draft));
                }
                else Set(evidence, "reportCommitJson", Text(run.reportCommitJson));
                Set(value, "reportRef", Text(Resource(run.runId + "/evidence", evidence)));
                Entity(run.runId, "$case", null, value);
                for (int i = 0; i < run.steps.Count; i++)
                {
                    var record = run.steps[i];
                    if (_objects.TryGetValue(record.instanceId, out var prior) && ReferenceEquals(prior, record)) continue;
                    var occurrence = child.occurrences[i];
                    var step = Fields(record, "instanceId typeIdentity checkpointJson inputsFrozen boundInputsJson boundInputSourcesJson boundInputsSha256 boundInputSourcesSha256 pendingOutputsJson outputsJson outputsSha256 outputsCommitted gizmosEnableAttempted gizmosCloseAttempted gizmosWindowIds");
                    Set(step, "parent", Text(occurrence.parentActivationId));
                    Set(step, "phase", Text(occurrence.phase));
                    if (occurrence.loopAncestry?.Length > 0) Set(step, "iterations", Encode(occurrence.loopAncestry));
                    Set(step, "data", Parse(record.checkpointJson));
                    if (record.inputsFrozen) Set(step, "inputs", Parse(record.boundInputsJson));
                    Set(step, "action", Fields(child.actionRuntime[i], "recordIndex occurrenceId"));
                    if (record.pendingOutputsJson != "{}" || record.outputsCommitted)
                    {
                        var output = Parse(record.pendingOutputsJson);
                        Set(step, "output", output);
                        _entities.TryGetValue(record.instanceId, out var priorStep);
                        long outputSequence = _outputs.TryGetValue(record.instanceId, out long sequence) ? sequence : pending.Sequence;
                        if (!XNode.DeepEquals(Property(priorStep, "output"), Property(step, "output"))) outputSequence = pending.Sequence;
                        pending.Outputs[record.instanceId] = outputSequence;
                        if (record.outputsCommitted) Set(step, "outputRef", Number(outputSequence));
                    }
                    if (record.gizmosEnableAttempted || record.gizmosCloseAttempted || record.gizmosWindowIds.Length != 0)
                        Set(step, "resourceRef", Text(Resource(record.instanceId,
                            Fields(record, "", name => name.StartsWith("gizmos", StringComparison.Ordinal)))));
                    Entity(record.instanceId, occurrence.nodeId, record, step);
                }
                foreach (var decision in child.predicateDecisions)
                {
                    var decisionValue = Fields(decision, "operands value known requestId");
                    if (decision.known) Set(decisionValue, "decision", Boolean(decision.value));
                    Entity(decision.requestId, "$decision", decision, decisionValue);
                }
                foreach (var phase in child.phaseReceipts)
                    Entity(phase.ticketId, "$action", phase, Fields(phase, "ticketId recordIndex"));
            }
            var line = Object(("seq", Number(pending.Sequence)), ("updates", Array(updates)));
            pending.Bytes = Utf8.GetBytes(FlowCanonicalJson.Write(line) + "\n");
            guard(); return pending;
        }

        internal void Append(Pending pending, string routingPath, Action guard)
        {
            guard();
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            if (_sequence == 0)
            {
                var parent = pending.Parent; var suite = parent.suite; var plan = parent.acceptedPlan;
                WriteNew(Path.Combine(Path.GetDirectoryName(_path), PlanName), Utf8.GetBytes(FlowCanonicalJson.Write(
                    Object(("plan", Parse(plan.canonicalJson)), ("source", Parse(plan.sourceJson)),
                        ("sourceMap", Parse(plan.sourceMapJson)), ("settings", plan.executionSettingsJson == null ? Text(null) : Parse(plan.executionSettingsJson))))), guard);
                var header = Object(("version", Number(1)), ("runId", Text(suite.suiteRunId)),
                    ("operationId", Text(suite.operationId)), ("serviceLifecycleId", Text(suite.serviceLifecycleId)),
                    ("editorIdentity", Text(suite.editorIdentity)), ("plan", Text(PlanName)),
                    ("startedAtUtcMs", Number(suite.startedAtUtcMs)), ("deadlineUtcMs", Number(suite.deadlineUtcMs)));
                WriteNew(_path, Utf8.GetBytes(FlowCanonicalJson.Write(header) + "\n"), guard);
                if (_format >= 5)
                {
                    var reportHeader = Object(("operationId", Text(suite.operationId)), ("planHash", Text(suite.planHash)),
                        ("execution", Text("execution/" + suite.suiteRunId + "/journal.jsonl")));
                    var settings = Parse(plan.executionSettingsJson ?? "{}");
                    if (Property(settings, "flowReportBatchId") != null)
                    {
                        Set(reportHeader, "title", Text(String(settings, "flowReportTitle")));
                        Set(reportHeader, "ordinal", Number(Integer(settings, "flowReportOrdinal")));
                    }
                    _reports.Append(parent, "suiteHeader", "suiteHeader", "", FlowCanonicalJson.Write(reportHeader), parent.suite.reportDirectory, guard);
                }
                // 生命周期路由仅在接纳新计划时更新；不在每一步复制整份状态。
                Directory.CreateDirectory(Path.GetDirectoryName(routingPath));
                File.WriteAllText(routingPath, Pointer(parent, 0), Utf8);
            }
            if (_format >= 5) FlowResourceEventStore.AppendCombined(Path.GetDirectoryName(_path), pending.Sequence, pending.ResourceEvents, guard);
            else foreach (var item in pending.ResourceEvents)
                FlowResourceEventStore.Append(Path.GetDirectoryName(_path), item.id, pending.Sequence, item.json, guard);
            guard();
            using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
            { stream.Write(pending.Bytes, 0, pending.Bytes.Length); stream.Flush(true); }
            // 到这里实际写入和 Flush 已返回；无需回读、哈希或再次解码。
            guard();
            foreach (var entity in pending.Entities) { _entities[entity.id] = entity.value; _objects[entity.id] = entity.source; }
            foreach (var pair in pending.Outputs) _outputs[pair.Key] = pair.Value;
            foreach (var pair in pending.Resources) _resources[pair.Key] = pair.Value;
            _sequence = pending.Sequence;
        }

        internal static string Pointer(FlowSuiteCheckpointV2 parent, long sequence) => FlowCanonicalJson.Write(Object(
            ("storageFormatVersion", Number(parent.storageFormatVersion)), ("journal", Text(Path.Combine(FlowRunOutput.ExecutionDirectory(parent), parent.storageFormatVersion == 4 ? LegacyFileName : FileName))),
            ("seq", Number(sequence)), ("suite", Object(("suiteRunId", Text(parent.suite.suiteRunId)), ("operationId", Text(parent.suite.operationId))))));

        internal static FlowSuiteCheckpointV2 Read(string pointer, Action guard)
        {
            var route = Parse(pointer);
            string path = String(route, "journal"); long limit = Integer(route, "seq");
            var entities = new Dictionary<string, XElement>(StringComparer.Ordinal);
            XElement header = null; long sequence = 0;
            foreach (string line in File.ReadLines(path, Utf8))
            {
                guard();
                if (header == null) { header = Parse(line); continue; }
                var record = Parse(line); long current = Integer(record, "seq");
                if (limit > 0 && current > limit) break;
                sequence = current;
                foreach (var update in Items(record, "updates"))
                {
                    string id = String(update, "id");
                    if (!entities.TryGetValue(id, out var entity)) entities.Add(id, entity = Object());
                    foreach (var field in update.Elements())
                    {
                        string name = FlowJsonSchema.Name(field);
                        if (name == "data")
                        {
                            var data = Property(entity, "data") ?? Object();
                            foreach (var item in field.Elements()) Set(data, FlowJsonSchema.Name(item), item);
                            Set(entity, "data", data);
                        }
                        else if (name == "removeData")
                        { foreach (var key in field.Elements()) Property(Property(entity, "data"), key.Value)?.Remove(); }
                        else Set(entity, name, field);
                    }
                }
            }
            if (header == null || sequence == 0) throw new InvalidDataException("FLOW_JOURNAL_INCOMPLETE");
            string directory = Path.GetDirectoryName(path);
            int format = (int)Integer(route, "storageFormatVersion");
            var combined = format >= 5 ? FlowResourceEventStore.ReadCombined(directory, sequence, guard) : null;
            string ReadResource(string id) => combined == null ? FlowResourceEventStore.Read(directory, id, sequence, guard)
                : combined.TryGetValue(id, out var value) ? value : throw new InvalidDataException("FLOW_RESOURCE_REFERENCE_UNRESOLVED: " + id);
            var savedPlan = Parse(File.ReadAllText(Path.Combine(directory, String(header, "plan")), Utf8));
            string canonical = FlowCanonicalJson.Write(Property(savedPlan, "plan"));
            // PlanHash 仅供现有公开 API 的计划身份使用，不与任何存储摘要比较。
            var accepted = new FlowAcceptedPlanCheckpoint { canonicalJson = canonical, hashFormat = FlowCanonicalJson.Format,
                sha256 = FlowCanonicalJson.Hash(canonical), sourceJson = FlowCanonicalJson.Write(Property(savedPlan, "source")),
                sourceMapJson = FlowCanonicalJson.Write(Property(savedPlan, "sourceMap")),
                executionSettingsJson = Kind(Property(savedPlan, "settings")) == "null" ? null : FlowCanonicalJson.Write(Property(savedPlan, "settings")) };
            string suiteId = String(header, "runId"); var suiteEntity = entities[suiteId];
            var suite = Decode<FlowStepSuiteRun>(suiteEntity);
            suite.version = 2; suite.budgetPolicyVersion = 1; suite.suiteRunId = suiteId;
            suite.operationId = String(header, "operationId"); suite.serviceLifecycleId = String(header, "serviceLifecycleId");
            suite.editorIdentity = String(header, "editorIdentity"); suite.planHash = accepted.sha256;
            suite.startedAtUtcMs = Integer(header, "startedAtUtcMs"); suite.deadlineUtcMs = Integer(header, "deadlineUtcMs");
            suite.storageCommitId = CommitId(suiteId, sequence); suite.persistenceOutcome = "Verified";
            void RestoreReport(object target, XElement entity)
            {
                string reference = Value(entity, "reportRef");
                if (!string.IsNullOrEmpty(reference)) Apply(target, Parse(ReadResource(reference)));
            }
            RestoreReport(suite, suiteEntity);
            suite.caseRuns = entities.Values.Where(e => Value(e, "node") == "$selection").Select(e => {
                var row = Decode<FlowStepSuiteCaseResult>(e); row.runId = String(e, "id").Replace("/selection", "");
                RestoreReport(row, e); return row;
            }).ToArray();
            var parent = new FlowSuiteCheckpointV2 { storageFormatVersion = format, revision = sequence,
                commitId = suite.storageCommitId, suite = suite, acceptedPlan = accepted,
                phaseProtocolVersion = (int)Integer(suiteEntity, "phaseProtocol"), pause = Decode<FlowPauseCheckpoint>(Property(suiteEntity, "pause")) };
            if (Property(suiteEntity, "reportRef") != null && FlowRunOutput.Slim(parent))
                suite.artifacts = suite.caseRuns.SelectMany(row => row.artifacts ?? System.Array.Empty<FlowReportArtifact>())
                    .Concat(suite.artifacts ?? System.Array.Empty<FlowReportArtifact>()).ToArray();
            parent.fixtureGroups = entities.Values.Where(e => Value(e, "node") == "$fixture").Select(e => {
                var group = Decode<FlowFixtureGroupCheckpoint>(e);
                group.runtime = Decode<FlowFixtureRuntimeCheckpoint>(Parse(ReadResource(String(e, "resourceRef"))));
                return group;
            }).ToArray();
            if (parent.fixtureGroups.Length == 0) parent.fixtureGroups = null;
            else suite.budgetPolicyVersion = FlowFixtureGroup.RuntimeBudgetPolicyVersion;
            string active = Value(suiteEntity, "active");
            if (!string.IsNullOrEmpty(active)) parent.activeChild = RestoreChild(parent, entities, active, ReadResource, guard);
            guard(); return parent;
        }

        private static FlowRunCheckpointV2 RestoreChild(FlowSuiteCheckpointV2 parent, Dictionary<string, XElement> entities,
            string id, Func<string, string> ReadResource, Action guard)
        {
            var value = entities[id]; var run = Decode<FlowStepRun>(value); var suite = parent.suite;
            run.version = 2; run.runId = id; run.operationId = suite.operationId; run.serviceLifecycleId = suite.serviceLifecycleId;
            run.editorIdentity = suite.editorIdentity; run.planHash = suite.planHash; run.sharedCheckpointJson = JsonProperty(value, "data", "{}");
            var child = new FlowRunCheckpointV2 { storageFormatVersion = parent.storageFormatVersion, header = run, commitId = parent.commitId,
                parentRevision = parent.revision, parentSuiteRunId = suite.suiteRunId, identityPrefix = id + "/", planHash = suite.planHash,
                control = Decode<FlowControlCheckpoint>(Property(value, "control")) };
            child.control.planHash = suite.planHash; child.control.runId = id;
            if (Property(value, "prepare") is XElement prepare)
                child.prepareSelections = (FlowPrepareSelection[])Decode(prepare, typeof(FlowPrepareSelection[]));
            var resource = Parse(ReadResource(String(value, "resourceRef")));
            Apply(run, Property(resource, "capture")); run.gizmosState = (FlowGizmosState)Decode(Property(resource, "gizmos"), typeof(FlowGizmosState));
            run.snapshots = (List<FlowSnapshotRecord>)Decode(Property(resource, "snapshots"), typeof(List<FlowSnapshotRecord>));
            child.resourceReceipts = (FlowResourceCheckpoint[])Decode(Property(resource, "receipts"), typeof(FlowResourceCheckpoint[]));
            var evidence = Parse(ReadResource(String(value, "reportRef")));
            Apply(run, evidence); child.consolePolicyJson = Value(evidence, "consolePolicyJson") ?? "";
            if (Property(evidence, "reportDraftRef") != null)
            {
                string draftId = String(evidence, "reportDraftRef");
                if (Property(evidence, "reportCommitJson") != null || !draftId.StartsWith(id + "/report-draft/", StringComparison.Ordinal))
                    throw new InvalidDataException("FLOW_JOURNAL_REPORT_DRAFT_INVALID");
                string body = String(Parse(ReadResource(draftId)), "json");
                if (string.IsNullOrEmpty(body) || draftId != ReportDraftId(id, body))
                    throw new InvalidDataException("FLOW_JOURNAL_REPORT_DRAFT_INVALID");
                run.reportCommitJson = body;
            }
            var occurrences = new List<FlowOccurrenceCheckpoint>(); var runtime = new List<FlowActionRuntimeCheckpoint>();
            var decoded = new FlowCompiledPlanReader().ReadTrusted(parent.acceptedPlan);
            if (!decoded.Ok) throw new InvalidDataException("FLOW_JOURNAL_PLAN_INVALID", decoded.Exception);
            var nodes = new Dictionary<string, FlowAction>(StringComparer.Ordinal);
            void Walk(FlowNode node)
            {
                if (node is FlowAction action) nodes[action.NodeId] = action;
                if (node is FlowSequence sequenceNode) foreach (var next in sequenceNode.Children) Walk(next);
                if (node is FlowIf branch) { if (branch.Then != null) Walk(branch.Then); if (branch.Else != null) Walk(branch.Else); }
                if (node is FlowBoundedLoop loop) { if (loop.Probe != null) Walk(loop.Probe); if (loop.Body != null) Walk(loop.Body); }
            }
            foreach (var definition in decoded.Plan.Cases) { Walk(definition.Normal); Walk(definition.Finally); }
            foreach (var step in entities.Values.Where(e => String(e, "id").StartsWith(id + "/", StringComparison.Ordinal)
                && Value(e, "node") != null && !Value(e, "node").StartsWith("$", StringComparison.Ordinal)))
            {
                var record = Decode<FlowStepRecord>(step); record.instanceId = String(step, "id");
                var action = nodes[String(step, "node")]; record.typeIdentity = action.TypeIdentity;
                record.checkpointJson = JsonProperty(step, "data", "{}"); record.inputsFrozen = Property(step, "inputs") != null;
                record.boundInputsJson = JsonProperty(step, "inputs", "{}");
                record.pendingOutputsJson = JsonProperty(step, "output", "{}");
                record.outputsCommitted = Property(step, "outputRef") != null && Kind(Property(step, "outputRef")) != "null";
                if (record.outputsCommitted) record.outputsJson = record.pendingOutputsJson;
                if (Property(step, "resourceRef") != null) Apply(record, Parse(ReadResource(String(step, "resourceRef"))));
                int index = run.steps.Count; run.steps.Add(record);
                occurrences.Add(new FlowOccurrenceCheckpoint { recordIndex = index, occurrenceId = record.instanceId,
                    nodeId = action.NodeId, parentActivationId = Value(step, "parent"), phase = Value(step, "phase"), implementationRevision = action.ImplementationRevision,
                    loopAncestry = Property(step, "iterations") == null ? System.Array.Empty<FlowLoopCoordinateCheckpoint>()
                        : (FlowLoopCoordinateCheckpoint[])Decode(Property(step, "iterations"), typeof(FlowLoopCoordinateCheckpoint[])) });
                var state = Decode<FlowActionRuntimeCheckpoint>(Property(step, "action")); state.recordIndex = index; state.occurrenceId = record.instanceId; runtime.Add(state);
            }
            child.occurrences = occurrences.ToArray(); child.actionRuntime = runtime.ToArray();
            child.predicateDecisions = entities.Values.Where(e => Value(e, "node") == "$decision" && String(e, "id").StartsWith(id + "/", StringComparison.Ordinal)).Select(e => {
                var decision = Decode<FlowPredicateDecisionCheckpoint>(e); decision.requestId = String(e, "id");
                decision.known = Property(e, "decision") != null; decision.value = decision.known && Bool(e, "decision");
                decision.operands = System.Array.Empty<FlowPredicateOperandCheckpoint>(); return decision;
            }).ToArray();
            child.phaseReceipts = entities.Values.Where(e => Value(e, "node") == "$action" && String(e, "id").StartsWith(id + "/", StringComparison.Ordinal)).Select(e => {
                var phase = Decode<FlowPhaseCheckpoint>(e); phase.ticketId = String(e, "id"); phase.recordIndex = run.steps.FindIndex(s => s.instanceId == phase.occurrenceId); return phase;
            }).ToArray();
            return child;
        }

        private static string ReportDraftId(string runId, string body) => runId + "/report-draft/" + FlowCanonicalJson.Hash(body);

        internal void Resume(FlowSuiteCheckpointV2 parent, Action guard)
        {
            // Format 5 may contain older inline evidence. Only actual durable rows
            // may suppress a later draft append, never a synthesized recovery snapshot.
            if (_format >= 5)
                foreach (var row in FlowResourceEventStore.ReadCombined(Path.GetDirectoryName(_path), parent.revision, guard))
                    _resources[row.Key] = row.Value;
            var snapshot = Prepare(parent, guard);
            foreach (var item in snapshot.Entities) { _entities[item.id] = item.value; _objects[item.id] = item.source; }
            if (_format < 5)
                foreach (var item in snapshot.Resources) _resources[item.Key] = item.Value;
            foreach (var item in snapshot.Outputs) _outputs[item.Key] = item.Value;
            // A pending output may precede Reload by several commits. Retain its original
            // line identity rather than treating the recovery snapshot as a new output.
            foreach (var line in File.ReadLines(_path, Utf8).Skip(1))
            {
                guard(); var record = Parse(line); long sequence = Integer(record, "seq");
                if (sequence > parent.revision) break;
                foreach (var update in Items(record, "updates"))
                    if (Property(update, "output") != null) _outputs[String(update, "id")] = sequence;
            }
            foreach (var item in _outputs)
                if (_entities.TryGetValue(item.Key, out var entity) && Property(entity, "outputRef") != null)
                    Set(entity, "outputRef", Number(item.Value));
            _sequence = parent.revision;
        }
        internal static string CommitId(string runId, long sequence) => runId + "/" + sequence.ToString(CultureInfo.InvariantCulture);
        internal static string Json(object value) => FlowCanonicalJson.Write(value is XElement element ? element : Encode(value));
        internal static string Value(XElement element, string field) => Kind(Property(element, field)) == "null" ? null : Property(element, field)?.Value;
        private static string JsonProperty(XElement element, string field, string fallback) => Property(element, field) is XElement value ? FlowCanonicalJson.Write(value) : fallback;
        internal static void Set(XElement element, string name, XElement value) => FlowJsonCodec.SetProperty(element, name, new XElement(value));
        private static bool Empty(XElement value) => Kind(value) == "null" || Kind(value) == "string" && value.Value == ""
            || Kind(value) == "number" && value.Value == "0" || Kind(value) == "boolean" && value.Value == "false"
            || (Kind(value) == "array" || Kind(value) == "object") && !value.HasElements;
        private static string FieldName(string name) => name == "stage" ? "state" : name == "outcome" || name == "status" ? "result" : name;
        internal static XElement Fields(object value, string excluded, Func<string, bool> include = null)
        {
            var result = Object(); if (value == null) return result;
            var omitted = new HashSet<string>(excluded.Split(' '), StringComparer.Ordinal);
            foreach (var field in value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (omitted.Contains(field.Name) || include != null && !include(field.Name)) continue;
                Set(result, FieldName(field.Name), Encode(field.GetValue(value)));
            }
            return result;
        }
        internal static XElement Encode(object value)
        {
            if (value == null) return Text(null);
            if (value is XElement element) return new XElement(element);
            if (value is string text) return Text(text);
            if (value is bool flag) return Boolean(flag);
            if (value.GetType().IsEnum) return Text(value.ToString());
            if (value is double || value is float || value is decimal) return ParseValue(Convert.ToString(value, CultureInfo.InvariantCulture));
            if (value.GetType().IsPrimitive) return Number(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            if (value is IEnumerable list) return Array(list.Cast<object>().Select(Encode));
            return Fields(value, "");
        }
        internal static T Decode<T>(XElement value) where T : new() { var result = new T(); Apply(result, value); return result; }
        internal static void Apply(object result, XElement value)
        {
            if (value == null) return;
            foreach (var field in result.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (Property(value, FieldName(field.Name)) is XElement member) field.SetValue(result, Decode(member, field.FieldType));
        }
        private static object Decode(XElement value, Type type)
        {
            if (Kind(value) == "null") return null;
            if (type == typeof(string)) return value.Value;
            if (type == typeof(bool)) return value.Value == "true";
            if (type.IsEnum) return Enum.Parse(type, value.Value);
            if (type.IsPrimitive) return Convert.ChangeType(value.Value, type, CultureInfo.InvariantCulture);
            if (type.IsArray)
            {
                var children = value.Elements().ToArray(); var result = System.Array.CreateInstance(type.GetElementType(), children.Length);
                for (int i = 0; i < children.Length; i++) result.SetValue(Decode(children[i], type.GetElementType()), i); return result;
            }
            if (typeof(IList).IsAssignableFrom(type))
            {
                var result = (IList)Activator.CreateInstance(type); foreach (var item in value.Elements()) result.Add(Decode(item, type.GetGenericArguments()[0])); return result;
            }
            var dto = Activator.CreateInstance(type); Apply(dto, value); return dto;
        }
        internal static void WriteNew(string path, byte[] bytes, Action guard)
        {
            guard(); using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Write(bytes, 0, bytes.Length); stream.Flush(true); guard();
        }
    }
}
