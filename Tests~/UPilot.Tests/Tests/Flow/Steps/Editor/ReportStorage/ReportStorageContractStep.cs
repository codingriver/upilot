#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.report_storage_contract", Subtitle = "验证报告存储与证据还原", Description = "验证紧凑证据存储、旧版报告读取，以及 Capture 数据的精确重建。")]
    public sealed class ReportStorageContractStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private static FlowArgumentSchema Schema => new FlowArgumentSchema().String("fixture", "", maxLength: 256)
            .String("previousSuite", "", maxLength: 256).String("captureRecords", "", maxLength: 256)
            .String("capturePolicy", "", maxLength: 256);
        private Task _work;
        private CancellationTokenSource _cancel;
        private bool _observed;
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", argumentSchema = Schema.ToJson(), inputSchema = "{}", outputSchema = "{}",
            allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor" }, recoverySupport = "unsupported"
        };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try
            {
                string fixture = Schema.Read(arguments).String("fixture");
                if (fixture != "" && (Path.IsPathRooted(fixture) || fixture.Contains("..") || fixture.Contains('\\')
                    || !fixture.StartsWith("Logs/UPilot/Development/report-compaction/", StringComparison.Ordinal)))
                    return ValidationError("REPORT_FIXTURE_PATH", "Fixture must be under the task's project-local development directory.");
                string previous = Schema.Read(arguments).String("previousSuite");
                if (previous != "" && (Path.IsPathRooted(previous) || previous.Contains("..") || previous.Contains('\\')
                    || !previous.StartsWith("Logs/UPilot/Reports/Flow/", StringComparison.Ordinal)
                    || !previous.EndsWith("/suite-summary.json", StringComparison.Ordinal)))
                    return ValidationError("REPORT_SUITE_PATH", "Previous suite must be a project-local Flow report.");
                string captureRecords = Schema.Read(arguments).String("captureRecords");
                if (captureRecords != "" && (Path.IsPathRooted(captureRecords) || captureRecords.Contains("..") || captureRecords.Contains('\\')
                    || !captureRecords.StartsWith("Logs/UPilot/Development/report-compaction/", StringComparison.Ordinal)
                    || !captureRecords.EndsWith(".jsonl", StringComparison.Ordinal)))
                    return ValidationError("REPORT_CAPTURE_RECORDS_PATH", "Captured records must be in the isolated development directory.");
                string capturePolicy = Schema.Read(arguments).String("capturePolicy");
                if (capturePolicy != "" && (captureRecords == "" || Path.IsPathRooted(capturePolicy) || capturePolicy.Contains("..") || capturePolicy.Contains('\\')
                    || !capturePolicy.StartsWith("Logs/UPilot/Development/report-compaction/", StringComparison.Ordinal)
                    || !capturePolicy.EndsWith(".json", StringComparison.Ordinal)))
                    return ValidationError("REPORT_CAPTURE_POLICY_PATH", "Frozen policy requires matching isolated captured records.");
                return ValidationOk();
            }
            catch (FormatException error) { return ValidationError("REPORT_FIXTURE_ARGUMENT", error.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
            => ProposePhase(runId, instanceId, "contract", "acceptance.report-storage", arguments);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "acceptance.report-storage");
            if (_work != null) throw new InvalidOperationException("Contract was already dispatched.");
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string fixture = Schema.Read(phase.PayloadJson).String("fixture");
            string previousSuite = Schema.Read(phase.PayloadJson).String("previousSuite");
            string captureRecords = Schema.Read(phase.PayloadJson).String("captureRecords");
            string capturePolicy = Schema.Read(phase.PayloadJson).String("capturePolicy");
            string output = Path.Combine(projectRoot, "Logs/UPilot/Development/report-compaction", phase.RunId);
            _cancel = new CancellationTokenSource(); var token = _cancel.Token;
            long deadline = phase.DeadlineUtcMs;
            void Guard()
            {
                token.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline) throw new TimeoutException("Original contract phase expired.");
            }
            // These deliberately scoped records test preserved stacks and allowed Error evidence.
            Debug.Log("REPORT_STORAGE_NORMAL_A " + new string('x', 1024));
            Debug.LogWarning("REPORT_STORAGE_EXPECTED_WARNING");
            Debug.LogError("REPORT_STORAGE_EXPECTED_ERROR");
            Debug.Log("REPORT_STORAGE_NORMAL_B " + new string('y', 1024));
            _work = Task.Run(async () => {
                VerifyPureContracts(Guard);
                VerifyPersistenceContracts(output, Guard);
                await VerifyPolicyComputation(output, Guard, token, captureRecords == "" ? null : Path.Combine(projectRoot, captureRecords),
                    capturePolicy == "" ? null : Path.Combine(projectRoot, capturePolicy));
                VerifyCaptureHashes(projectRoot, output, Guard, token);
                if (fixture != "") VerifyLegacyFixture(Path.Combine(projectRoot, fixture), output, Guard);
                if (previousSuite != "") await VerifySdkEvidence(projectRoot, previousSuite, Guard, token);
                Guard();
            }, token);
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_work?.IsCompleted == true && !_observed)
            {
                _observed = true;
                try { _work.GetAwaiter().GetResult(); Succeed(); }
                catch (Exception error) { Debug.LogException(error); Fail("REPORT_STORAGE_CONTRACT_FAILED", error.Message, error.ToString()); }
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments) => _cancel?.Cancel();
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            _cancel?.Cancel();
            if (_work != null && !_work.IsCompleted) return ResultJson("Running");
            if (_work != null && !_observed)
            {
                try { _work.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                catch (Exception error) { Debug.LogException(error); return ResultJson("Failed", "REPORT_STORAGE_WORKER_FAILED"); }
                _observed = true;
            }
            _cancel?.Dispose(); _cancel = null;
            return ResultJson("Succeeded");
        }
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidDataException("REPORT_STORAGE_ASSERT: " + message); }
        private static object InvokePolicy(MethodInfo method, params object[] arguments)
        {
            try { return method.Invoke(null, arguments); }
            catch (TargetInvocationException error) { throw error.InnerException ?? error; }
        }
        private static async Task VerifyPolicyComputation(string output, Action guard, CancellationToken token, string captureRecords, string capturePolicy)
        {
            var evaluate = typeof(FlowLogPolicy).GetMethod("EvaluateGuarded", BindingFlags.NonPublic | BindingFlags.Static);
            var encode = typeof(FlowConsolePolicyStorage).GetMethod("EncodeGuarded", BindingFlags.NonPublic | BindingFlags.Static);
            var records = captureRecords != null ? File.ReadLines(captureRecords, new UTF8Encoding(false, true)).Select(line => {
                guard(); return JsonUtility.FromJson<FlowConsoleRecord>(line);
            }).ToArray() : Enumerable.Range(0, 30000).Select(index => new FlowConsoleRecord {
                sequence = index, logType = index % 17 == 0 ? "Warning" : "Log",
                message = "中文😀 " + index + " 01234567-89ab-cdef-0123-456789abcdef\n\t" + new string('x', 192),
                stackTrace = string.Concat(Enumerable.Repeat(" at Module.Method () in Assets/Test.cs:" + (index + 1) + "\n", 32))
            }).ToArray();
            var edgeRecords = new[] {
                new FlowConsoleRecord { logType = null, message = null, stackTrace = null },
                new FlowConsoleRecord { logType = "\u0085", message = "\t\r\n\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000", stackTrace = "" },
                new FlowConsoleRecord { logType = " line", message = "\t123\n.CS:٤٢\nline\u00a0７\n", stackTrace = "\ufeff\u180e\u200b\u200c\u200d\u2060" },
                new FlowConsoleRecord { logType = "Log", message = "_01234567-89ab-cdef-0123-456789abcdef_ 01234567-89ab-cdef-0123-456789abcdef", stackTrace = "A.CS:1\nline 2\nfilename.cs:3x\n" }
            };
            edgeRecords = edgeRecords.Concat(new[] {
                new FlowConsoleRecord { logType = "Log", message = "line", stackTrace = "123 at file.cs:42" },
                new FlowConsoleRecord { logType = "line", message = " \t", stackTrace = "\u00a0٤٢" },
                new FlowConsoleRecord { logType = "Log", message = "INLINE ", stackTrace = "123" },
                new FlowConsoleRecord { logType = "Log", message = "prefix line\r\n\t", stackTrace = "\n１２３\tline 5" },
                new FlowConsoleRecord { logType = "Log", message = "line\u200b", stackTrace = "123" },
                new FlowConsoleRecord { logType = "Log", message = "line", stackTrace = "" },
                new FlowConsoleRecord { logType = "", message = "", stackTrace = "\r\n A.cs:3 line 45 \t" },
                new FlowConsoleRecord { logType = "Log", message = "different", stackTrace = "\r\n A.cs:3 line 45 \t" }
            }).ToArray();
            VerifyNormalizationCosts(records.Take(128).ToArray(), output, guard);
            foreach (var record in records.Take(128).Concat(edgeRecords))
            {
                guard();
                string source = record.logType + "\n" + record.message + "\n" + record.stackTrace;
                source = Regex.Replace(source, @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", "{guid}", RegexOptions.CultureInvariant);
                source = Regex.Replace(source, @"(?<prefix>(?:\.cs:|\bline\s+))\d+\b", match => match.Groups["prefix"].Value + "{line}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                source = Regex.Replace(source, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
                using var sha = SHA256.Create();
                string expected = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(source)).Select(value => value.ToString("x2")));
                Check(FlowLogPolicy.FingerprintV1(record) == expected, "compiled normalization retains historical fingerprint bytes");
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var policy = (FlowLogPolicyResult)InvokePolicy(evaluate, records, null, null, new FlowLogEvidence(), null, guard);
            long evaluateMs = timer.ElapsedMilliseconds;
            var document = new FlowConsolePolicyDocument {
                runId = "policy-contract", sessionId = "policy-contract", fromSequenceInclusive = 0,
                toSequenceExclusive = records.Length, policy = policy };
            timer.Restart();
            string encoded = (string)InvokePolicy(encode, document, null, guard);
            long encodeMs = timer.ElapsedMilliseconds;
            Check(policy.policyValid && policy.evidenceComplete && policy.totalCount == records.Length
                && policy.passed && policy.blockedCount == 0 && policy.errorLevelCount == records.Count(record => new[] { "Error", "Exception", "Assert" }.Contains(record.logType, StringComparer.OrdinalIgnoreCase))
                && policy.allowedCount == 0 && policy.ignoredCount + policy.blockedCount == records.Length,
                "every large Capture record is classified");
            for (int index = 0; index < records.Length; index++)
            {
                guard();
                Check(policy.classifications[index].fingerprint == FlowLogPolicy.FingerprintV1(records[index]),
                    "every optimized fingerprint matches the uncached whole-record algorithm at " + index);
            }
            var edgePolicy = FlowLogPolicy.Evaluate(edgeRecords, null, null);
            for (int index = 0; index < edgeRecords.Length; index++)
                Check(edgePolicy.classifications[index].fingerprint == FlowLogPolicy.FingerprintV1(edgeRecords[index]),
                    "cached stacks preserve Unicode and cross-field line-number boundaries at " + index);
            Check(encoded == FlowConsolePolicyStorage.Encode(document, null), "guarded encoding preserves exact canonical bytes");
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "policy-timing.json"),
                "{\"records\":" + records.Length + ",\"evaluateMs\":" + evaluateMs + ",\"encodeMs\":" + encodeMs + "}", new UTF8Encoding(false));
            VerifyEncodingRanges(guard);
            if (capturePolicy != null)
            {
                guard();
                string historicalJson = File.ReadAllText(capturePolicy, new UTF8Encoding(false, true));
                var historical = FlowJsonCodec.ParseObject(historicalJson);
                var restoredPolicy = FlowConsolePolicyStorage.Expand(historicalJson, records);
                var artifacts = historical.Element("captureArtifacts").Elements().Select(item => new FlowReportArtifact {
                    kind = item.Element("kind").Value, projectRelativePath = item.Element("file").Element("path").Value,
                    bytes = long.Parse(item.Element("file").Element("bytes").Value, System.Globalization.CultureInfo.InvariantCulture),
                    sha256 = item.Element("file").Element("sha256").Value }).ToArray();
                var historicalDocument = new FlowConsolePolicyDocument {
                    runId = historical.Element("runId").Value, sessionId = historical.Element("sessionId").Value,
                    fromSequenceInclusive = long.Parse(historical.Element("fromSequenceInclusive").Value, System.Globalization.CultureInfo.InvariantCulture),
                    toSequenceExclusive = long.Parse(historical.Element("toSequenceExclusive").Value, System.Globalization.CultureInfo.InvariantCulture), policy = restoredPolicy };
                timer.Restart();
                string roundtrip = (string)InvokePolicy(encode, historicalDocument, artifacts, guard);
                long historicalEncodeMs = timer.ElapsedMilliseconds;
                Check(roundtrip == historicalJson, "historical real Capture policy retains exact canonical bytes and every range");
                File.WriteAllText(Path.Combine(output, "historical-policy-timing.json"),
                    "{\"records\":" + records.Length + ",\"encodeMs\":" + historicalEncodeMs + ",\"bytesEquivalent\":true}", new UTF8Encoding(false));
            }
            foreach (bool encoding in new[] { false, true })
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var release = new ManualResetEventSlim(false);
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var originalObservationDeadline = Task.Delay(5000);
                void SuspendedGuard()
                {
                    guard(); started.TrySetResult(true);
                    if (!release.Wait(TimeSpan.FromSeconds(5), cancel.Token)) throw new TimeoutException("Contract release expired.");
                    cancel.Token.ThrowIfCancellationRequested();
                }
                var original = Task.Run(() => encoding
                    ? InvokePolicy(encode, document, null, (Action)SuspendedGuard)
                    : InvokePolicy(evaluate, records, null, null, new FlowLogEvidence(), null, (Action)SuspendedGuard), cancel.Token);
                try
                {
                    await Task.WhenAny(started.Task, originalObservationDeadline);
                    Check(started.Task.IsCompleted && !original.IsCompleted, "production policy call really suspends before cancellation");
                    cancel.Cancel();
                    await Task.WhenAny(original, originalObservationDeadline);
                    Check(original.IsCompleted, "original policy worker terminates under the same observation deadline");
                    bool canceled = false;
                    try { await original; }
                    catch (OperationCanceledException) { canceled = true; }
                    Check(canceled, "original owner cancellation is retained");
                }
                finally
                {
                    release.Set(); cancel.Cancel();
                    await Task.WhenAny(original, originalObservationDeadline);
                    Check(original.IsCompleted, "test-owned worker cleanup completes");
                }
                int checks = 0; bool expired = false;
                void ExpiredGuard() { guard(); if (++checks == 3) throw new TimeoutException("Original policy deadline expired."); }
                try
                {
                    if (encoding) InvokePolicy(encode, document, null, (Action)ExpiredGuard);
                    else InvokePolicy(evaluate, records, null, null, new FlowLogEvidence(), null, (Action)ExpiredGuard);
                }
                catch (TimeoutException) { expired = true; }
                Check(expired && checks == 3, "deadline expiry stops the original calculation without replay");
            }
        }
        private static void VerifyNormalizationCosts(FlowConsoleRecord[] records, string output, Action guard)
        {
            var sources = records.Select(record => record.logType + "\n" + record.message + "\n" + record.stackTrace).ToArray();
            var guid = (Regex)typeof(FlowLogPolicy).GetField("GuidPattern", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var stack = (Regex)typeof(FlowLogPolicy).GetField("StackLinePattern", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var guidNormalized = sources.Select(source => { guard(); return guid.Replace(source, "{guid}"); }).ToArray();
            long guidMs = timer.ElapsedMilliseconds;
            timer.Restart();
            var evaluatorNormalized = guidNormalized.Select(source => {
                guard(); return stack.Replace(source, match => match.Groups["prefix"].Value + "{line}");
            }).ToArray();
            long evaluatorMs = timer.ElapsedMilliseconds;
            timer.Restart();
            var templateNormalized = guidNormalized.Select(source => { guard(); return stack.Replace(source, "${prefix}{line}"); }).ToArray();
            long templateMs = timer.ElapsedMilliseconds;
            Check(evaluatorNormalized.SequenceEqual(templateNormalized), "replacement template preserves every historical prefix");
            timer.Restart();
            foreach (var record in records) { guard(); FlowLogPolicy.FingerprintV1(record); }
            long fingerprintMs = timer.ElapsedMilliseconds;
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "normalization-timing.json"),
                "{\"sampleRecords\":" + records.Length + ",\"sourceChars\":" + sources.Sum(source => source.Length)
                + ",\"guidMs\":" + guidMs + ",\"stackEvaluatorMs\":" + evaluatorMs
                + ",\"stackTemplateMs\":" + templateMs + ",\"fingerprintMs\":" + fingerprintMs + "}", new UTF8Encoding(false));
        }
        private static void VerifyEncodingRanges(Action guard)
        {
            var records = Enumerable.Range(0, 7).Select(index => new FlowConsoleRecord { sequence = index < 5 ? index : index + 1, logType = "Log" }).ToArray();
            var policy = FlowLogPolicy.Evaluate(records, null, null, new FlowLogEvidence { pagesComplete = false, lostRecordCount = 1 });
            for (int index = 0; index < records.Length; index++)
            {
                var row = policy.classifications[index];
                row.context = new FlowLogContext { phaseId = index < 2 ? null : "", caseId = "case", known = index >= 4 };
                row.reason = index == 3 ? null : "Level is not blocking by default.";
                row.ruleId = index == 4 ? "rule" : index % 2 == 0 ? "" : null;
            }
            guard();
            string encoded = FlowConsolePolicyStorage.Encode(new FlowConsolePolicyDocument { runId = "ranges", sessionId = "ranges",
                fromSequenceInclusive = 0, toSequenceExclusive = 8, policy = policy }, null);
            var root = FlowJsonCodec.ParseObject(encoded);
            string[] Ranges(string name) => root.Element(name).Elements()
                .Select(item => item.Element("fromSequenceInclusive").Value + ":" + item.Element("toSequenceExclusive").Value).ToArray();
            Check(Ranges("contextRanges").SequenceEqual(new[] { "0:2", "2:4", "4:5", "6:8" }), "independent context ranges preserve null, empty, flags and gaps");
            Check(Ranges("decisionRanges").SequenceEqual(new[] { "0:3", "3:4", "4:5", "6:8" }), "independent decisions preserve detail, optional rule and gaps");
            var expanded = FlowConsolePolicyStorage.Expand(encoded, records);
            for (int index = 0; index < records.Length; index++)
            {
                var before = policy.classifications[index]; var after = expanded.classifications[index];
                Check(before.context.phaseId == after.context.phaseId && before.context.caseId == after.context.caseId
                    && before.context.known == after.context.known && before.reason == after.reason
                    && (string.IsNullOrEmpty(before.ruleId) ? "" : before.ruleId) == after.ruleId, "range roundtrip preserves each record");
            }
            Reject(() => FlowConsolePolicyStorage.Encode(new FlowConsolePolicyDocument { runId = "ranges", sessionId = "ranges",
                fromSequenceInclusive = 0, toSequenceExclusive = 7, policy = policy }, null), "range outside original capture bounds");
            guard();
        }
        private static void Reject(Action action, string name)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            catch (FormatException) { return; }
            throw new InvalidDataException("Expected rejection: " + name);
        }
        private static void VerifyCaptureHashes(string projectRoot, string output, Action guard, CancellationToken token)
        {
            string directory = Path.Combine(output, "capture-hashes");
            Directory.CreateDirectory(directory);
            byte[] first = Encoding.UTF8.GetBytes(new string('a', 131073));
            byte[] second = Encoding.UTF8.GetBytes(new string('b', 65537));
            var manifest = new ConsoleCaptureManifest {
                sessionId = "capture-hash-contract", ownerId = "contract", requestKey = "hashes",
                finishedAtUtcMs = 1, nextSequence = 2, segmentCount = 2,
                fileBytes = first.LongLength + second.LongLength, sha256 = Hash(first.Concat(second).ToArray()),
                directory = directory, manifestPath = Path.Combine(directory, "session.json"),
                summaryPath = Path.Combine(directory, "summary.json"), jsonlPath = Path.Combine(directory, "console.jsonl")
            };
            string expected = JsonUtility.ToJson(manifest);
            File.WriteAllText(manifest.manifestPath, expected, new UTF8Encoding(false));
            File.WriteAllText(manifest.summaryPath, expected, new UTF8Encoding(false));
            File.WriteAllBytes(manifest.jsonlPath, first);
            string secondPath = Path.Combine(directory, "console.0001.jsonl");
            File.WriteAllBytes(secondPath, second);
            var verifier = typeof(UPilotConsoleCaptureApi).Assembly.GetType("CodingRiver.UPilot.Flow.UPilotCaptureFileVerifier")
                .GetMethod("VerifyStoppedFilesFrozen", BindingFlags.NonPublic | BindingFlags.Static);
            FlowReportArtifact[] Verify(Action originalGuard, Action<FlowReportArtifact[]> register = null)
            {
                // The first six arguments are the contract under test. Later optional projections
                // use the verifier's declared defaults; an unexpected required parameter must fail.
                var optional = verifier.GetParameters().Skip(6).Select(parameter => parameter.IsOptional
                    ? parameter.DefaultValue : throw new InvalidOperationException("Unexpected required Capture verifier parameter: " + parameter.Name));
                var args = new object[] { manifest, expected, projectRoot, register, token, originalGuard }.Concat(optional).ToArray();
                try { return (FlowReportArtifact[])verifier.Invoke(null, args); }
                catch (TargetInvocationException error) when (error.InnerException != null)
                { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
            }
            bool locked = false;
            var artifacts = Verify(guard, files => {
                try { using var writer = new FileStream(manifest.jsonlPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                catch (IOException) { locked = true; }
            });
            Check(locked && artifacts.Length == 4, "Capture inventory stays locked through registration");
            Check(artifacts.Single(file => file.path == Path.GetFullPath(manifest.jsonlPath)).sha256 == Hash(first)
                && artifacts.Single(file => file.path == Path.GetFullPath(secondPath)).sha256 == Hash(second), "exact individual segment hashes");
            int checks = 0; bool canceled = false;
            try { Verify(() => { guard(); if (++checks == 8) throw new OperationCanceledException(); }); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "original owner cancellation is observed inside file verification");
            using (var writer = new FileStream(manifest.jsonlPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
            second[0] = (byte)'c'; File.WriteAllBytes(secondPath, second);
            Reject(() => Verify(guard), "same-length segment tampering");
            second[0] = (byte)'b'; File.WriteAllBytes(secondPath, second);
            File.WriteAllText(manifest.summaryPath, expected.Replace("capture-hash-contract", "another-capture"), new UTF8Encoding(false));
            Reject(() => Verify(guard), "Capture identity mismatch");
            File.WriteAllText(manifest.summaryPath, expected, new UTF8Encoding(false));
            File.Move(secondPath, secondPath + ".missing");
            try { Reject(() => Verify(guard), "missing segment"); }
            finally { File.Move(secondPath + ".missing", secondPath); }
            guard();
        }
        private static void VerifyPureContracts(Action guard)
        {
            guard();
            // A real authored map can have thousands of entries even for one selected Case.
            // Construct the independent canonical expectation directly, including keys that
            // cannot be XML element names and multiple source paths/coordinate combinations.
            var largeMap = new StringBuilder("{");
            for (int index = 0; index < 4096; index++)
            {
                guard();
                if (index != 0) largeMap.Append(',');
                largeMap.Append("\"/cases/~1雪😀/node ").Append(index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\":{\"column\":").Append(index % 17).Append(",\"line\":").Append(index)
                    .Append(",\"sourcePath\":\"Assets/").Append(index % 2 == 0 ? "a" : "z").Append(".flow.json\"}");
            }
            string expectedLargeMap = largeMap.Append('}').ToString();
            string compactLargeMap = FlowSourceMapStorage.Compact(expectedLargeMap);
            Check(FlowSourceMapStorage.Expand(compactLargeMap) == expectedLargeMap,
                "all 4096 authored keys, Unicode, paths and coordinates survive exact roundtrip");
            Check(FlowSourceMapStorage.Expand(new string(compactLargeMap.ToCharArray())) == expectedLargeMap,
                "warm expansion is keyed by exact immutable content, including a detached string");
            const string duplicateEntry = "\"duplicate\":{\"sourcePath\":\"Assets/a.flow.json\"}";
            Reject(() => FlowSourceMapStorage.Compact("{" + duplicateEntry + "," + duplicateEntry + "}"),
                "duplicate authored source-map keys are rejected before append");
            Reject(() => FlowSourceMapStorage.Expand(compactLargeMap.Replace("\"entries\":{",
                "\"entries\":{\"duplicate\":{},\"duplicate\":{},")), "duplicate compact entries remain invalid");
            Reject(() => FlowSourceMapStorage.Expand(compactLargeMap.Replace("\"column\":16", "\"column\":17")),
                "large source-map coordinate tampering fails expanded hash verification");
            const string map = "{\"a\":{\"column\":7,\"line\":3,\"sourcePath\":\"Assets/中文.flow.json\"},\"b\":{\"column\":2,\"line\":11,\"sourcePath\":\"Assets/中文.flow.json\"}}";
            Check(FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(map)) == map, "source-map coordinates and Unicode");
            Reject(() => FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(map).Replace("\"line\":11", "\"line\":12")), "source-map hash");
            Check(FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact("{}")) == "{}", "empty source-map");
            Check(FlowSourceMapStorage.Expand(compactLargeMap) == expectedLargeMap, "replacement does not cross-contaminate maps");
            string oversizedMap = "{\"a\":{\"sourcePath\":\"" + new string('x', 1024 * 1024) + "\"}}";
            Check(FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(oversizedMap)) == oversizedMap,
                "uncached oversized map retains exact behavior");
            var mapType = typeof(FlowSourceMapStorage);
            object mapGate = mapType.GetField("ExpansionGate", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            lock (mapGate)
            {
                string saved = (string)mapType.GetField("_compactText", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                string cachedExpansion = (string)mapType.GetField("_expandedText", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                Check((saved?.Length ?? 0) + (cachedExpansion?.Length ?? 0) <= 1024 * 1024, "source-map retained text stays bounded");
            }
            const string optionalMap = "{\"a\":{\"sourcePath\":\"Assets/z.flow.json\"},\"b\":{\"line\":3,\"sourcePath\":\"Assets/a.flow.json\"},\"c\":{\"column\":2,\"sourcePath\":\"Assets/z.flow.json\"},\"d\":{\"column\":0,\"line\":0,\"sourcePath\":\"Assets/a.flow.json\"}}";
            Check(FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(optionalMap)) == optionalMap,
                "optional coordinates preserve presence, zeros and sorted source indices");
            foreach (string value in new[] { "-1", "1.5", "\"3\"", "null" })
                Reject(() => FlowSourceMapStorage.Compact("{\"a\":{\"line\":" + value + ",\"sourcePath\":\"Assets/a.flow.json\"}}"), "invalid optional coordinate " + value);
            Reject(() => FlowSourceMapStorage.Compact("{\"a\":{\"extra\":1,\"sourcePath\":\"Assets/a.flow.json\"}}"), "unknown source field");
            Reject(() => FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(optionalMap).Replace("\"line\":3", "\"line\":4")), "optional map hash");
            var records = new[] {
                new FlowConsoleRecord { sequence = 0, logType = "Log", message = "中文😀\nfull text", stackTrace = "A.cs:123", threadId = 7 },
                new FlowConsoleRecord { sequence = 2, logType = "Error", message = "original error", stackTrace = "complete\nstack" }
            };
            var result = FlowLogPolicy.Evaluate(records, System.Array.Empty<FlowLogInterval>(), new[] { new FlowLogRule { id = "contract-error", action = "deny", levels = new[] { "Error" } } },
                new FlowLogEvidence { pagesComplete = false, lostRecordCount = 1 });
            string policy = FlowConsolePolicyStorage.Encode(new FlowConsolePolicyDocument {
                runId = "run", sessionId = "session", fromSequenceInclusive = 0, toSequenceExclusive = 3, policy = result }, null);
            var expanded = FlowConsolePolicyStorage.Expand(policy, records);
            Check(!expanded.evidenceComplete && !expanded.passed && expanded.blockedCount == 1 && expanded.totalCount == 2, "gaps and blocked evidence");
            Check(expanded.classifications[0].record.message == records[0].message
                && expanded.classifications[1].record.stackTrace == records[1].stackTrace, "full original text");
            Reject(() => FlowConsolePolicyStorage.Expand(policy, new[] { records[0] }), "missing record");
            Reject(() => FlowConsolePolicyStorage.Expand(policy, records.Reverse()), "record order");
            Reject(() => FlowConsolePolicyStorage.Validate(policy.Replace("upilot-log-fingerprint/1", "upilot-log-fingerprint/99")), "algorithm version");
            Reject(() => FlowConsolePolicyStorage.Validate(policy.Replace("\"blockedCount\":1", "\"blockedCount\":0")), "counter mismatch");
            Reject(() => FlowConsolePolicyStorage.Validate(policy.Replace("\"evidenceComplete\":false", "\"evidenceComplete\":true")), "complete evidence cannot contain a gap");
            guard();
        }

        [Serializable] private sealed class GraphSample
        {
            public string value;
            public GraphSample child;
            public GraphSample[] items;
            [NonSerialized] public Action excluded;
        }
        private sealed class GraphPolicy : IFlowDtoGraphPolicy
        {
            internal bool allowType = true, includeChild = true;
            public bool IsDtoType(Type type) => allowType && type == typeof(GraphSample);
            public bool IncludesField(FieldInfo field) => includeChild || field.Name != "child";
        }
        private static void VerifyPersistenceContracts(string output, Action guard)
        {
            guard();
            var policy = new GraphPolicy();
            var shared = new GraphSample { value = "原始😀" };
            var graph = new GraphSample { value = "root", child = shared, items = new[] { shared, shared }, excluded = () => { } };
            var copy = FlowDtoGraph.Copy(graph, policy);
            Check(copy != graph && copy.child != shared && copy.items != graph.items && copy.items[0] != copy.items[1]
                && copy.child.value == "原始😀" && copy.excluded == null, "DTO copy preserves values without sharing mutable nodes");
            copy.child.value = "changed";
            Check(shared.value == "原始😀", "DTO copy remains detached");
            policy.allowType = false;
            Reject(() => FlowDtoGraph.Check(graph, policy), "metadata cache must not cache a policy's type permission");
            policy.allowType = true; shared.child = shared; policy.includeChild = false;
            FlowDtoGraph.Check(graph, policy);
            policy.includeChild = true;
            Reject(() => FlowDtoGraph.Check(graph, policy), "cached metadata must still detect cycles and changed field permission");
            shared.child = null;
            Reject(() => FlowDtoGraph.Check(new GraphSample[65537], policy), "collection bound survives caching");

            const string schema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\"}},\"required\":[\"value\"],\"additionalProperties\":false}";
            string metadata = "{\"supportsBoundInputs\":true,\"inputSchema\":" + schema + "}";
            FlowPlan Plan(int first) {
                var nodes = Enumerable.Range(0, 256).Select(i => (FlowNode)new FlowAction("binding-" + i, "contract", "contract.type", "revision",
                    "{}", "json", metadata, "{\"value\":{\"input\":{\"name\":\"value\"}}}", 1000, 1000, 100, false)).ToArray();
                return new FlowPlan("binding contract", new[] { new FlowCase("case", schema, "{}",
                    new FlowSequence("normal", nodes, 512000), new FlowSequence("finally", Array.Empty<FlowNode>(), 0), 600000) },
                    new FlowSuite(new[] { new FlowCaseSelection("one", "case", "{\"value\":" + first + "}", 600000),
                        new FlowCaseSelection("two", "case", "{\"value\":2}", 600000) }), "{}", "{}", "{}", 1800000, 1800000, "{}", new string('a', 64));
            }
            var plan = Plan(1);
            var cached = (FlowPredicateEvaluator)Activator.CreateInstance(typeof(FlowPredicateEvaluator),
                BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { plan }, null);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 256; i++) {
                guard();
                string selected = i % 2 == 0 ? "one" : "two";
                var scope = new FlowPredicateScope("run-" + i, selected, "case", "activation-" + i);
                var actual = cached.ResolveActionBindings(plan, "binding-" + i, scope, null);
                var expected = new FlowPredicateEvaluator().ResolveActionBindings(plan, "binding-" + i, scope, null);
                Check(actual.Ok && expected.Ok && actual.InputsJson == expected.InputsJson && actual.InputsSha256 == expected.InputsSha256
                    && actual.SourcesJson == expected.SourcesJson && actual.SourcesSha256 == expected.SourcesSha256,
                    "cached AST preserves current selection, activation and provenance " + i);
                Check(actual.InputsJson == (i % 2 == 0 ? "{\"value\":1}" : "{\"value\":2}"), "independent selected value");
            }
            Check(!cached.ResolveActionBindings(plan, "binding-0", new FlowPredicateScope("run", "one", "wrong-case", "activation"), null).Ok,
                "AST cache cannot bypass exact scope validation");
            var other = cached.ResolveActionBindings(Plan(9), "binding-0", new FlowPredicateScope("other-run", "one", "case", "other-activation"), null);
            Check(other.Ok && other.InputsJson == "{\"value\":9}", "same IDs in another plan cannot borrow cached inputs");
            long bindingMs = timer.ElapsedMilliseconds;
            long[] timings = new long[2];
            for (int mode = 0; mode < 2; mode++) {
                timer.Restart();
                for (int i = 0; i < 256; i++) {
                    guard();
                    var reader = mode == 0 ? new FlowPredicateEvaluator() : cached;
                    Check(reader.ResolveActionBindings(plan, "binding-" + i,
                        new FlowPredicateScope("timed", "one", "case", "activation"), null).Ok, "timed binding validation");
                }
                timings[mode] = timer.ElapsedMilliseconds;
            }
            VerifyHashProviders(output, guard);
            var phaseCheck = typeof(FlowStepExecutor).GetMethod("V2IsReportStoragePhase", BindingFlags.NonPublic | BindingFlags.Static);
            foreach (string phase in new[] { "ReportIntent", "ReportCommit", "CaseArchive", "SuiteReportCommit" })
                Check((bool)InvokePolicy(phaseCheck, phase), "report stage includes " + phase);
            foreach (string phase in new[] { "Accept", "ActionIntent", "ResourceIntent", "Checkpoint", "", "reportintent" })
                Check(!(bool)InvokePolicy(phaseCheck, phase), "unrelated checkpoint cannot use report isolation: " + phase);
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "persistence-contract.json"),
                "{\"bindings\":256,\"bindingComparisonMs\":" + bindingMs + ",\"uncachedMs\":" + timings[0] + ",\"cachedMs\":" + timings[1] + ",\"graphPolicyAndLimits\":true,\"reportStageClassification\":true}", new UTF8Encoding(false));
            guard();
        }

        private static void VerifyHashProviders(string output, Action guard)
        {
            // Bounded pure benchmark: no global crypto configuration or provider fallback changes.
            var bytes = new byte[1024 * 1024];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
            using var reference = SHA256.Create();
            string expected = BitConverter.ToString(reference.ComputeHash(bytes));
            var rows = new List<string>();
            foreach (string name in new[] { "SHA256", "System.Security.Cryptography.SHA256CryptoServiceProvider", "System.Security.Cryptography.SHA256Cng" }) {
                guard();
                HashAlgorithm algorithm;
                try { algorithm = CryptoConfig.CreateFromName(name) as HashAlgorithm; }
                catch (Exception error) when (error is PlatformNotSupportedException || error is NotSupportedException || error is TargetInvocationException)
                { rows.Add(name + ":unavailable:" + error.GetType().Name); continue; }
                if (algorithm == null) { rows.Add(name + ":unavailable"); continue; }
                using (algorithm) {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    Check(BitConverter.ToString(algorithm.ComputeHash(bytes)) == expected, "provider digest bytes " + name);
                    rows.Add(name + ":" + algorithm.GetType().FullName + ":1MiBMs=" + timer.ElapsedMilliseconds);
                }
            }
            Directory.CreateDirectory(output);
            File.WriteAllLines(Path.Combine(output, "hash-provider-timing.txt"), rows, new UTF8Encoding(false));
        }

        private static async Task VerifySdkEvidence(string projectRoot, string previousSuite, Action guard, CancellationToken token)
        {
            guard(); string path = Path.Combine(projectRoot, previousSuite);
            UPilotOutputRetention.RequireSafePath(path);
            var suite = JsonUtility.FromJson<FlowStepSuiteRun>(File.ReadAllText(path, new UTF8Encoding(false, true)));
            var terminal = new Terminal { suiteRunId = suite.suiteRunId, operationId = suite.operationId, status = suite.status, domain = suite };
            var result = FlowRunResult.FromTerminalJson(JsonUtility.ToJson(terminal), projectRoot);
            Check(result.Terminal && result.Cases.Count == 2, "published Suite SDK identity");
            foreach (var item in result.Cases)
            {
                guard(); var evidence = await item.ReadEvidenceAsync(token); guard();
                Check(evidence.ReadSummarySnapshot().runId == item.RunId && evidence.Occurrences.Count == 2, "SDK summary and occurrences");
                foreach (var occurrence in evidence.Occurrences) Check(occurrence.ReadCommittedOutputsJson() == "{}", "SDK committed outputs");
                var checkpoint = item.ReadSnapshot().artifacts.Single(file => file.kind == "executionCheckpoint");
                var hydrated = FlowCheckpointEvidenceStore.Read(File.ReadAllText(checkpoint.path), projectRoot, guard);
                var logs = FlowCaptureEvidenceReader.ReadPolicy(hydrated.activeChild.consolePolicyJson, projectRoot, guard);
                Check(logs.totalCount == 4 && logs.allowedCount == 1 && logs.blockedCount == 0 && logs.evidenceComplete, "real captured policy");
            }
        }
        private static void VerifyLegacyFixture(string fixture, string output, Action guard)
        {
            guard();
            string checkpointJson = File.ReadAllText(Path.Combine(fixture, "execution-checkpoint.json"), new UTF8Encoding(false, true));
            var codec = new FlowV2PersistenceCodec();
            var original = codec.DeserializeSuiteCheckpoint(checkpointJson);
            Check(original.storageFormatVersion == 2 && original.activeChild != null, "legacy storage 2");
            Check(FlowCheckpointEvidenceStore.Read(checkpointJson, fixture, guard).activeChild.consolePolicyJson
                == original.activeChild.consolePolicyJson, "dual reader retains legacy policy bytes");
            string legacyRoundtrip = codec.SerializeSuiteCheckpoint(original, false);
            Check(!legacyRoundtrip.Contains("\"acceptedPlanRef\"") && !legacyRoundtrip.Contains("\"consolePolicyRef\""), "legacy exact field set");
            var originalPolicy = JsonUtility.FromJson<FlowConsolePolicyDocument>(original.activeChild.consolePolicyJson);
            Check(originalPolicy.policy.totalCount == 1312 && originalPolicy.policy.allowedCount == 2
                && originalPolicy.policy.ignoredCount == 1310 && originalPolicy.policy.blockedCount == 0, "independent sample counts");
            string expandedMap = original.acceptedPlan.sourceMapJson;
            Check(FlowSourceMapStorage.Expand(FlowSourceMapStorage.Compact(expandedMap)) == expandedMap, "all 2372 source coordinates");
            var parent = codec.DeserializeSuiteCheckpoint(legacyRoundtrip);
            var run = parent.activeChild.header;
            string policy = FlowConsolePolicyStorage.Encode(originalPolicy, run.registeredArtifacts);
            Check(Encoding.UTF8.GetByteCount(policy) <= 8192, "policy size <= 8 KiB");
            var records = FlowCaptureEvidenceReader.ReadPolicy(policy, fixture, guard);
            Check(records.classifications.Count == 1312 && records.fingerprints.Count == 1168, "records and fingerprints");
            for (int index = 0; index < records.classifications.Count; index++)
            {
                var actual = records.classifications[index]; var expected = originalPolicy.policy.classifications[index];
                Check(JsonUtility.ToJson(actual.record) == JsonUtility.ToJson(expected.record), "original record " + index);
                Check(actual.disposition == expected.disposition && actual.reason == expected.reason && actual.ruleId == expected.ruleId
                    && actual.fingerprint == expected.fingerprint && JsonUtility.ToJson(actual.context) == JsonUtility.ToJson(expected.context), "frozen decision " + index);
            }
            Check(records.classifications.Where(row => row.disposition == "allowed").Select(row => row.record.sequence).SequenceEqual(new long[] { 1260, 1270 }), "two exact Error sequences");
            Directory.CreateDirectory(output);
            // Copy only the fixture's explicitly declared capture files into the isolated write root.
            foreach (var artifact in run.registeredArtifacts.Where(item => item.kind.StartsWith("consoleCapture.", StringComparison.Ordinal)))
            {
                guard(); string target = Path.Combine(output, artifact.projectRelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(Path.Combine(fixture, artifact.projectRelativePath), target, false);
                artifact.path = target;
            }
            parent.storageFormatVersion = parent.activeChild.storageFormatVersion = 3;
            parent.suite.reportDirectory = Path.Combine(output, "report");
            run.reportDirectory = Path.Combine(parent.suite.reportDirectory, "cases", run.runId);
            parent.activeChild.consolePolicyJson = policy;
            // Exercise the actual worker storage routine on a detached historical copy only.
            var freeze = typeof(FlowCheckpointEvidenceStore).GetMethod("Freeze", BindingFlags.NonPublic | BindingFlags.Static);
            try { freeze.Invoke(null, new object[] { parent, output, guard }); }
            catch (TargetInvocationException error) { throw error.InnerException ?? error; }
            string compact = codec.SerializeSuiteCheckpoint(parent, false);
            Check(Encoding.UTF8.GetByteCount(compact) <= 65536, "checkpoint size <= 64 KiB");
            Check(!compact.Contains("\"acceptedPlan\":") && !compact.Contains("\"consolePolicyJson\":")
                && !compact.Contains("\"reportCommitJson\":"), "no inline immutable copies");
            var hydrated = FlowCheckpointEvidenceStore.Read(compact, output, guard);
            Check(JsonUtility.ToJson(hydrated.acceptedPlan) == JsonUtility.ToJson(original.acceptedPlan), "exact accepted plan and settings");
            Check(hydrated.activeChild.header.reportCommitJson == original.activeChild.header.reportCommitJson, "exact frozen summary");
            Check(hydrated.activeChild.header.steps.Count == original.activeChild.header.steps.Count
                && hydrated.activeChild.header.steps.Select(item => JsonUtility.ToJson(item)).SequenceEqual(
                    original.activeChild.header.steps.Select(item => JsonUtility.ToJson(item))), "all original Step receipts");
            Check(JsonUtility.ToJson(hydrated.activeChild) == JsonUtility.ToJson(parent.activeChild), "all control, phase, resource, occurrence and execution fields");
            var altered = FlowCheckpointEvidenceStore.Read(compact, output, guard);
            altered.activeChild.consolePolicyJson = altered.activeChild.consolePolicyJson.Replace("NON_BLOCKING_LEVEL", "SERVICE_OBSERVATION");
            bool frozenPolicyRejected = false;
            try { freeze.Invoke(null, new object[] { altered, output, guard }); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException failure
                && failure.Message == "FLOW_EVIDENCE_POLICY_BYTES_UNVERIFIED") { frozenPolicyRejected = true; }
            Check(frozenPolicyRejected, "frozen policy cannot silently change its decisions");
            var shape = codec.DeserializeSuiteCheckpoint(compact);
            Check(shape.acceptedPlan == null && shape.acceptedPlanRef != null, "pure decoder does not perform IO");
            var invalid = codec.DeserializeSuiteCheckpoint(compact);
            invalid.acceptedPlanRef.sha256 = new string('0', 64);
            Reject(() => FlowCheckpointEvidenceStore.Read(codec.SerializeSuiteCheckpoint(invalid, false), output, guard), "manifest corruption");
            invalid = codec.DeserializeSuiteCheckpoint(compact); invalid.acceptedPlanRef.path = "../escape.json";
            Reject(() => codec.SerializeSuiteCheckpoint(invalid, false), "path traversal");
            invalid = codec.DeserializeSuiteCheckpoint(compact); invalid.activeChild.storageFormatVersion = 2;
            Reject(() => codec.SerializeSuiteCheckpoint(invalid, false), "mixed versions");
            string manifestPath = Path.Combine(output, parent.acceptedPlanRef.path);
            byte[] manifestBytes = File.ReadAllBytes(manifestPath);
            File.Move(manifestPath, manifestPath + ".missing");
            try { Reject(() => FlowCheckpointEvidenceStore.Read(compact, output, guard), "missing manifest"); }
            finally { File.Move(manifestPath + ".missing", manifestPath); }
            bool canceled = false;
            try { FlowCheckpointEvidenceStore.Read(compact, output, () => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "original guard cancellation propagates");
            var blocked = codec.DeserializeSuiteCheckpoint(legacyRoundtrip);
            blocked.storageFormatVersion = blocked.activeChild.storageFormatVersion = 3;
            blocked.suite.reportDirectory = Path.Combine(output, "blocked-dependency");
            Directory.CreateDirectory(blocked.suite.reportDirectory);
            string obstruction = Path.Combine(blocked.suite.reportDirectory, "evidence");
            File.WriteAllText(obstruction, "keep original obstruction");
            bool writeRejected = false;
            try { freeze.Invoke(null, new object[] { blocked, output, guard }); }
            catch (TargetInvocationException error) when (error.InnerException is IOException) { writeRejected = true; }
            Check(writeRejected && blocked.acceptedPlanRef == null && File.ReadAllText(obstruction) == "keep original obstruction",
                "dependency IO failure cannot publish a manifest reference or overwrite evidence");
            string checkpointPath = Path.Combine(run.reportDirectory, "execution-checkpoint.json");
            File.WriteAllText(checkpointPath, compact, new UTF8Encoding(false));
            long reportBytes = Directory.EnumerateFiles(parent.suite.reportDirectory, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
            Check(reportBytes <= 629145, "report and shared dependencies <= 0.6 MiB");
            var metrics = new Metrics { policyBytes = Encoding.UTF8.GetByteCount(policy), checkpointBytes = Encoding.UTF8.GetByteCount(compact),
                reportBytes = reportBytes, records = records.totalCount, fingerprints = records.fingerprints.Count, sourceMapEntries = 2372,
                planHash = original.acceptedPlan.sha256, inputCheckpointSha256 = Hash(File.ReadAllBytes(Path.Combine(fixture, "execution-checkpoint.json"))) };
            File.WriteAllText(Path.Combine(output, "metrics.json"), JsonUtility.ToJson(metrics, true), new UTF8Encoding(false));
            guard();
        }
        private static string Hash(byte[] bytes)
        { using var sha = System.Security.Cryptography.SHA256.Create(); return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2"))); }
        [Serializable] private sealed class Metrics
        { public int policyBytes, checkpointBytes, records, fingerprints, sourceMapEntries; public long reportBytes; public string planHash, inputCheckpointSha256; }
        [Serializable] private sealed class Terminal
        { public bool ok = true, terminal = true; public string suiteRunId, operationId, status; public FlowStepSuiteRun domain; }
    }
}
#endif
