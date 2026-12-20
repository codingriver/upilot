#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Read-only fixture regression checks; never starts a Step or changes Unity state.</summary>
    public static class UPilotRuntimeUiEnvironmentParserChecks
    {
        public static string Run()
        {
            const string runId = "environment-parser-check", backend = "uitoolkit";
            var results = new List<CaseResult>();
            void Check(string name, string json, string expected)
            {
                RuntimeUiEnvironmentEvidence evidence;
                try { evidence = UPilotRuntimeUiAutomationAcceptance.Environment(json); }
                catch (FormatException ex)
                {
                    if (expected != "invalid") throw new InvalidOperationException("Parser case failed: " + name, ex);
                    results.Add(new CaseResult { name = name, outcome = "invalid", passed = true }); return;
                }
                if (evidence == null)
                {
                    if (expected != "absent") throw new InvalidOperationException("Parser case unexpectedly treated a record as absent: " + name);
                    results.Add(new CaseResult { name = name, outcome = "absent", passed = true }); return;
                }
                try { UPilotRuntimeUiAutomationAcceptance.RequireEnvironmentOwner(evidence, runId, backend); }
                catch (InvalidOperationException ex)
                {
                    if (expected != "ownerRejected") throw new InvalidOperationException("Parser owner case failed: " + name, ex);
                    results.Add(new CaseResult { name = name, outcome = "ownerRejected", passed = true }); return;
                }
                if (expected != "owned") throw new InvalidOperationException("Parser unexpectedly accepted a record: " + name);
                results.Add(new CaseResult { name = name, outcome = "owned", passed = true });
            }
            string Wrap(JToken record) => new JObject { ["shared"] = new JObject
                { [UPilotRuntimeUiAutomationAcceptance.EnvironmentKey] = record } }.ToString(Formatting.None);
            JObject Record(bool baseline = false) => JObject.Parse(JsonUtility.ToJson(new RuntimeUiEnvironmentEvidence
            {
                ownerRunId = runId, ownerInstanceId = "prepare", backend = backend,
                baselineCaptured = true, baseline = baseline, writeIntent = !baseline,
                actual = baseline,
            }));
            Check("no-shared", "{}", "absent");
            Check("no-key", "{\"shared\":{}}", "absent");
            Check("other-shared-key", "{\"shared\":{\"anotherOwner\":true}}", "absent");
            Check("null-shared", "{\"shared\":null}", "invalid");
            Check("array-shared", "{\"shared\":[]}", "invalid");
            Check("null-record", Wrap(JValue.CreateNull()), "invalid");
            Check("nonobject-record", Wrap(new JValue(false)), "invalid");
            Check("empty-record", Wrap(new JObject()), "invalid");
            Check("valid-false-baseline", Wrap(Record()), "owned");
            Check("valid-true-baseline", Wrap(Record(true)), "owned");
            foreach (var field in new[] { "version", "ownerRunId", "ownerInstanceId", "backend", "baselineCaptured", "baseline", "writeIntent" })
            {
                var missing = Record(); missing.Remove(field); Check("missing-" + field, Wrap(missing), "invalid");
            }
            var wrongType = Record(); wrongType["baseline"] = "false";
            Check("wrong-baseline-type", Wrap(wrongType), "invalid");
            wrongType = Record(); wrongType["version"] = "1";
            Check("wrong-version-type", Wrap(wrongType), "invalid");
            Check("malformed-json", "{\"shared\":", "invalid");
            Check("duplicate-key", "{\"shared\":{},\"shared\":{}}", "invalid");
            var foreign = Record(); foreign["ownerRunId"] = "another-run";
            Check("foreign-owner", Wrap(foreign), "ownerRejected");
            foreign = Record(); foreign["ownerInstanceId"] = "";
            Check("missing-owner-identity", Wrap(foreign), "ownerRejected");
            foreign = Record(); foreign["writeIntent"] = false;
            Check("inconsistent-intent", Wrap(foreign), "ownerRejected");
            return JsonUtility.ToJson(new Report { passed = results.Count, cases = results.ToArray() });
        }
        [Serializable] private sealed class CaseResult { public string name, outcome; public bool passed; }
        [Serializable] private sealed class Report { public int passed; public CaseResult[] cases; }
    }
}
#endif
