using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Validate a detached v2 Suite checkpoint without executing or restoring work.
    /// Raw JSON presence, original owner fences and current admission remain separate mandatory gates.</summary>
    public static class FlowV2CheckpointValidator
    {
        // Internal trust boundary: callers may construct this only from the same original
        // artifact already accepted by FlowCompiledPlanReader and its returned immutable Plan.
        // Source/map retain their exact original spelling; the Reader's Plan normalizes them.
        // No registry/admission, mutable checkpoint graph or global cache is retained here.
        internal sealed class VerifiedPlanContext
        {
            internal FlowPlan Plan { get; }
            internal FlowCheckpointBindingValidator.Context Bindings { get; }
            internal EvidenceHashes Evidence { get; } = new();
            private readonly string _canonicalJson, _hashFormat, _sha256, _sourceJson, _sourceMapJson;

            internal VerifiedPlanContext(FlowPlan plan, FlowAcceptedPlanCheckpoint artifact)
            {
                if (plan == null || artifact == null || !Same(plan.CanonicalJson, artifact.canonicalJson)
                    || !Same(plan.HashFormat, artifact.hashFormat) || !Same(plan.PlanHash, artifact.sha256))
                    throw new InvalidDataException("FLOW_CHECKPOINT_VERIFIED_PLAN_CONTEXT_INVALID");
                Plan = plan;
                Bindings = new FlowCheckpointBindingValidator.Context(plan);
                _canonicalJson = artifact.canonicalJson; _hashFormat = artifact.hashFormat;
                _sha256 = artifact.sha256; _sourceJson = artifact.sourceJson; _sourceMapJson = artifact.sourceMapJson;
            }

            internal bool Matches(FlowAcceptedPlanCheckpoint artifact) => artifact != null
                && Same(_canonicalJson, artifact.canonicalJson) && Same(_hashFormat, artifact.hashFormat)
                && Same(_sha256, artifact.sha256) && Same(_sourceJson, artifact.sourceJson)
                && Same(_sourceMapJson, artifact.sourceMapJson);
        }

        // Exact immutable text computations only, scoped to the original verified owner.
        // Current expected hashes and every record's provenance remain mandatory checks.
        internal sealed class EvidenceHashes
        {
            private const int MaximumEntries = 256, MaximumCharacters = 1048576;
            private readonly object _gate = new();
            private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);
            private readonly Queue<string> _order = new();
            private int _characters;
            internal string GetHash(string json)
            {
                if (json != null)
                    lock (_gate) { if (_cache.TryGetValue(json, out var cached)) return cached; }
                string hash = Compute(json);
                if (json.Length + hash.Length <= MaximumCharacters)
                    lock (_gate)
                    {
                        if (!_cache.ContainsKey(json))
                        {
                            while (_cache.Count >= MaximumEntries || _characters + json.Length + hash.Length > MaximumCharacters)
                            {
                                string expired = _order.Dequeue();
                                _characters -= expired.Length + _cache[expired].Length; _cache.Remove(expired);
                            }
                            _cache.Add(json, hash); _order.Enqueue(json); _characters += json.Length + hash.Length;
                        }
                    }
                return hash;
            }
            internal static string Compute(string json)
            {
                FlowPlanCompiler.CheckSnapshotInput(json, FlowCompiledPlanReader.MaxCompiledBytes);
                FlowCanonicalJson.RequireUnicodeText(json);
                var document = FlowJsonCodec.ParseArtifactJson(json);
                FlowJsonCodec.RequireType(document, "object");
                FlowCanonicalJson.Write(document);
                return FlowCanonicalJson.Hash(json);
            }
        }

        public static FlowCheckpointValidationResult ValidateSuite(FlowSuiteCheckpointV2 checkpoint) =>
            ValidateSuite(checkpoint, null);

        internal static FlowCheckpointValidationResult ValidateSuite(FlowSuiteCheckpointV2 checkpoint,
            VerifiedPlanContext verifiedPlan) => ValidateSuiteCore(checkpoint, verifiedPlan, false);

        // Only the original storage transaction may use this with its detached graph or exact
        // decoded readback. No caller alias may mutate the graph while validation runs.
        internal static FlowCheckpointValidationResult ValidateOwnedSuite(FlowSuiteCheckpointV2 checkpoint,
            VerifiedPlanContext verifiedPlan) => ValidateSuiteCore(checkpoint, verifiedPlan, true);

        private static FlowCheckpointValidationResult ValidateSuiteCore(FlowSuiteCheckpointV2 checkpoint,
            VerifiedPlanContext verifiedPlan, bool exclusivelyOwned)
        {
            var unsupported = new List<string>
            {
                "FLOW_CHECKPOINT_RAW_JSON_UNVERIFIED", "FLOW_CHECKPOINT_OWNER_FENCES_UNVERIFIED",
                "FLOW_CHECKPOINT_RUNTIME_ADMISSION_UNVERIFIED", "FLOW_CHECKPOINT_HISTORY_TRACE_UNVERIFIED",
                "FLOW_CHECKPOINT_PERSISTENCE_CAPACITY_UNVERIFIED"
            };
            try
            {
                // Traverse/copy the closed DTO graph under its existing budget. Later caller mutation
                // cannot change the graph being checked; no mutable authoritative DTO is returned.
                FlowSuiteCheckpointV2 envelope;
                if (exclusivelyOwned)
                {
                    FlowDtoGraph.Check(checkpoint, FlowPersistenceDtoPolicy.Instance);
                    envelope = checkpoint;
                }
                else envelope = FlowDtoGraph.Copy(checkpoint, FlowPersistenceDtoPolicy.Instance);
                Require(envelope != null && envelope.acceptedPlan != null,
                    "FLOW_CHECKPOINT_PLAN_REQUIRED", "acceptedPlan", "The sole accepted artifact is required.");
                var artifact = envelope.acceptedPlan;
                FlowPlan plan;
                if (verifiedPlan == null)
                {
                    var decoded = new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat,
                        artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
                    if (!decoded.Ok) return new FlowCheckpointValidationResult(false, decoded.Diagnostics, unsupported, decoded.Exception);
                    plan = decoded.Plan;
                }
                else
                {
                    Require(verifiedPlan.Matches(artifact), "FLOW_CHECKPOINT_ACCEPTED_PLAN_CHANGED", "acceptedPlan",
                        "Every original accepted artifact field must match the verified transaction context exactly.");
                    plan = verifiedPlan.Plan;
                }
                FlowCheckpointRuntimeValidator.ValidateParent(envelope, unsupported);
                var header = FlowCheckpointHeaderValidator.Bind(envelope, plan, unsupported);
                if (envelope.activeChild == null)
                    return new FlowCheckpointValidationResult(true, Array.Empty<FlowCompileDiagnostic>(), unsupported);
                var control = FlowControlStorageMapper.FromCheckpoint(plan, envelope.activeChild.control);
                Require(Same(control.RunId, envelope.activeChild.header.runId)
                    && Same(control.SelectionId, header.Selection.SelectionId) && Same(control.CaseId, header.Case.CaseId)
                    && Same(control.CaseActivationId, envelope.suite.caseRuns.Single(row => Same(row.runId, control.RunId)).caseInstanceId),
                    "FLOW_CHECKPOINT_CONTROL_IDENTITY", "activeChild.control", "Control must identify the same accepted child activation.");
                new Validation(envelope, plan, header, control, unsupported, verifiedPlan).Run();
                return new FlowCheckpointValidationResult(true, Array.Empty<FlowCompileDiagnostic>(), unsupported);
            }
            catch (FlowCheckpointValidationException exception)
            {
                return new FlowCheckpointValidationResult(false,
                    new[] { new FlowCompileDiagnostic(exception.Code, exception.Path, exception.Message) }, unsupported, exception);
            }
            catch (Exception exception) when (exception is InvalidDataException || exception is FormatException
                || exception is ArgumentException || exception is OverflowException || exception is XmlException
                || exception is System.Runtime.Serialization.SerializationException)
            {
                // Preserve the original exception for the caller's mandatory diagnostics sink. It is
                // not persisted, and validation never acquires a Unity logging or lifecycle dependency.
                string code = exception is InvalidDataException && exception.Message.StartsWith("FLOW_", StringComparison.Ordinal)
                    ? exception.Message : "FLOW_CHECKPOINT_INVALID";
                return new FlowCheckpointValidationResult(false,
                    new[] { new FlowCompileDiagnostic(code, "$", "Checkpoint validation failed; inspect the original exception.") },
                    unsupported, exception);
            }
        }

        private sealed class IdentityAlias
        {
            internal readonly string Kind, NodeId, Phase, LoopContext;
            internal string ParentId;
            internal IdentityAlias(string kind, string nodeId, string phase, string loops, string parentId)
            { Kind = kind; NodeId = nodeId; Phase = phase; LoopContext = loops; ParentId = parentId; }
        }

        private sealed class Validation
        {
            private readonly FlowSuiteCheckpointV2 _envelope;
            private readonly FlowPlan _plan;
            private readonly FlowCheckpointHeaderBinding _header;
            private readonly FlowControlState _control;
            private readonly IList<string> _unsupported;
            private readonly FlowCheckpointBindingValidator.Context _bindings;
            private readonly EvidenceHashes _evidence;
            private readonly Dictionary<string, FlowCheckpointNodeBinding> _nodes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, FlowOccurrenceCheckpoint> _occurrences = new(StringComparer.Ordinal);
            private readonly Dictionary<string, IdentityAlias> _aliases = new(StringComparer.Ordinal);
            private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
            private FlowRunCheckpointV2 Child => _envelope.activeChild;
            private FlowStepRun Header => Child.header;

            internal Validation(FlowSuiteCheckpointV2 envelope, FlowPlan plan, FlowCheckpointHeaderBinding header,
                FlowControlState control, IList<string> unsupported, VerifiedPlanContext verifiedPlan)
            {
                _envelope = envelope; _plan = plan; _header = header; _control = control; _unsupported = unsupported;
                _bindings = verifiedPlan?.Bindings; _evidence = verifiedPlan?.Evidence;
            }

            internal void Run()
            {
                Require(!string.IsNullOrWhiteSpace(Child.identityPrefix) && Child.identityPrefix.EndsWith("/", StringComparison.Ordinal),
                    "FLOW_CHECKPOINT_ID_PREFIX", "activeChild.identityPrefix", "The original nonempty identity prefix must end in '/'.");
                FlowCanonicalJson.RequireUnicodeText(Child.identityPrefix);
                _reserved.Add(_envelope.suite.suiteRunId);
                foreach (var row in _envelope.suite.caseRuns) { _reserved.Add(row.runId); _reserved.Add(row.caseInstanceId); }
                Index(_header.Case.Normal, "Normal", "", Array.Empty<string>(), 0);
                Index(_header.Case.Finally, "Finally", "", Array.Empty<string>(), 0);
                ValidateTimingReceipts();
                ValidateFrames(_control.Frames, _control.Phase.ToString());
                foreach (var abandoned in _control.Abandonments) ValidateFrames(abandoned.Frames, abandoned.Phase.ToString());
                ValidateOccurrences();
                ValidatePredicateIdentities();
                foreach (var timing in _control.LoopTimings)
                    Require(!_aliases.TryGetValue(timing.ActivationId, out var alias) || alias.Kind == "Frame" && alias.NodeId == timing.NodeId,
                        "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "A loop timing activation cannot alias an action or a different retained frame/request.");
                ValidatePending();
                ValidateAbandonmentSources();
                if (Header.inputBindings != null && Header.inputBindings.Length > 0)
                    AddUnsupported("FLOW_CHECKPOINT_LEGACY_INPUT_BINDINGS_UNSUPPORTED");
                var binding = new FlowCheckpointBinding(_envelope, _plan, _header.Selection, _header.Case,
                    _control, _nodes, _occurrences);
                FlowCheckpointRuntimeValidator.ValidateChild(binding);
                FlowCheckpointBindingValidator.Validate(binding, _bindings);
                FlowCheckpointPredicateValidator.Validate(binding, _unsupported);
            }

            private void Index(FlowNode node, string phase, string parent, IReadOnlyList<string> loops, int depth)
            {
                Require(node != null && depth <= 64 && _nodes.Count < 10000 && !_nodes.ContainsKey(node.NodeId),
                    "FLOW_CHECKPOINT_AST", "acceptedPlan", "The selected frozen Case must have a bounded unique AST.");
                _nodes.Add(node.NodeId, new FlowCheckpointNodeBinding(node, phase, parent, loops));
                if (node is FlowSequence sequence)
                    foreach (var child in sequence.Children) Index(child, phase, node.NodeId, loops, depth + 1);
                else if (node is FlowIf branch)
                {
                    Index(branch.Then, phase, node.NodeId, loops, depth + 1);
                    if (branch.Else != null) Index(branch.Else, phase, node.NodeId, loops, depth + 1);
                }
                else if (node is FlowBoundedLoop loop)
                {
                    var nested = loops.Concat(new[] { loop.NodeId }).ToArray();
                    if (loop.Probe != null) Index(loop.Probe, phase, node.NodeId, nested, depth + 1);
                    Index(loop.Body, phase, node.NodeId, nested, depth + 1);
                }
            }

            private long Ordinal(string id, string path)
            {
                Require(id != null && !_reserved.Contains(id) && id.StartsWith(Child.identityPrefix, StringComparison.Ordinal),
                    "FLOW_CHECKPOINT_ORDINAL", path, "An issued identity must use its original prefix and cannot alias an owner identity.");
                string suffix = id.Substring(Child.identityPrefix.Length);
                Require(suffix.Length > 0 && suffix.All(value => value >= '0' && value <= '9')
                    && (suffix.Length == 1 || suffix[0] != '0') && long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out long ordinal)
                    && ordinal >= 0 && ordinal < _control.NextOrdinal,
                    "FLOW_CHECKPOINT_ORDINAL", path, "An issued invariant decimal ordinal must precede the original nextOrdinal.");
                return long.Parse(suffix, NumberStyles.None, CultureInfo.InvariantCulture);
            }

            private void Alias(string id, string kind, FlowCheckpointNodeBinding node, string context,
                string parent, string path)
            {
                long ordinal = Ordinal(id, path);
                if (parent != null)
                {
                    Require(!Same(id, parent) && (Same(parent, _control.CaseActivationId) || Ordinal(parent, path + ".parent") < ordinal),
                        "FLOW_CHECKPOINT_PARENT", path, "An issued child must follow its original distinct parent identity.");
                }
                if (_aliases.TryGetValue(id, out var prior))
                {
                    Require(Same(prior.Kind, kind) && Same(prior.NodeId, node.Node.NodeId) && Same(prior.Phase, node.Phase)
                        && Same(prior.LoopContext, context) && (prior.ParentId == null || parent == null || Same(prior.ParentId, parent)),
                        "FLOW_CHECKPOINT_ID_ALIAS", path, "One issued identity cannot become another node, scope, parent or predicate request.");
                    if (prior.ParentId == null) prior.ParentId = parent;
                }
                else _aliases.Add(id, new IdentityAlias(kind, node.Node.NodeId, node.Phase, context, parent));
            }

            private static string LoopKey(IReadOnlyList<FlowLoopCoordinateCheckpoint> loops, int count)
            {
                var key = new StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    var item = loops[i];
                    key.Append(item.nodeId.Length).Append(':').Append(item.nodeId)
                        .Append(item.activationId.Length).Append(':').Append(item.activationId)
                        .Append(':').Append(item.iteration.ToString(CultureInfo.InvariantCulture)).Append(';');
                }
                return key.ToString();
            }

            private void Coordinates(FlowCheckpointNodeBinding node, FlowLoopCoordinateCheckpoint[] loops,
                bool predicate, string path)
            {
                var expected = node.LoopNodeIds.ToList();
                if (predicate && node.Node is FlowBoundedLoop) expected.Add(node.Node.NodeId);
                Require(loops != null && loops.Length == expected.Count,
                    "FLOW_CHECKPOINT_LOOP", path, "Coordinates must retain the complete ordered loop ancestry.");
                long previousLoopOrdinal = -1;
                for (int i = 0; i < expected.Count; i++)
                {
                    var coordinate = loops[i];
                    Require(coordinate != null && Same(coordinate.nodeId, expected[i]) && coordinate.activationId != null,
                        "FLOW_CHECKPOINT_LOOP", path, "Loop definitions must match the selected frozen AST ancestry.");
                    var owner = _nodes[expected[i]];
                    var loop = (FlowBoundedLoop)owner.Node;
                    Require(FlowLoopSemantics.AllowsIteration(loop, coordinate.iteration, node.Node.NodeId, predicate),
                        "FLOW_CHECKPOINT_LOOP", path, "Loop iteration must remain within its accepted bound.");
                    if (loop.TimeoutMs.HasValue)
                    {
                        var timing = _control.LoopTimings.SingleOrDefault(item => item.ActivationId == coordinate.activationId);
                        string expectedTimedParent = loops.Take(i).LastOrDefault(item => ((FlowBoundedLoop)_nodes[item.nodeId].Node).TimeoutMs.HasValue)?.activationId ?? "";
                        Require(timing != null && timing.NodeId == coordinate.nodeId && timing.ParentLoopActivationId == expectedTimedParent,
                            "FLOW_CHECKPOINT_LOOP_TIMING", path, "Loop coordinates retain the exact accepted timed ancestry.");
                    }
                    long loopOrdinal = Ordinal(coordinate.activationId, path + "[" + i + "]");
                    Require(loopOrdinal > previousLoopOrdinal, "FLOW_CHECKPOINT_PARENT", path,
                        "Nested loop activations must follow their retained outer activations in issue order.");
                    previousLoopOrdinal = loopOrdinal;
                    Alias(coordinate.activationId, "Frame", owner, LoopKey(loops, i), null, path + "[" + i + "]");
                }
            }

            private void Frame(string id, string parent, FlowCheckpointNodeBinding node,
                FlowLoopCoordinateCheckpoint[] loops, string path)
            {
                string context = LoopKey(loops, node.LoopNodeIds.Count);
                if (node.LoopNodeIds.Count > 0)
                    Require(Ordinal(id, path) > Ordinal(loops[node.LoopNodeIds.Count - 1].activationId, path),
                        "FLOW_CHECKPOINT_PARENT", path, "A retained frame cannot precede its enclosing loop activation.");
                if (string.IsNullOrEmpty(node.ParentNodeId))
                    Require(Same(parent, _control.CaseActivationId), "FLOW_CHECKPOINT_PARENT", path,
                        "A phase root must retain the original Case activation as parent.");
                else
                {
                    var expected = _nodes[node.ParentNodeId];
                    Alias(parent, "Frame", expected, LoopKey(loops, expected.LoopNodeIds.Count), null, path + ".parent");
                    if (expected.Node is FlowBoundedLoop)
                        Require(Same(parent, loops[expected.LoopNodeIds.Count].activationId), "FLOW_CHECKPOINT_PARENT", path,
                            "A direct loop child must retain that exact enclosing loop activation.");
                    else if (node.LoopNodeIds.Count > 0)
                        Require(Ordinal(parent, path + ".parent") > Ordinal(loops[node.LoopNodeIds.Count - 1].activationId, path),
                            "FLOW_CHECKPOINT_PARENT", path, "An intervening parent frame cannot precede its enclosing loop activation.");
                }
                Alias(id, "Frame", node, context, parent, path);
            }

            private void ValidateTimingReceipts()
            {
                long previousOrdinal = -1;
                var seen = new Dictionary<string, FlowControlLoopTiming>(StringComparer.Ordinal);
                foreach (var timing in _control.LoopTimings)
                {
                    Require(_nodes.TryGetValue(timing.NodeId, out var binding) && binding.Node is FlowBoundedLoop,
                        "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "Timing receipt must name a loop in this exact selected Case.");
                    var loop = (FlowBoundedLoop)binding.Node;
                    long ordinal = Ordinal(timing.ActivationId, "activeChild.control.loopTimings.activationId");
                    Require(ordinal > previousOrdinal && !seen.ContainsKey(timing.ActivationId) && loop.TimeoutMs.HasValue,
                        "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "Timed activations retain original unique issue order.");
                    previousOrdinal = ordinal;
                    string expectedParent = binding.LoopNodeIds.LastOrDefault(id => ((FlowBoundedLoop)_nodes[id].Node).TimeoutMs.HasValue);
                    long cap = binding.Phase == "Normal" ? FlowCaseTiming.NormalDeadline(Header, _header.Case, _header.Selection) : FlowCaseTiming.ShutdownDeadline(Header);
                    if (expectedParent == null)
                        Require(timing.ParentLoopActivationId == "", "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "A root timed loop cannot invent a timed parent.");
                    else
                    {
                        Require(seen.TryGetValue(timing.ParentLoopActivationId, out var parent) && parent.NodeId == expectedParent
                            && timing.StartedAtUtcMs >= parent.StartedAtUtcMs,
                            "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "Nested loop receipt must bind its exact original timed ancestor.");
                        cap = seen[timing.ParentLoopActivationId].DeadlineUtcMs;
                    }
                    Require(timing.StartedAtUtcMs >= Header.startedAtUtcMs
                        && timing.DeadlineUtcMs == Math.Min(cap, checked(timing.StartedAtUtcMs + loop.TimeoutMs.Value)),
                        "FLOW_CHECKPOINT_LOOP_TIMING", "activeChild.control.loopTimings", "Timing receipt retains exact original activation plus Case/enclosing caps.");
                    seen.Add(timing.ActivationId, timing);
                }
            }

            private void ValidateFrames(IReadOnlyList<FlowControlFrame> frames, string phase)
            {
                var loops = new List<FlowLoopCoordinateCheckpoint>();
                long enclosingCap = phase == "Normal" ? FlowCaseTiming.NormalDeadline(Header, _header.Case, _header.Selection) : FlowCaseTiming.ShutdownDeadline(Header);
                for (int i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    var node = _nodes[frame.NodeId];
                    if (node.Node is FlowBoundedLoop timed && timed.TimeoutMs.HasValue)
                    {
                        Require(frame.LoopStartedAtUtcMs >= Header.startedAtUtcMs
                            && frame.LoopDeadlineUtcMs == Math.Min(enclosingCap, checked(frame.LoopStartedAtUtcMs + timed.TimeoutMs.Value)),
                            "FLOW_CHECKPOINT_LOOP_DEADLINE", "activeChild.control.frames", "Loop deadline must retain its original activation time and exact Case/enclosing caps.");
                        enclosingCap = frame.LoopDeadlineUtcMs;
                    }
                    Require(Same(node.Phase, phase), "FLOW_CHECKPOINT_FRAME", "activeChild.control.frames", "A retained frame belongs to another phase.");
                    Coordinates(node, loops.ToArray(), false, "activeChild.control.frames.loopAncestry");
                    Frame(frame.ActivationId, frame.ParentActivationId, node, loops.ToArray(), "activeChild.control.frames");
                    if (node.Node is FlowBoundedLoop)
                        loops.Add(new FlowLoopCoordinateCheckpoint { nodeId = frame.NodeId, activationId = frame.ActivationId, iteration = frame.Iteration });
                }
            }

            private void ValidateOccurrences()
            {
                Require(Child.occurrences != null && Child.occurrences.Length == Header.steps.Count,
                    "FLOW_CHECKPOINT_RECORD_BIJECTION", "activeChild.occurrences", "Each sole action record needs exactly one occurrence coordinate entry.");
                var covered = new bool[Header.steps.Count];
                foreach (var occurrence in Child.occurrences)
                {
                    string path = "activeChild.occurrences";
                    Require(occurrence != null && occurrence.recordIndex >= 0 && occurrence.recordIndex < covered.Length
                        && !covered[occurrence.recordIndex] && !string.IsNullOrEmpty(occurrence.occurrenceId)
                        && !_occurrences.ContainsKey(occurrence.occurrenceId), "FLOW_CHECKPOINT_RECORD_BIJECTION", path,
                        "Record indexes and occurrence identities must give a unique exact cover.");
                    Require(_nodes.TryGetValue(occurrence.nodeId ?? "", out var node) && node.Node is FlowAction
                        && Same(node.Phase, occurrence.phase), "FLOW_CHECKPOINT_OCCURRENCE", path,
                        "An occurrence must identify an accepted Action in the same phase.");
                    var action = (FlowAction)node.Node;
                    var record = Header.steps[occurrence.recordIndex];
                    Require(Same(record.instanceId, occurrence.occurrenceId) && Same(record.typeIdentity, action.TypeIdentity)
                        && Same(occurrence.implementationRevision, action.ImplementationRevision),
                        "FLOW_CHECKPOINT_IMPLEMENTATION", path, "The sole record and coordinate must retain the original instance, type and module revision.");
                    Coordinates(node, occurrence.loopAncestry, false, path + ".loopAncestry");
                    Frame(occurrence.occurrenceId, occurrence.parentActivationId, node, occurrence.loopAncestry, path);
                    Require(_control.Phase != FlowControlPhase.Normal || Same(occurrence.phase, "Normal"),
                        "FLOW_CHECKPOINT_PHASE", path, "Finally actions cannot precede Normal control completion.");
                    FlowCheckpointHeaderValidator.ValidateActionTimes(Header, record, action, path + ".record");
                    CheckRecordEvidence(record, path + ".record");
                    covered[occurrence.recordIndex] = true;
                    _occurrences.Add(occurrence.occurrenceId, occurrence);
                }
                long previous = -1; bool finallySeen = false;
                foreach (var occurrence in Child.occurrences.OrderBy(item => item.recordIndex))
                {
                    long ordinal = Ordinal(occurrence.occurrenceId, "activeChild.occurrences");
                    Require(ordinal > previous && (!finallySeen || Same(occurrence.phase, "Finally")),
                        "FLOW_CHECKPOINT_RECORD_ORDER", "activeChild.occurrences", "Materialized Action records retain issue order and Normal-before-Finally order.");
                    previous = ordinal; finallySeen |= Same(occurrence.phase, "Finally");
                }
            }

            private void CheckRecordEvidence(FlowStepRecord record, string path)
            {
                if (record.inputsFrozen)
                {
                    CheckJsonHash(record.boundInputsJson, record.boundInputsSha256, path + ".boundInputsJson");
                    CheckJsonHash(record.boundInputSourcesJson, record.boundInputSourcesSha256, path + ".boundInputSourcesJson");
                    if (_envelope.phaseProtocolVersion == 0) AddUnsupported("FLOW_CHECKPOINT_INPUT_PROVENANCE_UNSUPPORTED");
                }
                if (record.outputsCommitted) CheckJsonHash(record.outputsJson, record.outputsSha256, path + ".outputsJson");
                // Committed output hashes are checked independently. Unknown predicate history must
                // never be re-decided from this record's later cleanup/outcome observations.
            }

            private void CheckJsonHash(string json, string expected, string path)
            {
                string hash = _evidence == null ? EvidenceHashes.Compute(json) : _evidence.GetHash(json);
                Require(expected != null && expected.Length == 64 && Same(hash, expected),
                    "FLOW_CHECKPOINT_EVIDENCE_HASH", path, "Frozen original JSON bytes must match their retained lowercase hash.");
            }

            private void ValidatePredicateIdentities()
            {
                Require(Child.predicateDecisions != null, "FLOW_CHECKPOINT_PREDICATE_INVALID", "activeChild.predicateDecisions", "Accepted predicates require an explicit array.");
                foreach (var decision in Child.predicateDecisions)
                {
                    Require(decision != null && _nodes.TryGetValue(decision.nodeId ?? "", out var node)
                        && (node.Node is FlowIf || node.Node is FlowBoundedLoop) && Same(node.Phase, decision.phase),
                        "FLOW_CHECKPOINT_PREDICATE_INVALID", "activeChild.predicateDecisions", "An accepted decision must identify its frozen predicate node and phase.");
                    var binding = _nodes[decision.nodeId];
                    Coordinates(binding, decision.loopAncestry, true, "activeChild.predicateDecisions.loopAncestry");
                    if (binding.Node is FlowBoundedLoop)
                        Require(Same(decision.frameActivationId, decision.loopAncestry[decision.loopAncestry.Length - 1].activationId),
                            "FLOW_CHECKPOINT_PREDICATE_INVALID", "activeChild.predicateDecisions", "A predicate loop retains its own frame activation.");
                    Frame(decision.frameActivationId, decision.parentActivationId, binding, decision.loopAncestry, "activeChild.predicateDecisions.frame");
                    Alias(decision.requestId, "Predicate", binding, LoopKey(decision.loopAncestry, decision.loopAncestry.Length),
                        decision.frameActivationId, "activeChild.predicateDecisions.requestId");
                    Require(!Same(decision.requestId, _control.PendingPredicateId), "FLOW_CHECKPOINT_PREDICATE_INVALID",
                        "activeChild.predicateDecisions", "An accepted request cannot still be pending.");
                }
            }

            private FlowLoopCoordinateCheckpoint[] CurrentLoops() => _control.Frames
                .Where(frame => _nodes[frame.NodeId].Node is FlowBoundedLoop)
                .Select(frame => new FlowLoopCoordinateCheckpoint { nodeId = frame.NodeId, activationId = frame.ActivationId, iteration = frame.Iteration }).ToArray();

            private void ValidatePending()
            {
                if (!string.IsNullOrEmpty(_control.PendingOccurrenceId))
                {
                    Require(_occurrences.TryGetValue(_control.PendingOccurrenceId, out var occurrence), "FLOW_CHECKPOINT_PENDING",
                        "activeChild.control.pendingOccurrenceId", "A pending action needs its unique materialized sole record.");
                    var top = _control.Frames.Last();
                    Require(Same(occurrence.nodeId, top.NodeId) && Same(occurrence.occurrenceId, top.ActivationId)
                        && Same(occurrence.parentActivationId, top.ParentActivationId) && Same(occurrence.phase, _control.Phase.ToString())
                        && Same(LoopKey(occurrence.loopAncestry, occurrence.loopAncestry.Length), LoopKey(CurrentLoops(), CurrentLoops().Length)),
                        "FLOW_CHECKPOINT_PENDING", "activeChild.control.pendingOccurrenceId", "Pending control and occurrence coordinates must match exactly.");
                }
                if (!string.IsNullOrEmpty(_control.PendingPredicateId))
                {
                    var top = _control.Frames.Last(); var loops = CurrentLoops();
                    Alias(_control.PendingPredicateId, "Predicate", _nodes[top.NodeId], LoopKey(loops, loops.Length),
                        top.ActivationId, "activeChild.control.pendingPredicateId");
                }
            }

            private void ValidateAbandonmentSources()
            {
                foreach (var abandoned in _control.Abandonments)
                {
                    if (abandoned.Reason != FlowControlStopReason.ActionFailed && abandoned.Reason != FlowControlStopReason.ActionTimedOut
                        && abandoned.Reason != FlowControlStopReason.ActionCanceled && abandoned.Reason != FlowControlStopReason.FinallyHardFailure) continue;
                    Require(_occurrences.TryGetValue(abandoned.Detail, out var occurrence)
                        && Same(occurrence.phase, abandoned.Phase.ToString()), "FLOW_CHECKPOINT_ABANDONMENT_SOURCE",
                        "activeChild.control.abandonments", "An action failure boundary needs its original sole Action occurrence.");
                    var record = Header.steps[occurrence.recordIndex];
                    Require(record.stage == "Completed" && record.outcome != FlowStepStatus.Running,
                        "FLOW_CHECKPOINT_ABANDONMENT_SOURCE", "activeChild.control.abandonments", "An abandoned action must retain a terminal record.");
                    if (abandoned.Reason == FlowControlStopReason.ActionFailed)
                        Require(record.outcome == FlowStepStatus.Failed || record.outcome == FlowStepStatus.Skipped,
                            "FLOW_CHECKPOINT_ABANDONMENT_SOURCE", "activeChild.control.abandonments", "ActionFailed cannot refer to a successful record.");
                    if (abandoned.Reason == FlowControlStopReason.ActionTimedOut)
                        Require(record.outcome == FlowStepStatus.TimedOut, "FLOW_CHECKPOINT_ABANDONMENT_SOURCE",
                            "activeChild.control.abandonments", "Timeout abandonment must retain its timeout result.");
                    if (abandoned.Reason == FlowControlStopReason.ActionCanceled)
                        Require(record.outcome == FlowStepStatus.Canceled, "FLOW_CHECKPOINT_ABANDONMENT_SOURCE",
                            "activeChild.control.abandonments", "Canceled abandonment must retain its original cancellation.");
                    if (abandoned.Reason == FlowControlStopReason.FinallyHardFailure)
                        Require(Header.finallyFailureAtUtcMs > 0 && occurrence.recordIndex == Header.cursor,
                            "FLOW_CHECKPOINT_FINALLY_SOURCE", "activeChild.control.abandonments", "The trusted Finally fence and reducer source must identify the same original record.");
                }
                if (Header.finallyFailureAtUtcMs > 0)
                    Require(_control.Phase == FlowControlPhase.Abandoned && _control.Abandonments.Any(item =>
                        item.Reason == FlowControlStopReason.FinallyHardFailure && _occurrences.ContainsKey(item.Detail)),
                        "FLOW_CHECKPOINT_FINALLY_SOURCE", "activeChild.control", "A committed hard-Finally failure cannot leave business control runnable.");
            }

            private void AddUnsupported(string code) { if (!_unsupported.Contains(code)) _unsupported.Add(code); }
        }

        private static bool Same(string a, string b) => FlowCheckpointChecks.Same(a, b);
        private static void Require(bool condition, string code, string path, string message) => FlowCheckpointChecks.Require(condition, code, path, message);
    }
}
