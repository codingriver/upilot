#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    // Targets of real method_call occurrences; validation must not execute any target.
    public static class FlowPublicAuthoringAcceptance
    {
        public static int Sum(int a, int b) => a + b;
        public static bool ExactArrays(bool[] flags, int[] ints, long[] longs, float[] floats, double[] doubles, string[] strings) =>
            flags.SequenceEqual(new[] { true, false }) && ints.Length == 0 && longs.SequenceEqual(new[] { 9007199254740993L })
            && floats.SequenceEqual(new[] { 0.5f }) && doubles.SequenceEqual(new[] { -0.25d })
            && strings.SequenceEqual(new[] { "雪", null, "" });
        public static bool Forbidden(string[] values) => throw new InvalidOperationException("Invalid arguments reached the method.");
        public static bool CheckBuilder()
        {
            string node = FlowPlanBuilder.AssertFields("checks", "producer", "[{\"path\":\"/ok\",\"type\":\"boolean\",\"expected\":true}]");
            var request = FlowPlanBuilder.SingleCase("builder", node, FlowPlanBuilder.Sequence("finally"), 100000);
            var expanded = new FlowStepGroupExpander(Path.GetDirectoryName(Application.dataPath)).Expand(request.Json);
            var child = FlowAuthoringServices.ParseValue(expanded).Property("caseDefinitions").Items.Single().Property("normal").Property("children").Items.Single();
            var bindings = child.Property("bindings");
            return child.String("nodeId") == "checks/ok" && child.String("stepId") == "upilot.assert_output.boolean" && child.Property("arguments").String("op") == "eq"
                && bindings.Property("actual").Property("output").String("nodeId") == "producer" && bindings.Property("expected").Property("literal").Boolean();
        }
        public static bool FinallyReached() => true;
        internal static void Check(bool ok, string description) { if (!ok) throw new InvalidOperationException(description); }
        private static void Reject<T>(Action action) where T : Exception
        { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
        public static bool CheckSamples()
        {
            var s = new FlowSampleWindow<string>(2);
            Check(s.First == null && s.Last == null && s.Count == 0, "non-empty initial sample window");
            s.RecordEvent(1, "event"); s.RecordEvent(1, "event");
            Check(s.TryRecordFrame(12, 1, "frame") && !s.TryRecordFrame(12, 1, "ignored"), "duplicate frame");
            var saved = s.Snapshot(); s.RecordEvent(1, "after");
            Check(!s.TryRecordFrame(11, 1, "older") && s.TryRecordFrame(13, 2, "next"), "frame ordering");
            Reject<ArgumentOutOfRangeException>(() => s.TryRecordFrame(14, double.NaN, "bad"));
            Reject<ArgumentOutOfRangeException>(() => new FlowSampleWindow<int>(0));
            Check(s.Total == 5 && s.Count == 2 && s.Dropped == 3 && s.First.Value.Value == "event" && s.Last.Value.FrameId == 13
                && saved.Select(x => x.Value).SequenceEqual(new[] { "event", "frame" })
                && s.Snapshot().Select(x => x.Value).SequenceEqual(new[] { "after", "next" }), "sample retention/order/first/last");
            return true;
        }
        internal static void CheckFiles(string directory, CancellationToken token)
        {
            // The caller supplies a fresh private directory. Never recursively delete an inventory or other people's files.
            string a = Path.Combine(directory, "a"), b = Path.Combine(directory, "b"), c = Path.Combine(directory, "c"), keep = Path.Combine(directory, "keep");
            if (Directory.Exists(directory)) throw new IOException("Acceptance directory already exists.");
            Directory.CreateDirectory(directory);
            try
            {
                var names = new[] { "c", "keep", "a", "b" };
                File.WriteAllBytes(a, new byte[] { 13, 10 }); File.WriteAllBytes(b, new byte[] { 0 }); File.WriteAllBytes(keep, Array.Empty<byte>());
                var before = FlowFileSet.Capture(directory, names, token);
                File.WriteAllBytes(a, new byte[] { 10 }); File.Delete(b); File.WriteAllBytes(c, new byte[] { 0 });
                var after = FlowFileSet.Capture(directory, names.Reverse(), token);
                var diff = FlowFileSet.Diff(before, after);
                Check(diff.Added.SequenceEqual(new[] { "c" }) && diff.Removed.SequenceEqual(new[] { "b" }) && diff.Changed.SequenceEqual(new[] { "a" })
                    && before.Hashes["keep"] == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "wrong byte fingerprints or file delta");
                var copy = FlowFileSet.FromHashes(after.Hashes); Check(!FlowFileSet.Diff(copy, after).Changed.Any(), "pure inventory changed");
                Reject<IOException>(() => FlowFileSet.Capture(directory, names, token, maxTotalBytes: 1));
                Reject<IOException>(() => FlowFileSet.Capture(directory, names, token, maxFileBytes: 0));
                Reject<ArgumentException>(() => FlowFileSet.Capture(directory, names, token, maxFiles: 1));
                Reject<ArgumentException>(() => FlowFileSet.Capture(directory, new[] { "../a" }, token));
                Reject<ArgumentException>(() => FlowFileSet.Capture(directory, new[] { "nested/a", @"nested\A" }, token));
                Reject<ArgumentException>(() => FlowFileSet.FromHashes(new[] { new KeyValuePair<string, string>("x", "not-a-hash") }));
                using var cancel = new CancellationTokenSource();
                IEnumerable<string> CancelMidway() { yield return "a"; cancel.Cancel(); yield return "c"; }
                Reject<OperationCanceledException>(() => FlowFileSet.Capture(directory, CancelMidway(), cancel.Token));
                using var reopened = new FileStream(a, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            finally { foreach (var file in new[] { a, b, c, keep }) File.Delete(file); Directory.Delete(directory); }
            Check(!Directory.Exists(directory), "file set acceptance workspace not removed");
        }
    }

    [FlowStep("acceptance.public_authoring_values", Subtitle = "公共能力参数来源")]
    public sealed class FlowPublicAuthoringValues : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        FlowStepMetadata IFlowStepMetadataProvider.DescribeMetadata()
        {
            var m = DescribeMetadata();
            m.outputSchema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"},\"text\":{\"type\":\"string\"},"
                + "\"ready\":{\"type\":\"boolean\"},\"n\":{\"type\":\"null\"},\"ratio\":{\"type\":\"number\"},"
                + "\"args\":{\"type\":\"array\",\"items\":{}},\"bad\":{\"type\":\"array\",\"items\":{}}},\"additionalProperties\":false}";
            return m;
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext c)
        {
            c.PublishOutput("count", 42L); c.PublishOutput("text", "ready/雪"); c.PublishOutput("ready", true);
            c.PublishOutput("n", FlowJsonValue.Null); c.PublishOutput("ratio", 0.25d);
            c.PublishOutput("args", FlowAuthoringServices.ParseValue("[17,25]")); c.PublishOutput("bad", FlowAuthoringServices.ParseValue("[[\"ok\",2]]")); Succeed();
        }
    }

    [FlowStep("acceptance.public_file_set", Subtitle = "验证文件集合与句柄释放")]
    public sealed class FlowPublicFileSetContract : FlowObjectStepBase
    {
        private CancellationTokenSource _stop;
        private Task _work;
        protected override bool OwnsTransientResource => true;
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var path = Path.Combine(Application.dataPath, "UPilotTestWorkspace", ".fileset-" + Guid.NewGuid().ToString("N"));
            _stop = new CancellationTokenSource(); var token = _stop.Token;
            _work = Task.Run(() => FlowPublicAuthoringAcceptance.CheckFiles(Path.GetFullPath(path), token), token);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        { if (_work.IsCompleted) { _work.GetAwaiter().GetResult(); Succeed(); } }
        public override void Cancel(FlowStepContext context) { _stop?.Cancel(); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        { _stop?.Cancel(); return _work != null && !_work.IsCompleted ? ResultJson("Running") : base.Cleanup(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            // The owner polls Cleanup once more after the committed release. It must see no disposed CTS.
            _ = _work?.Exception; _work = null; _stop?.Dispose(); _stop = null;
        }
    }
}
#endif
