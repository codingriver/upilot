using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodingRiver.UPilot.Flow.Core
{
    public static class FlowLogPolicy
    {
        private static readonly Regex GuidPattern = new(
            @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
        private static readonly Regex StackLinePattern = new(
            @"(?<prefix>(?:\.cs:|\bline\s+))\d+\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

        private static readonly Regex StackBoundaryPattern = new(
            @"\bline\s*\z",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

        private sealed class PreparedRule
        {
            public FlowLogRule Rule;
            public Regex MessageRegex;
            public Regex StackRegex;
            public int MatchCount;
            public FlowLogRuleSummary Summary;
        }

        public static FlowLogPolicyResult Evaluate(
            IEnumerable<FlowConsoleRecord> records,
            IEnumerable<FlowLogInterval> intervals,
            IEnumerable<FlowLogRule> rules,
            FlowLogEvidence evidence = null, string diagnosticObservationSource = null)
            => EvaluateGuarded(records, intervals, rules, evidence, diagnosticObservationSource, null);

        internal static FlowLogPolicyResult EvaluateGuarded(
            IEnumerable<FlowConsoleRecord> records, IEnumerable<FlowLogInterval> intervals,
            IEnumerable<FlowLogRule> rules, FlowLogEvidence evidence,
            string diagnosticObservationSource, Action guard) =>
            EvaluateStream(records, intervals, rules, evidence, diagnosticObservationSource, guard, null, null);

        internal static FlowLogPolicyResult EvaluateStream(IEnumerable<FlowConsoleRecord> records, IEnumerable<FlowLogInterval> intervals,
            IEnumerable<FlowLogRule> rules, FlowLogEvidence evidence, string diagnosticObservationSource, Action guard,
            Action<Action<FlowConsoleRecord>> scan, Action<FlowLogClassification> emit, bool legacyConsolePolicy = false)
        {
            guard?.Invoke();
            var result = new FlowLogPolicyResult { policyValid = true, explicitRulesOnly = !legacyConsolePolicy };
            List<FlowLogInterval> intervalList = (intervals ?? Array.Empty<FlowLogInterval>()).ToList();
            ValidateIntervals(intervalList, result);
            List<PreparedRule> prepared = PrepareRules(rules, result);
            EvaluateEvidence(evidence ?? new FlowLogEvidence(), result);

            var denyRules = prepared.Where(item => IsAction(item.Rule, "deny")).ToList();
            var allowRules = prepared.Where(item => IsAction(item.Rule, "allow")).ToList();
            var fingerprintCounts = emit == null ? new Dictionary<string, FlowLogFingerprintCount>(StringComparer.Ordinal) : null;
            using var fingerprintHash = emit == null ? SHA256.Create() : null;
            var normalizedStacks = emit == null ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
            int cachedStackChars = 0;
            void Classify(FlowConsoleRecord record)
            {
                guard?.Invoke();
                FlowLogContext context = ResolveContext(record.sequence, intervalList, result);
                string fingerprint = emit == null ? FingerprintCachedStack(record, fingerprintHash, normalizedStacks, ref cachedStackChars) : null;
                var classification = new FlowLogClassification
                {
                    record = record,
                    context = context,
                    fingerprint = fingerprint,
                    disposition = "ignored",
                    reason = legacyConsolePolicy ? "Level is not blocking by default." : "No matching log policy rule.",
                };

                var serviceObservation = record.logType == "Warning" && !string.IsNullOrEmpty(diagnosticObservationSource) && record.diagnosticSource == diagnosticObservationSource;
                PreparedRule deny = serviceObservation ? null : denyRules.FirstOrDefault(item => Matches(item, record, context));
                if (serviceObservation)
                {
                    classification.reason = "Service observation is diagnostic only.";
                }
                else if (deny != null)
                {
                    deny.MatchCount++;
                    classification.disposition = "blocked";
                    classification.ruleId = deny.Rule.id;
                    classification.reason = "Matched deny rule.";
                    RecordRuleDecision(deny, classification);
                }
                else
                {
                    PreparedRule allow = allowRules.FirstOrDefault(item => Matches(item, record, context));
                    if (allow != null)
                    {
                        allow.MatchCount++;
                        classification.ruleId = allow.Rule.id;
                        if (allow.Rule.maximumCount >= 0 && allow.MatchCount > allow.Rule.maximumCount)
                        {
                            classification.disposition = "blocked";
                            classification.reason = "Allow rule budget exceeded.";
                        }
                        else
                        {
                            classification.disposition = "allowed";
                            classification.reason = "Matched allow rule.";
                        }
                        RecordRuleDecision(allow, classification);
                    }
                    else if (legacyConsolePolicy && IsErrorLevel(record.logType))
                    {
                        classification.disposition = "blocked";
                        classification.reason = "Error, Exception, and Assert block by default.";
                    }
                }

                result.totalCount++;
                if (IsErrorLevel(record.logType)) result.errorLevelCount++;
                if (classification.disposition == "blocked") result.blockedCount++;
                else if (classification.disposition == "allowed") result.allowedCount++;
                else result.ignoredCount++;
                if (emit != null) emit(classification);
                else { result.classifications.Add(classification); AddFingerprint(fingerprintCounts, record, fingerprint); }
            }
            if (scan != null) scan(Classify);
            else foreach (var record in records ?? Array.Empty<FlowConsoleRecord>()) if (record != null) Classify(record);
            if (fingerprintCounts != null) result.fingerprints = fingerprintCounts.Values.OrderBy(item => item.firstSequence).ToList();
            result.ok = result.policyValid;
            result.passed = result.policyValid && result.evidenceComplete && result.blockedCount == 0;
            guard?.Invoke();
            return result;
        }

        private static void RecordRuleDecision(PreparedRule prepared, FlowLogClassification classification)
        {
            var summary = prepared.Summary;
            long sequence = classification.record.sequence;
            if (summary.effectiveMatchCount == 0) summary.firstSequence = summary.lastSequence = sequence;
            else
            {
                summary.firstSequence = Math.Min(summary.firstSequence, sequence);
                summary.lastSequence = Math.Max(summary.lastSequence, sequence);
            }
            summary.effectiveMatchCount = prepared.MatchCount;
            if (classification.disposition == "allowed") summary.allowedCount++;
            else if (classification.disposition == "blocked")
            {
                summary.blockedCount++;
                if (summary.budgetApplicable) summary.overBudgetCount++;
            }
        }

        public static string Fingerprint(FlowConsoleRecord record) => FingerprintV1(record);

        // Historical evidence pins GUID, stack-line and whitespace normalization in this order.
        // A future algorithm requires a new method and fingerprint format identifier.
        public static string FingerprintV1(FlowConsoleRecord record)
        {
            if (record == null)
                return string.Empty;
            using var sha = SHA256.Create();
            return FingerprintV1(record, sha);
        }

        private static string FingerprintV1(FlowConsoleRecord record, SHA256 sha)
        {
            string source = (record.logType ?? string.Empty) + "\n"
                + (record.message ?? string.Empty) + "\n"
                + (record.stackTrace ?? string.Empty);
            return HashFingerprint(NormalizeFingerprintText(source), sha);
        }

        private static string FingerprintCachedStack(FlowConsoleRecord record, SHA256 sha,
            Dictionary<string, string> normalizedStacks, ref int cachedStackChars)
        {
            string prefix = (record.logType ?? string.Empty) + "\n" + (record.message ?? string.Empty);
            // The historical line-number regex can span the message/stack separator.
            // Keep the whole-record path whenever that boundary could participate.
            if (StackBoundaryPattern.IsMatch(prefix)) return FingerprintV1(record, sha);
            string stack = record.stackTrace ?? string.Empty;
            if (!normalizedStacks.TryGetValue(stack, out string normalizedStack))
            {
                normalizedStack = NormalizeFingerprintText(stack);
                long retainedChars = (long)stack.Length + normalizedStack.Length;
                if (normalizedStacks.Count < 2048 && retainedChars <= 128 * 1024
                    && retainedChars <= 4 * 1024 * 1024 - cachedStackChars)
                {
                    normalizedStacks.Add(stack, normalizedStack);
                    cachedStackChars += (int)retainedChars;
                }
            }
            string normalizedPrefix = NormalizeFingerprintText(prefix);
            string normalized = normalizedPrefix.Length == 0 ? normalizedStack
                : normalizedStack.Length == 0 ? normalizedPrefix : normalizedPrefix + " " + normalizedStack;
            return HashFingerprint(normalized, sha);
        }

        private static string NormalizeFingerprintText(string source)
        {
            if (HasGuidLayout(source)) source = GuidPattern.Replace(source, "{guid}");
            source = StackLinePattern.Replace(source, "${prefix}{line}");
            // .NET's non-ECMAScript \s is Char.IsWhiteSpace. Collapse each run to one
            // ASCII space and omit edge runs, exactly matching Regex.Replace(...).Trim().
            var normalized = new StringBuilder(source.Length);
            bool pendingSpace = false;
            foreach (char value in source)
            {
                if (char.IsWhiteSpace(value)) { pendingSpace = normalized.Length > 0; continue; }
                if (pendingSpace) normalized.Append(' ');
                normalized.Append(value); pendingSpace = false;
            }
            return normalized.ToString();
        }

        private static string HashFingerprint(string normalized, SHA256 sha)
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            const string hex = "0123456789abcdef";
            var encoded = new char[hash.Length * 2];
            for (int index = 0; index < hash.Length; index++)
            { encoded[index * 2] = hex[hash[index] >> 4]; encoded[index * 2 + 1] = hex[hash[index] & 15]; }
            return new string(encoded);
        }

        private static bool HasGuidLayout(string source)
        {
            // Only reject impossible layouts; the original regex still decides all
            // hexadecimal and Unicode word-boundary semantics.
            for (int dash = source.IndexOf('-'); dash >= 0; dash = source.IndexOf('-', dash + 1))
                if (dash >= 8 && dash + 28 <= source.Length
                    && source[dash + 5] == '-' && source[dash + 10] == '-' && source[dash + 15] == '-')
                    return true;
            return false;
        }

        private static void ValidateIntervals(List<FlowLogInterval> intervals, FlowLogPolicyResult result)
        {
            foreach (FlowLogInterval interval in intervals)
            {
                if (interval == null || interval.fromSequenceInclusive < 0
                    || interval.toSequenceExclusive <= interval.fromSequenceInclusive)
                {
                    result.policyValid = false;
                    FlowCatalog.Add(result.diagnostics, "LOG_INTERVAL_INVALID", "Log intervals must be non-empty half-open sequence ranges.");
                }
            }
        }

        private static List<PreparedRule> PrepareRules(
            IEnumerable<FlowLogRule> rules,
            FlowLogPolicyResult result)
        {
            var prepared = new List<PreparedRule>();
            var ids = new HashSet<string>(FlowCatalog.IdComparer);
            int index = 0;
            foreach (FlowLogRule rule in rules ?? Array.Empty<FlowLogRule>())
            {
                string id = FlowCatalog.NormalizeId(rule?.id);
                var summary = new FlowLogRuleSummary { index = index, ruleId = rule?.id ?? "",
                    action = rule?.action ?? "", maximumCount = rule?.maximumCount ?? -1 };
                result.ruleSummaries.Add(summary);
                if (rule == null || string.IsNullOrEmpty(id) || !ids.Add(id)
                    || (!IsAction(rule, "allow") && !IsAction(rule, "deny")) || rule.maximumCount < -1)
                {
                    result.policyValid = false;
                    FlowCatalog.Add(result.diagnostics, "LOG_RULE_INVALID", "Rule ID/action/budget is invalid.", id, index++);
                    continue;
                }

                try
                {
                    prepared.Add(new PreparedRule
                    {
                        Rule = rule,
                        MessageRegex = Compile(rule.messageRegex),
                        StackRegex = Compile(rule.stackRegex),
                        Summary = summary,
                    });
                    summary.valid = true;
                    summary.budgetApplicable = IsAction(rule, "allow") && rule.maximumCount >= 0;
                }
                catch (ArgumentException ex)
                {
                    result.policyValid = false;
                    FlowCatalog.Add(result.diagnostics, "LOG_RULE_REGEX_INVALID", ex.Message, id, index);
                }
                index++;
            }
            return prepared;
        }

        private static Regex Compile(string pattern) => string.IsNullOrWhiteSpace(pattern)
            ? null
            : new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        private static void EvaluateEvidence(FlowLogEvidence evidence, FlowLogPolicyResult result)
        {
            bool explicitIdentityMatches = evidence.identityMatches
                && (string.IsNullOrEmpty(evidence.expectedSessionId)
                    || string.Equals(evidence.expectedSessionId, evidence.actualSessionId, StringComparison.Ordinal));
            result.evidenceComplete = explicitIdentityMatches
                && evidence.pagesComplete
                && evidence.readSucceeded
                && evidence.writeSucceeded
                && !evidence.timedOut
                && evidence.lostRecordCount == 0;
            if (!result.evidenceComplete)
                FlowCatalog.Add(result.diagnostics, "LOG_EVIDENCE_INCOMPLETE", "Console evidence is incomplete: " + (evidence.detail ?? string.Empty));
        }

        private static FlowLogContext ResolveContext(
            long sequence,
            List<FlowLogInterval> intervals,
            FlowLogPolicyResult result)
        {
            List<FlowLogInterval> matches = intervals
                .Where(item => item != null
                    && sequence >= item.fromSequenceInclusive
                    && sequence < item.toSequenceExclusive)
                .ToList();
            string[] phases = matches.Select(item => item.phaseId)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(FlowCatalog.IdComparer)
                .ToArray();
            string[] cases = matches.Select(item => item.caseId)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(FlowCatalog.IdComparer)
                .ToArray();
            if (phases.Length > 1 || cases.Length > 1)
            {
                result.policyValid = false;
                FlowCatalog.Add(result.diagnostics, "LOG_CONTEXT_CONFLICT", "A Console sequence belongs to conflicting phase or Case contexts.", sequence.ToString());
            }
            return new FlowLogContext
            {
                known = matches.Count > 0,
                phaseId = phases.FirstOrDefault() ?? string.Empty,
                caseId = cases.FirstOrDefault() ?? string.Empty,
            };
        }

        private static bool Matches(PreparedRule prepared, FlowConsoleRecord record, FlowLogContext context)
        {
            FlowLogRule rule = prepared.Rule;
            if (!MatchesAny(rule.levels, record.logType)) return false;
            bool phaseScoped = rule.phaseIds != null && rule.phaseIds.Length > 0;
            bool caseScoped = rule.caseIds != null && rule.caseIds.Length > 0;
            if ((phaseScoped || caseScoped) && !context.known) return false;
            if (phaseScoped && !MatchesAny(rule.phaseIds, context.phaseId)) return false;
            if (caseScoped && !MatchesAny(rule.caseIds, context.caseId)) return false;
            if (!string.IsNullOrEmpty(rule.messageContains)
                && (record.message ?? string.Empty).IndexOf(rule.messageContains, StringComparison.Ordinal) < 0) return false;
            if (prepared.MessageRegex != null && !prepared.MessageRegex.IsMatch(record.message ?? string.Empty)) return false;
            if (!string.IsNullOrEmpty(rule.stackContains)
                && (record.stackTrace ?? string.Empty).IndexOf(rule.stackContains, StringComparison.Ordinal) < 0) return false;
            if (prepared.StackRegex != null && !prepared.StackRegex.IsMatch(record.stackTrace ?? string.Empty)) return false;
            return true;
        }

        private static bool MatchesAny(string[] values, string actual) => values == null || values.Length == 0
            || values.Any(value => FlowCatalog.IdComparer.Equals(value?.Trim(), actual?.Trim()));

        private static bool IsAction(FlowLogRule rule, string action) =>
            rule != null && FlowCatalog.IdComparer.Equals(rule.action?.Trim(), action);

        private static bool IsErrorLevel(string level) =>
            FlowCatalog.IdComparer.Equals(level, "Error")
            || FlowCatalog.IdComparer.Equals(level, "Exception")
            || FlowCatalog.IdComparer.Equals(level, "Assert");

        private static void AddFingerprint(
            Dictionary<string, FlowLogFingerprintCount> counts,
            FlowConsoleRecord record,
            string fingerprint)
        {
            if (!counts.TryGetValue(fingerprint, out FlowLogFingerprintCount item))
            {
                item = new FlowLogFingerprintCount
                {
                    fingerprint = fingerprint,
                    level = record.logType,
                    firstSequence = record.sequence,
                    lastSequence = record.sequence,
                };
                counts.Add(fingerprint, item);
            }
            item.count++;
            item.lastSequence = record.sequence;
        }
    }
}
