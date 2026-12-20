using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Frozen policy decisions. Reading never re-evaluates rules against current configuration.</summary>
    public static class FlowConsolePolicyStorage
    {
        public const string FingerprintFormat = "upilot-log-fingerprint/1";
        internal static bool IsMetadataAlias(string first, string second) =>
            first == "consoleCapture.manifest" && second == "consoleCapture.summary"
            || first == "consoleCapture.summary" && second == "consoleCapture.manifest";
        private static readonly string[] ReasonCodes = { "NON_BLOCKING_LEVEL", "SERVICE_OBSERVATION", "DENY_RULE_MATCH",
            "ALLOW_BUDGET_EXCEEDED", "ALLOW_RULE_MATCH", "DEFAULT_BLOCKING_LEVEL", "NO_MATCHING_RULE" };
        private static readonly string[] Reasons = { "Level is not blocking by default.", "Service observation is diagnostic only.",
            "Matched deny rule.", "Allow rule budget exceeded.", "Matched allow rule.", "Error, Exception, and Assert block by default.", "No matching log policy rule." };

        public static string Encode(FlowConsolePolicyDocument document, IEnumerable<FlowReportArtifact> captureArtifacts)
            => EncodeGuarded(document, captureArtifacts, null);

        internal static string EncodeGuarded(FlowConsolePolicyDocument document,
            IEnumerable<FlowReportArtifact> captureArtifacts, Action guard) => EncodeStream(document, captureArtifacts, guard, null);

        internal static string EncodeStream(FlowConsolePolicyDocument document, IEnumerable<FlowReportArtifact> captureArtifacts,
            Action guard, Func<Action<FlowLogClassification>, FlowLogPolicyResult> evaluate)
        {
            guard?.Invoke();
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (document.policy == null && evaluate == null) throw new ArgumentException("Policy result required.", nameof(document));
            bool hasRawRange = captureArtifacts?.Any(a=>a?.kind == FlowUnityLogFormat.Kind) == true;
            var contexts = new List<XElement>(); var decisions = new List<XElement>();
            long contextFrom = -1, contextTo = -1, decisionFrom = -1, decisionTo = -1;
            long firstLine = 0, lastLine = 0;
            string phaseId = null, caseId = null, disposition = null, reasonText = null, ruleId = null;
            bool known = false;
            void FlushContext()
            {
                if (contextFrom < 0) return;
                contexts.Add(Object(("fromSequenceInclusive", Number(contextFrom)), ("toSequenceExclusive", Number(contextTo)),
                    ("value", Object(("phaseId", Text(phaseId)), ("caseId", Text(caseId)), ("known", Boolean(known))))));
            }
            void FlushDecision()
            {
                if (decisionFrom < 0) return;
                var value = Object(("disposition", Text(disposition)));
                int reason = System.Array.IndexOf(Reasons, reasonText);
                FlowJsonCodec.SetProperty(value, "reasonCode", Text(reason < 0 ? "DETAIL" : ReasonCodes[reason]));
                if (reason < 0) FlowJsonCodec.SetProperty(value, "reasonDetail", Text(reasonText));
                if (ruleId != null) FlowJsonCodec.SetProperty(value, "ruleId", Text(ruleId));
                var entry = Object(("fromSequenceInclusive", Number(decisionFrom)), ("toSequenceExclusive", Number(decisionTo)), ("value", value));
                if (hasRawRange && disposition == "blocked" && firstLine > 0) { FlowJsonCodec.SetProperty(entry,"firstLine",Number(firstLine)); FlowJsonCodec.SetProperty(entry,"lastLine",Number(lastLine)); }
                decisions.Add(entry);
            }
            long previous = -1;
            void Add(FlowLogClassification row)
            {
                guard?.Invoke();
                Require(row?.record != null && row.context != null && row.record.sequence > previous
                    && row.record.sequence >= document.fromSequenceInclusive && row.record.sequence < document.toSequenceExclusive, "CLASSIFICATION_ORDER");
                previous = row.record.sequence;
                // Compare frozen scalar values per record. Allocate JSON nodes only when a
                // contiguous range ends; null and empty context strings remain distinct.
                if (contextTo != previous || phaseId != row.context.phaseId || caseId != row.context.caseId || known != row.context.known)
                {
                    FlushContext(); contextFrom = previous;
                    phaseId = row.context.phaseId; caseId = row.context.caseId; known = row.context.known;
                }
                contextTo = checked(previous + 1);
                string nextRuleId = string.IsNullOrEmpty(row.ruleId) ? null : row.ruleId;
                if (decisionTo != previous || disposition != row.disposition || reasonText != row.reason || ruleId != nextRuleId)
                {
                    FlushDecision(); decisionFrom = previous; firstLine = row.record.firstLine;
                    disposition = row.disposition; reasonText = row.reason; ruleId = nextRuleId;
                }
                lastLine = row.record.lastLine; decisionTo = checked(previous + 1);
            }
            var policy = document.policy;
            if (evaluate != null) policy = document.policy = evaluate(Add);
            else foreach (var row in policy.classifications) Add(row);
            FlushContext(); FlushDecision();
            var captures = (captureArtifacts ?? System.Array.Empty<FlowReportArtifact>())
                .Where(item => item != null && item.kind != null && item.kind.StartsWith("consoleCapture.", StringComparison.Ordinal))
                .Select(item => {
                    var reference = new FlowEvidenceReference { path = item.projectRelativePath, bytes = item.bytes, sha256 = item.sha256 };
                    ValidateReference(reference);
                    var entry = Object(("kind", Text(item.kind)), ("file", Reference(reference)));
                    if (item.kind == FlowUnityLogFormat.Kind) {
                        Require(item.referenceVersion == 2 && item.runId == document.runId && item.recordId == document.sessionId,"CAPTURE_RANGE_IDENTITY");
                        FlowJsonCodec.SetProperty(entry,"offset",Number(item.offset)); FlowJsonCodec.SetProperty(entry,"firstLine",Number(item.firstLine)); FlowJsonCodec.SetProperty(entry,"lastLine",Number(item.lastLine));
                    }
                    return entry;
                }).ToArray();
            var result = Object(("version", Number(captures.Any(c => String(c,"kind") == FlowUnityLogFormat.Kind) ? 3 : 2)), ("runId", Text(document.runId)), ("sessionId", Text(document.sessionId)),
                ("fromSequenceInclusive", Number(document.fromSequenceInclusive)), ("toSequenceExclusive", Number(document.toSequenceExclusive)),
                ("evaluatorVersion", Text(policy.explicitRulesOnly ? "upilot-log-policy/2" : "upilot-log-policy/1")), ("fingerprintFormat", Text(FingerprintFormat)),
                ("captureArtifacts", Array(captures)), ("policy", Object(("policyValid", Boolean(policy.policyValid)),
                    ("passed", Boolean(policy.passed)), ("evidenceComplete", Boolean(policy.evidenceComplete)),
                    ("totalCount", Number(policy.totalCount)), ("allowedCount", Number(policy.allowedCount)),
                    ("blockedCount", Number(policy.blockedCount)), ("ignoredCount", Number(policy.ignoredCount)),
                    ("diagnostics", Array(policy.diagnostics.Select(Metadata))), ("ruleSummaries", Array(policy.ruleSummaries.Select(Metadata))))),
                ("contextRanges", Array(contexts)), ("decisionRanges", Array(decisions)));
            if (policy.explicitRulesOnly) FlowJsonCodec.SetProperty(Property(result, "policy"), "errorLevelCount", Number(policy.errorLevelCount));
            guard?.Invoke();
            string json = FlowCanonicalJson.Write(result); Validate(json); guard?.Invoke(); return json;
        }

        public static void Validate(string json)
        {
            var root = ReadDocument(json);
            var summary = ReadSummary(root);
            long from = Integer(root, "fromSequenceInclusive"), to = Integer(root, "toSequenceExclusive");
            Require(from >= 0 && to >= from, "CAPTURE_RANGE");
            var contexts = ReadRanges(root, "contextRanges", from, to, true);
            var decisions = ReadRanges(root, "decisionRanges", from, to, false);
            long Count(XElement[] ranges) => ranges.Sum(item => Integer(item, "toSequenceExclusive") - Integer(item, "fromSequenceInclusive"));
            Require(Count(contexts) == summary.totalCount && Count(decisions) == summary.totalCount, "CLASSIFICATION_COUNT");
            Require(!summary.evidenceComplete || summary.totalCount == to - from, "COMPLETE_RANGE_GAP");
            var coverage = contexts.Select(item => (Integer(item, "fromSequenceInclusive"), Integer(item, "toSequenceExclusive"))).ToArray();
            int context = 0;
            foreach (var decision in decisions)
            {
                long start = Integer(decision, "fromSequenceInclusive"), end = Integer(decision, "toSequenceExclusive");
                while (context < coverage.Length && coverage[context].Item2 <= start) context++;
                long cursor = start; int index = context;
                while (cursor < end)
                {
                    Require(index < coverage.Length && coverage[index].Item1 <= cursor && coverage[index].Item2 > cursor, "CONTEXT_COVERAGE");
                    cursor = Math.Min(end, coverage[index++].Item2);
                }
            }
            long DispositionCount(string value) => decisions.Where(item => String(Property(item, "value"), "disposition") == value)
                .Sum(item => Integer(item, "toSequenceExclusive") - Integer(item, "fromSequenceInclusive"));
            Require(DispositionCount("allowed") == summary.allowedCount && DispositionCount("blocked") == summary.blockedCount
                && DispositionCount("ignored") == summary.ignoredCount, "DISPOSITION_COUNT");
        }

        private static XElement ReadDocument(string json)
        {
            var root = Parse(json);
            Exact(root, "version runId sessionId fromSequenceInclusive toSequenceExclusive evaluatorVersion fingerprintFormat captureArtifacts policy contextRanges decisionRanges");
            bool text = Integer(root,"version") == 3;
            Require((Integer(root, "version") == 2 || text) && (String(root, "evaluatorVersion") == "upilot-log-policy/1" || String(root, "evaluatorVersion") == "upilot-log-policy/2")
                && String(root, "fingerprintFormat") == FingerprintFormat && !string.IsNullOrWhiteSpace(String(root, "runId"))
                && !string.IsNullOrWhiteSpace(String(root, "sessionId")), "POLICY_VERSION_OR_IDENTITY");
            var artifacts = Items(root, "captureArtifacts");
            if (text)
            {
                Require(artifacts.Length == 1 && String(artifacts[0],"kind") == FlowUnityLogFormat.Kind,"CAPTURE_RANGE_INVENTORY");
                var a=artifacts[0]; Exact(a,"kind file offset firstLine lastLine"); var file=ReadReference(Property(a,"file"));
                Require(System.IO.Path.GetFileName(file.path) == FlowUnityLogFormat.FileName && Integer(a,"offset") >= 0 && (file.bytes == 0
                    ? file.sha256 == FlowUnityLogFormat.EmptyHash && Integer(a,"firstLine") == 0 && Integer(a,"lastLine") == 0 && Integer(root,"toSequenceExclusive") == 0
                    : Integer(a,"firstLine") > 0 && Integer(a,"lastLine") > Integer(a,"firstLine")), "CAPTURE_RANGE_REFERENCE");
                return root;
            }
            foreach (var artifact in artifacts)
            {
                Exact(artifact, "kind file");
                Require(new[] { "consoleCapture.manifest", "consoleCapture.summary", "consoleCapture.segment" }.Contains(String(artifact, "kind")), "CAPTURE_ARTIFACT_KIND");
                ReadReference(Property(artifact, "file"));
            }
            foreach (var group in artifacts.GroupBy(item => ReadReference(Property(item, "file")).path, StringComparer.OrdinalIgnoreCase))
            {
                var aliases = group.ToArray();
                Require(aliases.Length == 1 || aliases.Length == 2
                    && IsMetadataAlias(String(aliases[0], "kind"), String(aliases[1], "kind"))
                    && XElement.DeepEquals(Property(aliases[0], "file"), Property(aliases[1], "file")), "CAPTURE_ARTIFACT_DUPLICATE");
            }
            return root;
        }

        private static XElement[] ReadRanges(XElement root, string name, long from, long to, bool context)
        {
            var ranges = Items(root, name); long previous = from;
            foreach (var range in ranges)
            {
                Exact(range, "fromSequenceInclusive toSequenceExclusive value", context || Integer(root,"version") != 3 ? "" : "firstLine lastLine");
                if (Property(range,"firstLine") != null || Property(range,"lastLine") != null) Require(Integer(range,"firstLine") > 0 && Integer(range,"lastLine") >= Integer(range,"firstLine"),"CAPTURE_LINE_RANGE");
                long start = Integer(range, "fromSequenceInclusive"), end = Integer(range, "toSequenceExclusive");
                Require(start >= previous && end > start && end <= to, "RANGE_ORDER"); previous = end;
                var value = Property(range, "value");
                if (context)
                { Exact(value, "phaseId caseId known"); String(value, "phaseId", true); String(value, "caseId", true); Bool(value, "known"); }
                else
                {
                    Exact(value, "disposition reasonCode", "ruleId reasonDetail");
                    Require(new[] { "allowed", "blocked", "ignored" }.Contains(String(value, "disposition")), "DISPOSITION");
                    ReadReason(value);
                    if (Property(value, "ruleId") != null) Require(!string.IsNullOrEmpty(String(value, "ruleId")), "RULE_ID");
                }
            }
            return ranges;
        }
        private static string ReadReason(XElement value)
        {
            string code = String(value, "reasonCode"); int index = System.Array.IndexOf(ReasonCodes, code);
            Require(index >= 0 || code == "DETAIL", "REASON_CODE");
            Require((Property(value, "reasonDetail") != null) == (code == "DETAIL"), "REASON_DETAIL");
            return index >= 0 ? Reasons[index] : String(value, "reasonDetail", true);
        }
        private static FlowLogPolicyResult ReadSummary(XElement root)
        {
            var value = Property(root, "policy");
            bool explicitRulesOnly = String(root, "evaluatorVersion") == "upilot-log-policy/2";
            Exact(value, "policyValid passed evidenceComplete totalCount allowedCount blockedCount ignoredCount diagnostics ruleSummaries" + (explicitRulesOnly ? " errorLevelCount" : ""));
            var result = new FlowLogPolicyResult { explicitRulesOnly = explicitRulesOnly, errorLevelCount = explicitRulesOnly ? checked((int)Integer(value, "errorLevelCount")) : 0, policyValid = Bool(value, "policyValid"), passed = Bool(value, "passed"),
                evidenceComplete = Bool(value, "evidenceComplete"), totalCount = checked((int)Integer(value, "totalCount")),
                allowedCount = checked((int)Integer(value, "allowedCount")), blockedCount = checked((int)Integer(value, "blockedCount")),
                ignoredCount = checked((int)Integer(value, "ignoredCount")),
                diagnostics = Items(value, "diagnostics").Select(ReadMetadata<FlowDiagnostic>).ToList(),
                ruleSummaries = Items(value, "ruleSummaries").Select(ReadMetadata<FlowLogRuleSummary>).ToList() };
            result.ok = result.policyValid;
            Require(result.errorLevelCount >= 0 && result.errorLevelCount <= result.totalCount && result.totalCount >= 0 && result.allowedCount >= 0 && result.blockedCount >= 0 && result.ignoredCount >= 0
                && (long)result.allowedCount + result.blockedCount + result.ignoredCount == result.totalCount
                && result.passed == (result.policyValid && result.evidenceComplete && result.blockedCount == 0), "POLICY_SUMMARY");
            return result;
        }

        /// <summary>Rehydrate only the supplied exact Capture interval, after the caller verifies its artifacts.</summary>
        public static FlowLogPolicyResult Expand(string json, IEnumerable<FlowConsoleRecord> records)
        {
            Validate(json); var root = ReadDocument(json); var result = ReadSummary(root);
            var contexts = Items(root, "contextRanges"); var decisions = Items(root, "decisionRanges");
            int contextIndex = 0, decisionIndex = 0; long previous = -1;
            var fingerprints = new Dictionary<string, FlowLogFingerprintCount>(StringComparer.Ordinal);
            foreach (var record in records ?? throw new ArgumentNullException(nameof(records)))
            {
                Require(record != null && record.sequence > previous, "CAPTURE_RECORD_ORDER"); previous = record.sequence;
                XElement Find(XElement[] ranges, ref int index)
                {
                    while (index < ranges.Length && Integer(ranges[index], "toSequenceExclusive") <= record.sequence) index++;
                    Require(index < ranges.Length && Integer(ranges[index], "fromSequenceInclusive") <= record.sequence, "CAPTURE_RECORD_COVERAGE");
                    return Property(ranges[index], "value");
                }
                var context = Find(contexts, ref contextIndex); var decision = Find(decisions, ref decisionIndex);
                string fingerprint = FlowLogPolicy.FingerprintV1(record);
                result.classifications.Add(new FlowLogClassification { record = record,
                    context = new FlowLogContext { known = Bool(context, "known"), phaseId = String(context, "phaseId", true), caseId = String(context, "caseId", true) },
                    disposition = String(decision, "disposition"), reason = ReadReason(decision),
                    ruleId = Property(decision, "ruleId") == null ? "" : String(decision, "ruleId"), fingerprint = fingerprint });
                if (!fingerprints.TryGetValue(fingerprint, out var group))
                { group = new FlowLogFingerprintCount { fingerprint = fingerprint, level = record.logType, firstSequence = record.sequence }; fingerprints.Add(fingerprint, group); }
                group.count++; group.lastSequence = record.sequence;
            }
            Require(result.classifications.Count == result.totalCount, "CAPTURE_RECORD_COUNT");
            result.fingerprints = fingerprints.Values.OrderBy(item => item.firstSequence).ToList(); return result;
        }
    }
}
