// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    // Synthetic owner signals and report values only: no real compile, reload, build or physical Hook.
    public sealed class UPilotEditorPipelineTracingTests
    {
        private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), nameof(UPilotEditorPipelineTracingTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        [Test]
        public void CommittedCompileObservationPreservesPendingVerificationAndFrozenFacts()
        {
            string path = Path.Combine(_directory, "compile.json");
            var service = CreateCompileOwner(path);
            var observations = new List<UPilotCompileCommittedObservation>();
            Action<UPilotCompileCommittedObservation> observer = value =>
            {
                if (value.CompileOperationId != service.CompileOperationId) return;
                var evidenceLock = typeof(UPilotCompileService).GetField("_compileEvidenceLock", InstancePrivate).GetValue(service);
                Assert.That(System.Threading.Monitor.IsEntered(evidenceLock), Is.False);
                var persisted = JsonUtility.FromJson<CompileErrorsPayload>(File.ReadAllText(path));
                Assert.That(value.EvidenceRevision, Is.EqualTo(persisted.compileEvidence.revision));
                observations.Add(value);
            };
            UPilotCompileService.CommittedStateObserved += observer;
            try
            {
                Signal(service, "OnCompilationStarted", new object[] { null });
                var started = observations.Single();
                Signal(service, "OnAssemblyCompilationFinished", new object[]
                {
                    "Synthetic.dll", new[]
                    {
                        new CompilerMessage { type = CompilerMessageType.Error, message = "synthetic compiler diagnostic" },
                        new CompilerMessage { type = CompilerMessageType.Warning, message = "synthetic compiler warning" },
                    },
                });
                Signal(service, "OnCompilationFinished", new object[] { null });
                var finished = observations.Last();
                Assert.That(finished.Transition, Is.EqualTo("compiler_finished"));
                Assert.That(finished.Phase, Is.EqualTo("compiler_finished"));
                Assert.That(finished.Terminal, Is.False);
                Assert.That(finished.VerificationPending, Is.True);
                Assert.That(finished.ErrorsVerified, Is.False);
                Assert.That(finished.EvidencePersisted, Is.True);
                Assert.That(finished.ErrorCount, Is.EqualTo(1));
                Assert.That(finished.WarningCount, Is.EqualTo(1));
                Assert.That(finished.CompilerFinishedAt, Is.GreaterThan(0));
                Assert.That(finished.CompileOperationId, Is.EqualTo(started.CompileOperationId));
                Assert.That(started.Phase, Is.EqualTo("compiling"), "Later owner commits cannot rewrite an emitted snapshot.");
                Assert.That(started.CompilerFinishedAt, Is.Zero);
                Assert.That(started.ErrorCount, Is.Zero);

                var trace = UPilotCompilationTracePoint.CreateCommittedEvent(finished);
                Assert.That(trace.result, Is.EqualTo("pending"));
                Assert.That(trace.compileOperationId, Is.EqualTo(finished.CompileOperationId));
                Assert.That(trace.requestId, Is.Null.Or.Empty, "Core request identities are details, not tracer request identities.");
                Assert.That(trace.batchId, Is.Null.Or.Empty);
                Assert.That(trace.observationSource, Is.EqualTo("event"));
                Assert.That(trace.causality, Is.EqualTo("unmatched"));
                var details = JsonUtility.FromJson<ObservationDetails>(trace.afterValue);
                Assert.That(details.terminal, Is.False);
                Assert.That(details.errorsVerified, Is.False);
                Assert.That(details.verificationPending, Is.True);
                Assert.That(details.persistenceVerified, Is.True);
            }
            finally { UPilotCompileService.CommittedStateObserved -= observer; }
        }

        [Test]
        public void ThrowingCommittedObserverDoesNotBlockLaterObserversOrChangeTheOwner()
        {
            var service = CreateCompileOwner(Path.Combine(_directory, "compile.json"));
            int delivered = 0;
            Action<UPilotCompileCommittedObservation> throwing = value =>
            {
                if (value.CompileOperationId == service.CompileOperationId)
                    throw new InvalidOperationException("synthetic observation failure");
            };
            Action<UPilotCompileCommittedObservation> following = value =>
            {
                if (value.CompileOperationId == service.CompileOperationId) delivered++;
            };
            UPilotCompileService.CommittedStateObserved += throwing;
            UPilotCompileService.CommittedStateObserved += following;
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("Committed compile observation failed"));
                Signal(service, "OnCompilationStarted", new object[] { null });
                Assert.That(delivered, Is.EqualTo(1));
                Assert.That(service.Phase, Is.EqualTo("compiling"));
                Assert.That(service.Terminal, Is.False);
                Assert.That(service.ErrorsVerified, Is.False);
            }
            finally
            {
                UPilotCompileService.CommittedStateObserved -= throwing;
                UPilotCompileService.CommittedStateObserved -= following;
            }
        }

        [Test]
        public void UnpersistedCompileEvidenceRemainsExplicitlyUnverifiedInTheTrace()
        {
            var service = CreateCompileOwner(_directory);
            UPilotCompileCommittedObservation observed = null;
            Action<UPilotCompileCommittedObservation> observer = value =>
            {
                if (value.CompileOperationId == service.CompileOperationId) observed = value;
            };
            UPilotCompileService.CommittedStateObserved += observer;
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("Persist/readback compile evidence failed"));
                Signal(service, "OnCompilationStarted", new object[] { null });
                Assert.That(observed, Is.Not.Null);
                Assert.That(observed.EvidencePersisted, Is.False);
                var trace = UPilotCompilationTracePoint.CreateCommittedEvent(observed);
                Assert.That(JsonUtility.FromJson<ObservationDetails>(trace.afterValue).persistenceVerified, Is.False);
                Assert.That(service.Terminal, Is.False);
                Assert.That(service.ErrorsVerified, Is.False);
            }
            finally { UPilotCompileService.CommittedStateObserved -= observer; }
        }

        [Test]
        public void AssemblyCallbacksReportOnlyObservedFactsAndStopAfterUninstall()
        {
            var sink = new RecordingSink();
            var context = CreateContext(sink);
            var provider = new UPilotCompilationTracePoint();
            Assert.That(provider.Install(context).Success, Is.True);
            try
            {
                Signal(provider, "OnCompilationStarted", new object[] { new object() });
                Signal(provider, "OnCompilationFinished", new object[] { new object() });
                Assert.That(sink.Events.Select(value => value.methodSignature), Is.EqualTo(new[]
                {
                    "CompilationPipeline.compilationStarted", "CompilationPipeline.compilationFinished",
                }));
                Assert.That(sink.Events.All(value => value.result == "observed"), Is.True);
                Assert.That(JsonUtility.FromJson<ObservationDetails>(sink.Events.Last().afterValue).compileTerminal, Is.False);
                sink.Events.Clear();
                Signal(provider, "OnAssemblyFinished", new object[]
                {
                    "Unmatched.dll", new[]
                    {
                        new CompilerMessage { type = CompilerMessageType.Error },
                        new CompilerMessage { type = CompilerMessageType.Warning },
                        new CompilerMessage { type = CompilerMessageType.Warning },
                    },
                });
                var unmatched = sink.Events.Single();
                var details = JsonUtility.FromJson<ObservationDetails>(unmatched.afterValue);
                Assert.That(details.intervalKnown, Is.False);
                Assert.That(details.compileTerminal, Is.False);
                Assert.That(details.errorCount, Is.EqualTo(1));
                Assert.That(details.warningCount, Is.EqualTo(2));
                Assert.That(unmatched.result, Is.EqualTo("observed"));

                Signal(provider, "OnAssemblyStarted", new object[] { "Matched.dll" });
                Signal(provider, "OnAssemblyFinished", new object[] { "Matched.dll", Array.Empty<CompilerMessage>() });
                var matched = sink.Events.Last();
                var interval = JsonUtility.FromJson<ObservationDetails>(matched.afterValue);
                Assert.That(interval.intervalKnown, Is.True);
                Assert.That(interval.observedIntervalMilliseconds, Is.GreaterThanOrEqualTo(0));
                Assert.That(matched.durationMilliseconds, Is.Zero, "Async Unity event intervals are not actual compiler duration.");
                Signal(provider, "OnAssemblyNotRequired", new object[] { "Cached.dll" });
                Assert.That(sink.Events.Last().methodSignature, Is.EqualTo("CompilationPipeline.assemblyCompilationNotRequired"));
                Assert.That(JsonUtility.FromJson<ObservationDetails>(sink.Events.Last().afterValue).compileTerminal, Is.False);
                Signal(provider, "OnAssemblyStarted", new object[] { "Interrupted.dll" });
                Assert.That(provider.Uninstall(context).Success, Is.True);
                Assert.That(sink.Events.Last().result, Is.EqualTo("unobserved"));
                Assert.That(sink.Events.Last().phase, Is.EqualTo("interrupted"));
                int delivered = sink.Events.Count;
                Signal(provider, "OnAssemblyFinished", new object[] { "AfterUninstall.dll", Array.Empty<CompilerMessage>() });
                Assert.That(sink.Events.Count, Is.EqualTo(delivered));
            }
            finally { provider.Uninstall(context); }
        }

        [Test]
        public void AssemblyDiagnosticsRemainBoundedAndReportEveryTruncation()
        {
            var sink = new RecordingSink();
            var context = CreateContext(sink);
            var provider = new UPilotCompilationTracePoint();
            Assert.That(provider.Install(context).Success, Is.True);
            try
            {
                var messages = Enumerable.Range(0, 67).Select(index => new CompilerMessage
                {
                    type = index % 2 == 0 ? CompilerMessageType.Error : CompilerMessageType.Warning,
                    message = new string('m', 5000), file = new string('f', 2000), line = index + 1, column = 7,
                }).ToArray();
                Signal(provider, "OnAssemblyFinished", new object[] { "Synthetic.dll", messages });
                var details = JsonUtility.FromJson<ObservationDetails>(sink.Events.Single().afterValue);
                Assert.That(details.diagnosticCount, Is.EqualTo(67));
                Assert.That(details.diagnosticsTruncated, Is.True);
                Assert.That(details.diagnostics, Has.Length.EqualTo(64));
                Assert.That(details.errorCount, Is.EqualTo(34));
                Assert.That(details.warningCount, Is.EqualTo(33));
                Assert.That(details.diagnostics[0].type, Is.EqualTo("Error"));
                Assert.That(details.diagnostics[0].line, Is.EqualTo(1));
                Assert.That(details.diagnostics[0].column, Is.EqualTo(7));
                Assert.That(details.diagnostics[0].message, Does.StartWith("mmmm"));
                Assert.That(details.diagnostics[0].message.Length, Is.LessThanOrEqualTo(4096));
                Assert.That(details.diagnostics[0].file.Length, Is.LessThanOrEqualTo(1024));
                Assert.That(details.diagnostics[0].messageTruncated, Is.True);
                Assert.That(details.diagnostics[0].fileTruncated, Is.True);
                Assert.That(messages[0].message.Length, Is.EqualTo(5000), "Observation cannot mutate compiler evidence.");
            }
            finally { provider.Uninstall(context); }
        }

        [Test]
        public void OfficialPipelineCallbackCannotPropagateAnObservationSinkFailure()
        {
            var context = CreateContext(new ThrowingSink());
            var provider = new UPilotCompilationTracePoint();
            Assert.That(provider.Install(context).Success, Is.True);
            try
            {
                LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: synthetic sink failure"));
                Assert.DoesNotThrow(() => Signal(provider, "OnCompilationStarted", new object[] { null }));
            }
            finally { provider.Uninstall(context); }
        }

        [Test]
        public void ReloadBoundaryRequiresTheOriginalProcessAndADifferentDomain()
        {
            var boundary = new UPilotAssemblyReloadTracePoint.ReloadBoundary
            {
                observationId = "accepted-observation", processId = 123, oldDomainId = 7,
                startedTimestamp = 1, startedUtcMilliseconds = 1,
            };
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(boundary, 123, 8), Is.True);
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(boundary, 456, 8), Is.False);
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(boundary, 123, 7), Is.False);
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(null, 123, 8), Is.False);
            boundary.observationId = string.Empty;
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(boundary, 123, 8), Is.False);
            boundary.observationId = "accepted-observation";
            boundary.startedTimestamp = 0;
            Assert.That(UPilotAssemblyReloadTracePoint.MatchesNewDomain(boundary, 123, 8), Is.False);
        }

        [TestCase(BuildResult.Succeeded, "succeeded")]
        [TestCase(BuildResult.Unknown, "unknown")]
        public void BuildResultsPreserveTheActualReportOutcome(BuildResult actual, string expected)
        {
            Assert.That(UPilotBuildPlayerTracePoint.BuildResultLabel(actual), Is.EqualTo(expected));
        }

        [Test]
        public void MissingBuildReportsAndExceptionsCannotBecomeSuccess()
        {
            var missing = UPilotBuildPlayerTracePoint.DescribeBuildReport(null);
            Assert.That(missing.result, Is.EqualTo("unknown"));
            Assert.That(missing.reportAvailable, Is.False);
            var failed = UPilotBuildPlayerTracePoint.DescribeBuildReport(null, new InvalidOperationException("synthetic build exception"));
            Assert.That(failed.result, Is.EqualTo("exception"));
            Assert.That(failed.reportAvailable, Is.False);
        }

        [Test]
        public void BuildStepEvidenceBoundsStepsMessagesAndTextWithoutChangingInput()
        {
            string longName = new string('n', 300);
            string longMessage = new string('m', 300);
            var message = WithProperties<BuildStepMessage>(new Dictionary<string, object>
            {
                { "type", LogType.Warning }, { "content", longMessage },
            });
            var messages = Enumerable.Repeat(message, 7).ToArray();
            var step = WithProperties<BuildStep>(new Dictionary<string, object>
            {
                { "name", longName }, { "depth", 2 }, { "messages", messages },
            });
            var steps = Enumerable.Repeat(step, UPilotBuildPlayerTracePoint.MaximumBuildSteps + 3).ToArray();
            var details = new UPilotBuildPlayerTracePoint.BuildReportDetails();
            UPilotBuildPlayerTracePoint.PopulateBuildSteps(details, steps);
            Assert.That(details.stepCount, Is.EqualTo(steps.Length));
            Assert.That(details.stepsTruncated, Is.True);
            Assert.That(details.steps, Has.Count.EqualTo(UPilotBuildPlayerTracePoint.MaximumBuildSteps));
            Assert.That(details.steps[0].depth, Is.EqualTo(2));
            Assert.That(details.steps[0].messageCount, Is.EqualTo(7));
            Assert.That(details.steps[0].messagesTruncated, Is.True);
            Assert.That(details.steps[0].messages, Has.Count.EqualTo(4));
            Assert.That(details.steps[0].name.Length, Is.LessThan(longName.Length));
            Assert.That(details.steps[0].messages[0].Length, Is.LessThan(longMessage.Length));
            Assert.That(details.steps[0].name.Length, Is.LessThanOrEqualTo(256));
            Assert.That(details.steps[0].messages[0].Substring("Warning: ".Length).Length, Is.LessThanOrEqualTo(256));
            Assert.That(steps[0].name, Is.EqualTo(longName));
            Assert.That(steps[0].messages, Has.Length.EqualTo(7));
            Assert.That(steps[0].messages[0].content, Is.EqualTo(longMessage));
        }

        [Test]
        public void BuildPlayerUsesTheCommonOptionsEntryAndAllPipelinePointsDefaultToPassThrough()
        {
            var provider = new UPilotBuildPlayerTracePoint();
            var targets = (IEnumerable<MethodInfo>)typeof(UPilotBuildPlayerTracePoint)
                .GetMethod("GetTargets", InstancePrivate).Invoke(provider, null);
            var target = targets.Single();
            Assert.That(target.DeclaringType, Is.EqualTo(typeof(BuildPipeline)));
            Assert.That(target.Name, Is.EqualTo(nameof(BuildPipeline.BuildPlayer)));
            Assert.That(target.GetParameters().Select(parameter => parameter.ParameterType), Is.EqualTo(new[] { typeof(BuildPlayerOptions) }));
            foreach (var type in new[]
            {
                typeof(UPilotCompilationTracePoint), typeof(UPilotAssemblyReloadTracePoint), typeof(UPilotBuildPlayerTracePoint),
            })
            {
                Assert.That(type.GetCustomAttribute<UPilotMonoHookPointAttribute>().DefaultEnabled, Is.False, type.Name);
                var policy = (IUPilotMonoHookExecutionPolicyProvider)Activator.CreateInstance(type, true);
                Assert.That(policy.GuaranteesPassThrough, Is.True, type.Name);
                Assert.That(policy.SupportsInterception, Is.False, type.Name);
                Assert.That(policy.ExecutionMode, Is.EqualTo(UPilotMonoHookExecutionMode.PassThrough), type.Name);
            }
        }

        private UPilotCompileService CreateCompileOwner(string evidencePath) => (UPilotCompileService)Activator.CreateInstance(
            typeof(UPilotCompileService), InstancePrivate, null,
            new object[] { evidencePath, _directory, 123, 456L, Guid.NewGuid().ToString("N") }, null);

        private static void Signal(object target, string method, object[] arguments) =>
            target.GetType().GetMethod(method, InstancePrivate).Invoke(target, arguments);

        private static UPilotMonoHookContext CreateContext(IUPilotMonoHookEventSink sink) =>
            (UPilotMonoHookContext)Activator.CreateInstance(typeof(UPilotMonoHookContext), InstancePrivate,
                null, new object[] { new NoHookFactory(), sink, Application.unityVersion }, null);

        private static T WithProperties<T>(Dictionary<string, object> values) where T : struct
        {
            object boxed = default(T);
            foreach (var item in values)
            {
                var field = typeof(T).GetField("<" + item.Key + ">k__BackingField", InstancePrivate);
                Assert.That(field, Is.Not.Null, typeof(T).Name + "." + item.Key + " fixture field");
                field.SetValue(boxed, item.Value);
            }
            return (T)boxed;
        }

        private sealed class RecordingSink : IUPilotMonoHookEventSink
        {
            internal readonly List<UPilotMonoHookEvent> Events = new List<UPilotMonoHookEvent>();
            public long Publish(UPilotMonoHookEvent value) { Events.Add(value.Copy()); return Events.Count; }
        }

        private sealed class NoHookFactory : IUPilotMonoHookFactory
        {
            public IUPilotMonoHookHandle Install(MethodBase target, MethodInfo replacement, MethodInfo proxy, string ownerId) =>
                throw new InvalidOperationException("This fixture must never install a physical Hook.");
        }

        private sealed class ThrowingSink : IUPilotMonoHookEventSink
        {
            public long Publish(UPilotMonoHookEvent value) => throw new InvalidOperationException("synthetic sink failure");
        }

        [Serializable]
        private sealed class ObservationDetails
        {
            public bool terminal, errorsVerified, verificationPending, persistenceVerified, intervalKnown, compileTerminal, diagnosticsTruncated;
            public double observedIntervalMilliseconds;
            public int errorCount, warningCount, diagnosticCount;
            public DiagnosticDetails[] diagnostics;
        }

        [Serializable]
        private sealed class DiagnosticDetails
        {
            public string type, message, file;
            public int line, column;
            public bool messageTruncated, fileTruncated;
        }
    }
}
