using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.Automation
{
    public class UPilotConsoleCaptureApiTests
    {
        private string _ownerToken;
        private string _relativeDirectory;
        private string _sessionId;

        [SetUp]
        public void SetUp()
        {
            _sessionId = null;
            _ownerToken = null;
            _relativeDirectory = null;
            Assert.That(UPilotConsoleCaptureApi.Capabilities().available, Is.True);
            if (UPilotConsoleCaptureApi.GetBoundary().ok)
                Assert.Ignore("Console Capture API tests require no unrelated active capture.");
            _ownerToken = Guid.NewGuid().ToString("N");
            _relativeDirectory = NewTestDirectory();
        }

        [TearDown]
        public void TearDown() => CleanupOwnCapture();

        [TestCase("external")]
        [TestCase("normal")]
        [TestCase("reset")]
        [TestCase("unconfirmed")]
        [TestCase("legacy")]
        [TestCase("lost-ack")]
        public async Task CaptureIsReleasedOnlyByItsOriginalFlow(string scenario)
        {
            string run = Guid.NewGuid().ToString("N"), editor = "lease-test:" + run;
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            // A nested legacy state layout under the long default test directory exceeds Unity/Mono's Windows path limit.
            if (scenario == "legacy") _relativeDirectory = Path.Combine("Logs", "FlowLease", Guid.NewGuid().ToString("N"));
            string dir = GetOwnedDirectory(_relativeDirectory), path = Path.Combine(dir, "private.credential");
            if (scenario == "legacy")
            {
                root = dir; // Isolated legacy-layout fixture; never use the live executor's credential slot.
                var lifetime = CodingRiver.UPilot.Flow.Core.FlowStepRunStore.HashText(UPilotServiceLifetime.Id);
                path = Path.Combine(root, UPilotOutputPaths.LegacyFlowState, "Flow", "lifetimes", lifetime,
                    UPilotOutputPaths.Files.FlowCheckpoint + ".capture." + run + ".credential");
            }
            var native = new FlowUnityNativeResources(null, root, editor);
            var replacement = new FlowUnityNativeResources(null, root, editor); // empty credential cache, same Editor
            string payload = "{\"credentialPath\":\"" + path.Replace('\\','/') + "\",\"outputDirectory\":\"" + dir.Replace('\\','/') + "\"}";
            var request = new FlowNativeResourceRequest(run, "operation", "instance", run + "/resource/Capture/case", FlowNativeResourceKind.Capture,
                payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 15000);
            void Guard() { if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= request.DeadlineUtcMs) throw new TimeoutException(); }
            FlowCommittedResourcePhase Phase(FlowNativeResourceOperation op, string facts) => new(request, op, Guid.NewGuid().ToString("N"), facts);
            var prepared = native.Prepare(request);
            var ready = await Task.Run(() => native.ExecuteFrozen(Phase(FlowNativeResourceOperation.Prepare, prepared.FactsJson), Guard));
            if (scenario == "external")
            {
                var external = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload { ownerId = "external", ownerToken = _ownerToken,
                    requestKey = "external-" + run, path = Path.Combine(dir,"external") });
                Assert.That(external.ok, Is.True, external.error); _sessionId = external.session.sessionId;
            }
            try
            {
                var started = native.ExecuteCommitted(Phase(FlowNativeResourceOperation.Acquire, ready.FactsJson), Guard);
                if (scenario == "external")
                {
                    Assert.That(started.ErrorCode, Is.EqualTo("FLOW_CAPTURE_OCCUPIED"));
                    Assert.That(started.NativeError.Message, Does.Contain(_sessionId));
                    Assert.That(started.Terminal && started.Verified, Is.True);
                    var receipt = new FlowResourceCheckpoint { kind = "Capture", state = "Observed", operation = "Acquire", terminal = started.Terminal,
                        verified = started.Verified, errorCode = started.ErrorCode, ownedFactsJson = started.FactsJson };
                    var blocker = typeof(CodingRiver.UPilot.Flow.Core.FlowStepExecutor).GetMethod("V2ResourceExecutionBlocker", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.That(blocker.Invoke(null, new object[] { receipt }), Is.EqualTo(""));
                    replacement.ReleaseHardResetResources();
                    Assert.That(UPilotConsoleCaptureApi.GetBoundary(_sessionId).ok, Is.True); return;
                }
                Assert.That(started.ErrorCode, Is.Empty, started.NativeError?.ToString());
                string session = UPilotConsoleCaptureApi.GetBoundary().sessionId;
                if (scenario == "legacy")
                {
                    var key = typeof(FlowUnityNativeResources).GetProperty("CaptureKey", BindingFlags.NonPublic | BindingFlags.Instance);
                    SessionState.EraseString((string)key.GetValue(native)); // Pre-upgrade Flow had no locator.
                }
                if (scenario == "lost-ack")
                {
                    var frozen = JsonUtility.FromJson<FlowUnityNativeResources.Facts>(ready.FactsJson); frozen.acquireDispatched = true;
                    var recovered = replacement.ExecuteCommitted(Phase(FlowNativeResourceOperation.Release, JsonUtility.ToJson(frozen)), Guard);
                    Assert.That(recovered.ErrorCode, Is.Empty, recovered.NativeError?.ToString());
                }
                else if (scenario == "normal")
                    Assert.That(native.ExecuteCommitted(Phase(FlowNativeResourceOperation.Release, started.FactsJson), Guard).ErrorCode, Is.Empty);
                else
                {
                    if (scenario == "unconfirmed")
                    {
                        File.Move(path, path + ".held");
                        try { Assert.Throws<FileNotFoundException>(() => replacement.ReleaseHardResetResources()); }
                        finally { File.Move(path + ".held", path); }
                        Assert.That(UPilotConsoleCaptureApi.GetBoundary(session).ok, Is.True);
                    }
                    replacement.ReleaseHardResetResources();
                }
                var stopped = UPilotConsoleCaptureApi.Status(session);
                Assert.That(stopped.ok && !stopped.session.active && stopped.session.finishedAtUtcMs > 0, Is.True);
                // B can start; repeating A's stop must not touch B.
                var next = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload { path = Path.Combine(dir, "next"),
                    ownerId = "successor", ownerToken = _ownerToken, requestKey = "next-" + run });
                Assert.That(next.ok, Is.True, next.error); _sessionId = next.session.sessionId;
                replacement.ReleaseHardResetResources(); Assert.That(UPilotConsoleCaptureApi.GetBoundary(_sessionId).ok, Is.True);
            }
            finally { native.ReleaseHardResetResources(); }
        }

        private static string NewTestDirectory() =>
            Path.Combine(UPilotOutputPaths.ConsoleCaptures, "AutomationCaptureApiTests", Guid.NewGuid().ToString("N"));

        private static string GetOwnedDirectory(string relativeDirectory)
        {
            if (string.IsNullOrEmpty(relativeDirectory)) return null;
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string root = Path.GetFullPath(Path.Combine(project, UPilotOutputPaths.ConsoleCaptures, "AutomationCaptureApiTests"));
            string full = Path.GetFullPath(Path.Combine(project, relativeDirectory));
            if ((!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase) && !string.Equals(Path.GetDirectoryName(full), Path.Combine(project, "Logs", "FlowLease"), StringComparison.OrdinalIgnoreCase))
                || !Guid.TryParseExact(Path.GetFileName(full), "N", out _))
                throw new InvalidOperationException("Capture test cleanup requires its exact GUID child directory.");
            for (var current = new DirectoryInfo(full); current != null; current = current.Parent)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Capture test cleanup refuses reparse points.");
                if (string.Equals(current.FullName, project, StringComparison.OrdinalIgnoreCase)) break;
            }
            return full;
        }

        private void CleanupOwnCapture()
        {
            string full = GetOwnedDirectory(_relativeDirectory);
            if (!string.IsNullOrEmpty(_sessionId))
            {
                var stopped = UPilotConsoleCaptureApi.Stop(_sessionId, _ownerToken);
                if (!stopped.ok || stopped.session == null || stopped.session.active
                    || stopped.session.sessionId != _sessionId)
                    throw new InvalidOperationException("Capture test cleanup could not confirm its own stopped session: " + stopped.error);
            }
            if (full != null && Directory.Exists(full)) Directory.Delete(full, true);
            _sessionId = null;
            _relativeDirectory = null;
        }













        private static void AssertCaptureSubscriptions(bool active)
        {
            var service = typeof(UPilotConsoleCaptureService);
            int updates = EditorApplication.update?.GetInvocationList().Count(callback =>
                callback.Method.DeclaringType == service && callback.Method.Name == "FlushOnEditorUpdate") ?? 0;
            Assert.That(updates, Is.EqualTo(active ? 1 : 0));
            Assert.That(service.GetField("s_logSubscribed", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null),
                Is.EqualTo(active));
        }

        [Test]
        public void FlowCaptureRouteSurvivesApiCopyAndUsesNativeSessionIdentity()
        {
            var request = new ConsoleCaptureStartPayload { title = "Flow route", path = _relativeDirectory,
                ownerId = "flow-route-test", ownerToken = _ownerToken, requestKey = "route-" + Guid.NewGuid().ToString("N") };
            typeof(ConsoleCaptureStartPayload).GetField("appendSessionDirectory", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(request, true);
            var started = UPilotConsoleCaptureApi.Start(request);
            Assert.That(started.ok, Is.True, started.error);
            _sessionId = started.session.sessionId;
            Assert.That(started.session.directory, Is.EqualTo(Path.Combine(GetOwnedDirectory(_relativeDirectory), _sessionId)));
            Assert.That(request.path, Is.EqualTo(_relativeDirectory));
            Assert.That(UPilotConsoleCaptureApi.Start(request).session.sessionId, Is.EqualTo(_sessionId));
        }

        [Test]
        public async Task FlowCompactCaptureVerifiesAndReadsWithoutPersistingSmallIndex()
        {
            var request = new ConsoleCaptureStartPayload { title = "Flow compact", path = _relativeDirectory,
                ownerId = "flow-compact-test", ownerToken = _ownerToken, requestKey = "compact-" + Guid.NewGuid().ToString("N") };
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(ConsoleCaptureStartPayload).GetField("compactFlowArtifacts", flags).SetValue(request, true);
            var started = UPilotConsoleCaptureApi.Start(request);
            Assert.That(started.ok, Is.True, started.error);
            _sessionId = started.session.sessionId;
            const string marker = "UPILOT_COMPACT_CAPTURE_EVIDENCE";
            Debug.Log(marker);
            var stopped = UPilotConsoleCaptureApi.Stop(_sessionId, _ownerToken);
            Assert.That(stopped.ok, Is.True, stopped.error);
            Assert.That(stopped.session.summaryPath, Is.EqualTo(stopped.session.manifestPath));
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var verified = await UPilotConsoleCaptureApi.VerifyStoppedAsync(_sessionId, budget.Token);
                Assert.That(verified.artifactsVerified, Is.True, verified.errorCode + ": " + verified.errorMessage);
                var read = await UPilotConsoleCaptureApi.ReadAsync(new ConsoleCaptureReadPayload { sessionId = _sessionId, contains = new[] { marker } }, budget.Token);
                Assert.That(read.ok, Is.True, read.error);
                Assert.That(read.indexUsed, Is.False);
                Assert.That(read.logs.Count(record => record.message.Contains(marker)), Is.EqualTo(1));
                string directory = stopped.session.directory;
                var files = await Task.Run(() => Directory.GetFiles(directory).Select(Path.GetFileName).ToArray(), budget.Token);
                Assert.That(files, Is.EquivalentTo(new[] { "session.json", "console.jsonl" }));
            }
            catch (OperationCanceledException error) { Assert.Fail("Compact Capture observation expired: " + error); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FlowSparseCaptureDistinguishesEmptyFromMissing(bool emitRecord)
        {
            var request = new ConsoleCaptureStartPayload { title = "Flow sparse", path = _relativeDirectory, ownerId = "flow-sparse-test",
                ownerToken = _ownerToken, requestKey = "sparse-" + Guid.NewGuid().ToString("N") };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            foreach (string name in new[] { "compactFlowArtifacts", "omitEmptySegment" }) typeof(ConsoleCaptureStartPayload).GetField(name, flags).SetValue(request, true);
            var started = UPilotConsoleCaptureApi.Start(request);
            Assert.That(started.ok, Is.True, started.error); _sessionId = started.session.sessionId;
            if (emitRecord) Debug.Log("FLOW_SPARSE_CAPTURE_TEST_MESSAGE");
            var stopped = UPilotConsoleCaptureApi.Stop(_sessionId, _ownerToken);
            Assert.That(stopped.ok, Is.True, stopped.error);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var verified = await UPilotConsoleCaptureApi.VerifyStoppedAsync(_sessionId, budget.Token);
                Assert.That(verified.artifactsVerified, Is.True, verified.errorMessage);
                Assert.That(stopped.session.segmentCount, Is.EqualTo(emitRecord ? 1 : 0));
                string path = stopped.session.jsonlPath;
                Assert.That(await Task.Run(() => File.Exists(path), budget.Token), Is.EqualTo(emitRecord));
                if (emitRecord)
                {
                    await Task.Run(() => File.Move(path, path + ".missing"), budget.Token);
                    var read = await UPilotConsoleCaptureApi.ReadAsync(new ConsoleCaptureReadPayload { sessionId = _sessionId }, budget.Token);
                    Assert.That(read.ok, Is.False); Assert.That(read.error, Does.Contain("MISSING"));
                }
            }
            catch (OperationCanceledException error) { Assert.Fail("Sparse Capture observation expired: " + error); }
        }

        [Test]
        public void CaptureSubscriptionsExistOnlyWhileOwnedCaptureIsActive()
        {
            AssertCaptureSubscriptions(false);
            var started = Start();
            Assert.That(started.ok, Is.True, started.error);
            for (int i = 0; i < 3; i++)
            {
                Assert.That(UPilotConsoleCaptureApi.Status(_sessionId).session.active, Is.True);
                AssertCaptureSubscriptions(true);
            }
            Assert.That(UPilotConsoleCaptureApi.Stop(_sessionId, "wrong-owner").ok, Is.False);
            AssertCaptureSubscriptions(true);
            const string marker = "UPILOT_CAPTURE_SUBSCRIPTION_SINGLE_RECORD";
            Debug.Log(marker);
            var stopped = UPilotConsoleCaptureApi.Stop(_sessionId, _ownerToken);
            Assert.That(stopped.ok, Is.True, stopped.error);
            AssertCaptureSubscriptions(false);
            Assert.That(File.ReadAllLines(stopped.session.jsonlPath).Count(line => line.Contains(marker)), Is.EqualTo(1));
            Assert.That(UPilotConsoleCaptureApi.Stop(_sessionId, _ownerToken).ok, Is.True);
            AssertCaptureSubscriptions(false);
        }











































        private ConsoleCaptureResult Start(string path = null, bool allowOutsideProject = false, long maxFileBytes = 50L * 1024L * 1024L)
        {
            var result = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload
            {
                title = "AutomationCaptureApiTest",
                path = path ?? _relativeDirectory,
                allowOutsideProject = allowOutsideProject,
                maxFileBytes = maxFileBytes,
                ownerId = "UPilot.Editor.Tests",
                ownerToken = _ownerToken,
                requestKey = Guid.NewGuid().ToString("N"),
                excludeUPilot = false,
                includeStackTrace = true,
                flushIntervalMs = 100,
            });
            if (result.ok && result.session != null) _sessionId = result.session.sessionId;
            return result;
        }
    }
}
