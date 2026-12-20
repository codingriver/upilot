using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowPlanSourceDiscoveryTests
    {
        private static int s_calls, s_initializers, s_buildThread, s_captureCalls, s_captureThread;
        private static string s_captureValue, s_captured;
        private static readonly InvalidOperationException BuildError = new("controlled builder failure");

        // These methods intentionally have no production discovery attributes. Test candidates stay isolated.
        public sealed class Factories
        {
            public static string Fresh() { s_calls++; return Guid.NewGuid().ToString("N"); }
            public static string Throwing() { s_calls++; throw BuildError; }
            public static string Preview()
            {
                s_calls++; s_buildThread = Thread.CurrentThread.ManagedThreadId;
                return "{\"caseDefinitions\":[{\"caseId\":\"a\",\"normal\":[{\"stepId\":\"not.registered\",\"timeoutMs\":-5}]},{}],"
                    + "\"selection\":[{\"caseId\":\"a\",\"selectionId\":\"one\"},{\"caseId\":\"a\",\"selectionId\":\"two\"}]}";
            }
            public static string WithArgument(string value) => value;
            public static string Capture()
            {
                s_captureCalls++; s_captureThread = Thread.CurrentThread.ManagedThreadId;
                return s_captureValue + "|" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            }
            public static string Captured(string snapshot) { s_captured = snapshot; return Preview(); }
            public static string ThrowCapture() { s_captureCalls++; throw BuildError; }
            public static string RunFailure(string snapshot)
            {
                s_captured = snapshot; s_calls++; s_buildThread = Thread.CurrentThread.ManagedThreadId;
                // Distinct controlled inputs must not collide with the logger's terminal-root deduplication.
                throw new InvalidOperationException("controlled run preparation failure: " + snapshot);
            }
            public string Instance() => "";
            public static int WrongReturn() => 1;
            public static string Generic<T>() => "";
            private static string Hidden() => "";
        }
        public static class InitializingFactory
        {
            static InitializingFactory() { s_initializers++; }
            public static string Build() => "";
        }
        public static class GenericFactories<T>
        {
            public static string Build() => "";
        }

        private static KeyValuePair<MethodInfo, FlowPlanSourceAttribute> Candidate(string method, string id = "case.one",
            bool backgroundSafe = false, string capture = "") =>
            new(typeof(Factories).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance),
                new FlowPlanSourceAttribute(id) { DisplayName = "Case one", BackgroundSafe = backgroundSafe, CaptureMethod = capture });

        [Test]
        public void CatalogReadsDeclarationsWithoutCallingFactoriesOrOwnerInitializer()
        {
            s_calls = 0;
            int before = s_initializers;
            var initializer = new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(
                typeof(InitializingFactory).GetMethod("Build"), new FlowPlanSourceAttribute("initializer"));
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Fresh"), Candidate("Throwing", "throws"), initializer });
            Assert.That(discovery.Catalog().All(source => source.valid), Is.True);
            Assert.That(discovery.Catalog(), Has.Length.EqualTo(3));
            Assert.That(s_calls, Is.Zero);
            Assert.That(s_initializers, Is.EqualTo(before));
        }

        [Test]
        public void BuildInvokesOnceAndCatalogCopiesCannotChangeItsIdentity()
        {
            s_calls = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Fresh") });
            var source = discovery.Catalog().Single();
            string key = source.sourceKey, revision = source.implementationRevision;
            source.valid = false; source.sourceKey = "modified";
            string plan = discovery.Build(key, revision);
            Assert.That(plan, Has.Length.EqualTo(32));
            Assert.That(s_calls, Is.EqualTo(1));
            Assert.That(discovery.Catalog().Single().sourceKey, Is.EqualTo(key));
            Assert.That(discovery.IsCurrent(key, revision), Is.True);
        }

        [Test]
        public void InvalidMethodSignaturesRemainVisibleAndCannotBuild()
        {
            foreach (string name in new[] { "WithArgument", "Instance", "WrongReturn", "Generic", "Hidden" })
            {
                var discovery = new FlowPlanSourceDiscovery(new[] { Candidate(name) });
                var source = discovery.Catalog().Single();
                Assert.That(source.valid, Is.False, name);
                Assert.That(source.diagnostics.Select(item => item.code), Does.Contain("FLOW_CSHARP_SOURCE_SIGNATURE_INVALID"), name);
                Assert.Throws<FlowArgumentValidationException>(() => discovery.Build(source.sourceKey, source.implementationRevision));
            }
            var generic = new FlowPlanSourceDiscovery(new[] {
                new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(typeof(GenericFactories<int>).GetMethod("Build"), new FlowPlanSourceAttribute("generic")) });
            Assert.That(generic.Catalog().Single().valid, Is.False);
        }

        [Test]
        public void MissingOrUnstableIdsAreRejected()
        {
            foreach (string id in new[] { null, "", " ", " padded", "line\nbreak" })
            {
                var source = new FlowPlanSourceDiscovery(new[] { Candidate("Fresh", id) }).Catalog().Single();
                Assert.That(source.valid, Is.False);
                Assert.That(source.diagnostics.Select(item => item.code), Does.Contain("FLOW_CSHARP_SOURCE_ID_INVALID"));
            }
        }

        [Test]
        public void DuplicateIdsRejectEveryDeclarationWithoutInvokingEither()
        {
            s_calls = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Fresh"), Candidate("Throwing") });
            foreach (var source in discovery.Catalog())
            {
                Assert.That(source.valid, Is.False);
                Assert.That(source.diagnostics.Select(item => item.code), Does.Contain("FLOW_CSHARP_SOURCE_DUPLICATE"));
                Assert.Throws<FlowArgumentValidationException>(() => discovery.Build(source.sourceKey, source.implementationRevision));
            }
            Assert.That(s_calls, Is.Zero);
        }

        [Test]
        public void StaleRevisionRejectsBeforeConstruction()
        {
            s_calls = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Fresh") });
            var source = discovery.Catalog().Single();
            Assert.That(discovery.IsCurrent(source.sourceKey, "another-domain"), Is.False);
            Assert.Throws<FlowArgumentValidationException>(() => discovery.Build(source.sourceKey, "another-domain"));
            Assert.That(s_calls, Is.Zero);
        }

        [Test]
        public void FactoryFailurePreservesOriginalExceptionAndDoesNotRetry()
        {
            s_calls = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Throwing") });
            var source = discovery.Catalog().Single();
            var error = Assert.Throws<InvalidOperationException>(() => discovery.Build(source.sourceKey, source.implementationRevision));
            Assert.That(error, Is.SameAs(BuildError));
            Assert.That(error.StackTrace, Does.Contain(nameof(Factories.Throwing)));
            Assert.That(s_calls, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PresentationBuildsOnceOnDeclaredThreadAndKeepsInvalidBusinessContentWithoutValidation(bool backgroundSafe)
        {
            s_calls = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Preview", backgroundSafe: backgroundSafe) });
            var source = discovery.Catalog().Single();
            FlowSourceCatalogFile file = null;
            try { file = await FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(source, discovery.Build, default); }
            catch (OperationCanceledException) { Assert.Fail("Unexpected preview cancellation."); }
            Assert.That(s_calls, Is.EqualTo(1));
            Assert.That(s_buildThread == mainThread, Is.EqualTo(!backgroundSafe));
            Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(mainThread));
            Assert.That(file.preview.cases, Has.Length.EqualTo(2));
            Assert.That(file.selection, Has.Length.EqualTo(2));
            Assert.That(file.preview.steps.Single().stepId, Is.EqualTo("not.registered"));
            Assert.That(file.preview.steps.Single().timeout, Is.EqualTo("-5 ms"));
            Assert.That(file.validation, Is.Null);
            Assert.That(file.sourceSha256, Is.Null);
            Assert.That(file.unvalidated, Is.True);
            Assert.That(file.pending, Is.False);
        }

        [TestCase("throw", false)]
        [TestCase("empty", false)]
        [TestCase("syntax", false)]
        [TestCase("oversized", false)]
        [TestCase("throw", true)]
        [TestCase("empty", true)]
        [TestCase("syntax", true)]
        [TestCase("oversized", true)]
        public async Task PreviewFailureKeepsSourceAndLogsWithoutRetry(string failure, bool backgroundSafe)
        {
            var source = new FlowCSharpPlanSource { sourceKey = "csharp:preview-failure/" + failure,
                valid = true, backgroundSafe = backgroundSafe };
            int calls = 0;
            string Build(string key, string revision)
            {
                calls++;
                return failure switch {
                    "throw" => throw new InvalidOperationException("controlled preview builder failure"),
                    "empty" => " ", "syntax" => "{", _ => new string('x', 4 * 1024 * 1024 + 1)
                };
            }
            LogAssert.Expect(LogType.Error, new Regex("生成 C# 展示内容：" + Regex.Escape(source.sourceKey)));
            try
            {
                var file = await FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(source, Build, default);
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(file.sourcePath, Is.EqualTo(source.sourceKey));
                Assert.That(file.csharpSource, Is.Not.Null);
                Assert.That(file.preview.diagnostics.Single().severity, Is.EqualTo("error"));
                Assert.That(file.validation, Is.Null);
                Assert.That(file.selection, Is.Empty);
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected preview cancellation."); }
            finally { FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.CSharpPreview:" + source.sourceKey); }
        }

        [Test]
        public async Task InvalidDeclarationAndCanceledPreviewNeverInvokeBuilder()
        {
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("WrongReturn") });
            var source = discovery.Catalog().Single();
            int calls = 0;
            string Build(string key, string revision) { calls++; return "{}"; }
            var file = await FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(source, Build, default);
            Assert.That(file.preview.diagnostics.Single().code, Is.EqualTo("FLOW_CSHARP_SOURCE_SIGNATURE_INVALID"));
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            OperationCanceledException observed = null;
            try { await FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(source, Build, canceled.Token); }
            catch (OperationCanceledException error) { observed = error; }
            Assert.That(observed, Is.Not.Null);
            Assert.That(calls, Is.Zero);
        }

        [Test]
        public async Task TypeCacheDiscoveryWorksOnWorkerAndReturnsTheSameDeclarations()
        {
            int mainThread = Thread.CurrentThread.ManagedThreadId, worker = mainThread;
            var expected = new FlowPlanSourceDiscovery().Catalog();
            FlowCSharpPlanSource[] actual = null;
            try { actual = await Task.Run(() => { worker = Thread.CurrentThread.ManagedThreadId;
                return new FlowPlanSourceDiscovery().Catalog(); }); }
            catch (OperationCanceledException) { Assert.Fail("Unexpected metadata cancellation."); }
            Assert.That(worker, Is.Not.EqualTo(mainThread));
            Assert.That(actual.Select(item => item.sourceKey), Is.EqualTo(expected.Select(item => item.sourceKey)));
            Assert.That(actual.Select(item => item.valid), Is.EqualTo(expected.Select(item => item.valid)));
        }

        [Test]
        public async Task ScanDiscoversOnceAndCapturesOnMainBeforeBackgroundConstruction()
        {
            s_calls = s_captureCalls = 0; s_captureValue = "first";
            int mainThread = Thread.CurrentThread.ManagedThreadId, discoveries = 0, discoveryThread = mainThread;
            var scan = new FlowExecutionService.CSharpPreviewScan(() => {
                discoveries++; discoveryThread = Thread.CurrentThread.ManagedThreadId;
                return new FlowPlanSourceDiscovery(new[] {
                    Candidate("Captured", "one", true, "Capture"), Candidate("Preview", "two", true) });
            });
            try
            {
                var files = await FlowExecutionService.ReadCSharpFlowCatalogAsync(scan.Discover, default);
                Assert.That(discoveryThread, Is.Not.EqualTo(mainThread));
                Assert.That(s_calls, Is.Zero); Assert.That(s_captureCalls, Is.Zero);
                var captured = files.Single(file => file.csharpSource.id == "one");
                // A mutable display descriptor cannot change the authoritative declared threading contract.
                captured.csharpSource.backgroundSafe = false; captured.csharpSource.captureMethod = "missing";
                var first = await scan.ReadAsync(captured.csharpSource, default);
                Assert.That(first.preview.cases, Has.Length.EqualTo(2));
                Assert.That(s_captureThread, Is.EqualTo(mainThread));
                Assert.That(s_buildThread, Is.Not.EqualTo(mainThread));
                Assert.That(s_captured, Is.EqualTo("first|" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().path));
                var second = await scan.ReadAsync(files.Single(file => file.csharpSource.id == "two").csharpSource, default);
                Assert.That(second.preview.cases, Has.Length.EqualTo(2));
                Assert.That(discoveries, Is.EqualTo(1)); Assert.That(s_calls, Is.EqualTo(2));
                Assert.That(s_captureCalls, Is.EqualTo(1));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected scan cancellation."); }
        }

        [TestCase("missing")]
        [TestCase("WithArgument")]
        [TestCase("WrongReturn")]
        [TestCase("Instance")]
        [TestCase("Generic")]
        public void InvalidCaptureDeclarationRemainsVisibleWithoutInvokingEitherMethod(string capture)
        {
            s_calls = s_captureCalls = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("Captured", capture: capture, backgroundSafe: true) });
            var source = discovery.Catalog().Single();
            Assert.That(source.valid, Is.False);
            Assert.That(source.diagnostics.Select(item => item.code), Does.Contain("FLOW_CSHARP_CAPTURE_SIGNATURE_INVALID"));
            Assert.Throws<FlowArgumentValidationException>(() => discovery.Capture(source.sourceKey, source.implementationRevision));
            Assert.That(s_captureCalls, Is.Zero); Assert.That(s_calls, Is.Zero);
        }

        [Test]
        public async Task CaptureFailureKeepsSourceAndNeverDispatchesBackgroundBuilder()
        {
            s_calls = s_captureCalls = 0;
            var scan = new FlowExecutionService.CSharpPreviewScan(() => new FlowPlanSourceDiscovery(new[] {
                Candidate("Captured", backgroundSafe: true, capture: "ThrowCapture") }));
            var sources = await FlowExecutionService.ReadCSharpFlowCatalogAsync(scan.Discover, default);
            var source = sources.Single().csharpSource;
            LogAssert.Expect(LogType.Error, new Regex("生成 C# 展示内容：" + Regex.Escape(source.sourceKey)));
            try
            {
                var file = await scan.ReadAsync(source, default);
                Assert.That(file.preview.diagnostics.Single().stage, Is.EqualTo("capture"));
                Assert.That(s_calls, Is.Zero); Assert.That(s_captureCalls, Is.EqualTo(1));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected capture cancellation."); }
            finally { FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.CSharpPreview:" + source.sourceKey); }
        }

        [Test]
        public async Task ExplicitRunRecapturesAndConstructsAfreshOnMainEvenForBackgroundSafeSources()
        {
            s_calls = s_captureCalls = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId, discoveries = 0;
            var discovery = new FlowPlanSourceDiscovery(new[] { Candidate("RunFailure", backgroundSafe: true, capture: "Capture") });
            var source = discovery.Catalog().Single();
            for (int index = 0; index < 2; index++)
            {
                s_captureValue = "run-" + index;
                LogAssert.Expect(LogType.Error, new Regex("C# Flow plan construction failed: " + Regex.Escape(source.sourceKey)));
                try
                {
                    var prepared = await FlowExecutionService.PrepareCSharpFlowSourceAsyncCore(source, () => {
                        Assert.That(Thread.CurrentThread.ManagedThreadId, Is.Not.EqualTo(mainThread));
                        discoveries++; return discovery;
                    }, default);
                    Assert.That(prepared.PlanJson, Is.Null);
                    Assert.That(prepared.Catalog.validation.diagnostics.Single().code, Is.EqualTo("FLOW_CSHARP_SOURCE_BUILD_FAILED"));
                    Assert.That(s_captureThread, Is.EqualTo(mainThread)); Assert.That(s_buildThread, Is.EqualTo(mainThread));
                    Assert.That(s_captured, Does.StartWith("run-" + index + "|"));
                }
                catch (OperationCanceledException) { Assert.Fail("Unexpected run preparation cancellation."); }
            }
            Assert.That(s_calls, Is.EqualTo(2)); Assert.That(s_captureCalls, Is.EqualTo(2));
            Assert.That(discoveries, Is.EqualTo(2));
        }

        [Test]
        public void PreparedIdentityContentAndFailureStayFrozenWhenDisplayDataChanges()
        {
            var source = new FlowCSharpPlanSource { sourceKey = "original", implementationRevision = "revision" };
            var catalog = new FlowSourceCatalogFile { sourceSha256 = "hash", validation = new FlowSourceValidationResult {
                diagnostics = new[] { new FlowSourceDiagnostic { code = "BUILD_FAILED", message = "original failure" } }
            } };
            var built = new FlowPreparedCSharpSource(source, "frozen JSON", catalog);
            var failed = new FlowPreparedCSharpSource(source, null, catalog);
            source.sourceKey = "changed"; source.implementationRevision = "changed";
            catalog.sourceSha256 = "changed"; catalog.validation.ok = true;
            catalog.validation.authoredPlanJson = "changed";
            catalog.validation.diagnostics[0].message = "changed";
            Assert.That(built.SourceKey, Is.EqualTo("original"));
            Assert.That(built.ImplementationRevision, Is.EqualTo("revision"));
            Assert.That(built.SourceSha256, Is.EqualTo("hash"));
            Assert.That(built.PlanJson, Is.EqualTo("frozen JSON"));
            var failure = failed.CopyBuildFailure();
            Assert.That(failure.ok, Is.False);
            Assert.That(failure.diagnostics.Single().message, Is.EqualTo("original failure"));
            failure.ok = true; failure.diagnostics[0].message = "changed again";
            Assert.That(failed.CopyBuildFailure().ok, Is.False);
            Assert.That(failed.CopyBuildFailure().diagnostics.Single().message, Is.EqualTo("original failure"));
        }
    }
}
