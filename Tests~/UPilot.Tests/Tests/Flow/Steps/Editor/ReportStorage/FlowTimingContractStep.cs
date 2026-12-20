#if UNITY_EDITOR && UPILOT
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_timing_contract", Subtitle = "验证流程耗时统计", Description = "验证基于单调时钟的耗时聚合、统计边界和独立导出结果。")]
    public sealed class FlowTimingContractStep : FlowJsonStepBase
    {
        private static void Check(bool pass, string message)
        { if (!pass) throw new InvalidOperationException("FLOW_TIMING_CONTRACT: " + message); }
        private static void VerifyAllocationCounter()
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("CodingRiver.UPilot.UPilotAllocationMeasurement", false))
                .Single(candidate => candidate != null);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            Check(type.GetMethods(flags).All(method => !method.IsDefined(
                typeof(System.Runtime.InteropServices.DllImportAttribute), false)),
                "measurement must not install native process-wide allocation instrumentation");
            bool available = (bool)type.GetProperty("Available", flags).GetValue(null);
            string source = (string)type.GetProperty("Source", flags).GetValue(null);
            Check(source == (available ? "gcThreadCounter" : "unavailable"), "explicit counter provenance");
            var begin = type.GetMethod("Begin", flags);
            var end = type.GetMethod("End", flags);
            object outer = begin.Invoke(null, null);
            long outerBytes = -1, innerBytes = -1;
            try
            {
                var beforeInner = new byte[8192];
                object inner = begin.Invoke(null, null);
                try { var payload = new byte[16384]; GC.KeepAlive(payload); }
                finally { innerBytes = (long)end.Invoke(null, new[] { inner }); }
                GC.KeepAlive(beforeInner);
            }
            finally { outerBytes = (long)end.Invoke(null, new[] { outer }); }
            Check(available ? innerBytes >= 16384 && outerBytes >= innerBytes + 8192
                : innerBytes == -1 && outerBytes == -1, "nested real allocations or explicit unavailable, never fabricated zero");
            object empty = Activator.CreateInstance(type.GetNestedType("Token", BindingFlags.NonPublic));
            Check((long)end.Invoke(null, new[] { empty }) == -1, "unstarted scope has no allocation evidence");
        }
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("observation", maxLength: 2048);
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            VerifyAllocationCounter();
            var intervals = new FlowPerformanceLedger();
            intervals.AddObservedInterval("step", "pollWait", "case", "step", 10, 40, 25);
            intervals.AddObservedInterval("step", "pollWait", "case", "step", 40, 60, 25);
            intervals.AddObservedInterval("step", "pollWait", "case", "step", 60, 60, 25);
            var observed = intervals.Snapshot("split");
            double unit = 1000d / Stopwatch.Frequency;
            Check(Math.Abs(observed.samples.Single(x => x.name == "pollWait").totalMs - 15 * unit) < 1e-8, "configured wait partition");
            Check(Math.Abs(observed.samples.Single(x => x.name == "pollDispatchLate").totalMs - 35 * unit) < 1e-8, "late dispatch partition");
            Check(Math.Abs(observed.samples.Where(x => x.dimension == "phase").Sum(x => x.totalMs)
                - observed.samples.Where(x => x.dimension == "reason").Sum(x => x.totalMs)) < 1e-8, "no missing or duplicated interval");
            var ledger = new FlowPerformanceLedger();
            ledger.Add("callback", "Poll", "case", "step", Stopwatch.Frequency / 4, 7);
            ledger.Add("callback", "Poll", "case", "step", Stopwatch.Frequency / 2, 9);
            var frozen = ledger.Snapshot("before");
            Check(frozen.samples.Length == 1 && frozen.samples[0].count == 2, "callback aggregation");
            Check(Math.Abs(frozen.samples[0].totalMs - 750) < 0.01 && Math.Abs(frozen.samples[0].maxMs - 500) < 0.01, "monotonic conversion/max");
            Check(frozen.samples[0].bytes == 16, "byte sum");
            ledger.Add("callback", "Poll", "case", "step", Stopwatch.Frequency);
            Check(frozen.samples[0].count == 2, "snapshot must be detached");
            ledger.Add("phase", "step", "case", "step", Stopwatch.Frequency);
            Check(ledger.Snapshot("dimensions").samples.Length == 2, "overlapping dimensions remain independent");
            ledger.Add("callback", "Poll", "case2", "step", Stopwatch.Frequency);
            Check(ledger.Snapshot("filtered", runId: "case2").samples.Length == 1, "case identity");
            var rollover = new FlowPerformanceLedger();
            rollover.Add("callback", "Poll", "first", "one", Stopwatch.Frequency / 4, 7);
            rollover.Add("callback", "Poll", "first", "two", Stopwatch.Frequency / 2, 9);
            var exported = rollover.Snapshot("case.exported", runId: "first");
            rollover.RollUpCase("first"); rollover.RollUpCase("first");
            var aggregate = rollover.Snapshot("suite").samples.Single();
            Check(aggregate.count == 2 && aggregate.bytes == 16 && Math.Abs(aggregate.totalMs - 750) < 0.01
                && Math.Abs(aggregate.maxMs - 500) < 0.01 && string.IsNullOrEmpty(aggregate.runId), "rollup preserves totals/max and is idempotent");
            Check(exported.samples.Length == 2 && rollover.Snapshot("old", runId: "first").samples.Length == 0,
                "exported Case detail remains detached from rolled Suite totals");
            for (int run = 0; run < 64; run++)
            {
                string id = "case/" + run;
                for (int step = 0; step < 200; step++) rollover.Add("callback", "Poll", id, "step/" + step, 1);
                Check(rollover.Snapshot("next", runId: id).samples.Length == 200, "later Case retains complete detail");
                rollover.RollUpCase(id);
            }
            Check(rollover.Snapshot("bounded.rollup").samples.Length == 1 && rollover.Snapshot("bounded.rollup").droppedSamples == 0,
                "historical Case count must not exhaust active-Case telemetry");
            ledger.MarkResumed();
            Check(ledger.Snapshot("restored").resumed, "reload discontinuity");
            var span = ledger.Measure("throwingCall");
            try { using (span) { throw new ArgumentException("controlled"); } }
            catch (ArgumentException) { }
            span.Dispose();
            Check(ledger.Snapshot("span").samples.Single(x => x.name == "throwingCall").count == 1, "exception and double dispose");
            for (int i = 0; i < FlowPerformanceLedger.Capacity + 3; i++) ledger.Add("callback", "bounded" + i, null, null, 1);
            var bounded = ledger.Snapshot("bounded");
            Check(bounded.samples.Length == FlowPerformanceLedger.Capacity && bounded.droppedSamples > 0, "bounded aggregation is explicit");
            Check(FlowReportExport.PerformanceTiming(frozen).Contains("750"), "performance CSV");
            Check(FlowReportExport.Timing(new FlowReportSummary()).StartsWith("instanceId,stepId,phase"), "legacy CSV preserved");
            Check(new FlowReportSummary().performance == null, "old reports mean unknown");
            var legacy = UnityEngine.JsonUtility.FromJson<FlowReportSummary>("{\"version\":1,\"runId\":\"legacy\"}");
            Check(string.IsNullOrEmpty(legacy.performance?.segmentId), "legacy JsonUtility evidence remains unknown");
            var roundtrip = UnityEngine.JsonUtility.FromJson<FlowReportSummary>(UnityEngine.JsonUtility.ToJson(
                new FlowReportSummary { performance = frozen }));
            Check(roundtrip.performance.segmentId == frozen.segmentId && roundtrip.performance.samples[0].count == 2, "structured report roundtrip");
            var history = new FlowPerformanceLedger();
            for (int index = 0; index < 1700; index++)
                history.Add("storage", "sample" + index, "case", "history/" + index, index + 1);
            for (int index = 0; index < 7; index++)
                history.Add("callback", "current" + index, "case", "current", index + 1);
            history.Add("phase", "suiteAdmission", null, null, 5);
            history.Add("phase", "caseBoundary", "case", null, 5);
            var complete = history.Snapshot("complete");
            var current = history.Snapshot("checkpoint.currentOccurrence", runId: "case", instanceId: "current");
            Check(current.samples.Length == 7 && current.samples.All(item => item.runId == "case" && item.instanceId == "current"), "exact current occurrence");
            Check(history.Snapshot("global", runId: "", instanceId: "").samples.Single().name == "suiteAdmission", "global scope excludes Case history");
            Check(history.Snapshot("case", runId: "case", instanceId: "").samples.Single().name == "caseBoundary", "Case boundary excludes other occurrences");
            Check(history.Snapshot("unknown", runId: "other", instanceId: "current").samples.Length == 0, "unknown identity cannot borrow samples");
            current.samples[0].count = 99;
            Check(history.Snapshot("recheck", runId: "case", instanceId: "current").samples[0].count == 1, "filtered samples remain detached");
            Check(history.Snapshot("final", terminal: true).samples.Length == 1709 && complete.samples.Length == 1709
                && FlowReportExport.PerformanceTiming(complete).Contains("history/1699"), "periodic projection preserves complete evidence");

            var formatter = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowJournal", true)
                .GetMethod("Format", BindingFlags.NonPublic | BindingFlags.Static);
            var entry = new FlowJournalEvent { eventType = "fixture.performance", performance = complete,
                argumentsJson = "{\"password\":\"fixture-password\",\"nested\":{\"token\":\"fixture-token\"},\"safe\":true}",
                inputsJson = "{\"selector\":\"password\",\"text\":\"fixture-input\"}",
                outputsJson = "{\"matched\":true}", detail = "token=fixture-label; safe" };
            var timer = Stopwatch.StartNew();
            string allJson = (string)formatter.Invoke(null, new object[] { entry });
            double fullMs = timer.Elapsed.TotalMilliseconds;
            entry.performance = history.Snapshot("checkpoint.currentOccurrence", runId: "case", instanceId: "current");
            timer.Restart();
            string currentJson = (string)formatter.Invoke(null, new object[] { entry });
            double currentMs = timer.Elapsed.TotalMilliseconds;
            Check(currentJson.Length * 10 < allJson.Length, "periodic payload must not serialize unrelated historical samples");
            foreach (string json in new[] { allJson, currentJson })
            {
                Check(!json.Contains("fixture-password") && !json.Contains("fixture-token") && !json.Contains("fixture-input")
                    && !json.Contains("fixture-label"), "nested/selector/label redaction remains mandatory");
                var root = FlowJsonCodec.ParseObject(json);
                Check(root.Element("argumentsJson").Element("password").Value == "<redacted>"
                    && root.Element("argumentsJson").Element("safe").Value == "true"
                    && root.Element("outputsJson").Element("matched").Value == "true"
                    && root.Element("operationId") == null, "typed argument/output projection and empty-field omission");
            }
            Output(phase, "observation", "{\"fullSamples\":1709,\"currentSamples\":7,\"fullChars\":" + allJson.Length
                + ",\"currentChars\":" + currentJson.Length + ",\"fullFormatMs\":" + fullMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"currentFormatMs\":" + currentMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
            Succeed();
        }
    }
}
#endif
