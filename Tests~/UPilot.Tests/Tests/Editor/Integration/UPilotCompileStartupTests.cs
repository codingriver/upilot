// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotCompileStartupTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private string _directory, _path;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "UPilotCompileStartupTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "CompileErrors.json");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        private UPilotCompileService Create(long processCreatedAt = 456, string producer = "producer") =>
            new UPilotCompileService(_path, _directory, 123, processCreatedAt, producer);



        private static void Signal(UPilotCompileService service, string callback) =>
            typeof(UPilotCompileService).GetMethod(callback, Private).Invoke(service, new object[] { null });

        private UPilotCompileService CreateVerifiedHistory()
        {
            var service = Create();
            Signal(service, "OnCompilationStarted");
            Signal(service, "OnCompilationFinished");
            Assert.That(service.CompleteVerification(), Is.True);
            return service;
        }

        private string MigrationPath(string filename)
        {
            var directory = Path.Combine(_directory, "Logs", "UPilot");
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, filename);
        }

        private string ProducerSessionKey => "CodingRiver.UPilot.CompileProducerEpoch|" + _directory + "|123|456";

        private void WriteMigrationHistory(string epoch, int processId = 123, long processCreatedAt = 456,
            string projectPath = null)
        {
            projectPath ??= _directory;
            CreateVerifiedHistory();
            var compile = JsonUtility.FromJson<CompileErrorsPayload>(File.ReadAllText(_path));
            compile.compileEvidence.projectPath = projectPath;
            compile.compileEvidence.processId = processId;
            compile.compileEvidence.processCreatedAt = processCreatedAt;
            compile.compileEvidence.producerEpoch = epoch;
            File.WriteAllText(MigrationPath("CompileErrors.json"), JsonUtility.ToJson(compile));
            File.WriteAllText(MigrationPath("EditorExecutionState.json"), JsonUtility.ToJson(new EditorExecutionStatePayload
            {
                projectId = UPilotEditorProcess.ComputeProjectPathHash(projectPath),
                processId = processId,
                processCreatedAt = processCreatedAt,
                producerEpoch = epoch,
            }));
        }

        private static void AssertUnknown(UPilotCompileService service, string reason)
        {
            var payload = service.BuildLastCompileErrorsPayload();
            Assert.That(service.Phase, Is.EqualTo("unknown"));
            Assert.That(payload.phase, Is.EqualTo("unknown"));
            Assert.That(service.EvidenceUnavailableReason, Is.EqualTo(reason));
            Assert.That(payload.evidenceUnavailableReason, Is.EqualTo(reason));
            Assert.That(payload.terminal, Is.False);
            Assert.That(payload.errorsVerified, Is.False);
            Assert.That(payload.verificationPending, Is.False);
            Assert.That(payload.compileEvidence, Is.Null);
        }

















        [TestCase("completed", false)]
        [TestCase("failed", false)]
        [TestCase("compiling", false)]
        [TestCase("completed", true)]
        public void NewProcessDoesNotRestoreHistoricalTask(string phase, bool reusedPid)
        {
            var previous = Create();
            Signal(previous, "OnCompilationStarted");
            if (phase == "failed")
                typeof(UPilotCompileService).GetMethod("OnAssemblyCompilationFinished", Private).Invoke(previous,
                    new object[] { "fixture.dll", new[] { new CompilerMessage { type = CompilerMessageType.Error,
                        message = "old error", file = "Assets/Synthetic.cs", line = 1, column = 1 } } });
            if (phase != "compiling")
            {
                Signal(previous, "OnCompilationFinished");
                Assert.That(previous.CompleteVerification(), Is.True, previous.VerificationFailure);
                Assert.That(previous.Phase, Is.EqualTo(phase));
            }
            var record = JsonUtility.FromJson<CompileErrorsPayload>(File.ReadAllText(_path));
            record.requestId = "historical-request";
            record.writeBatchId = "historical-batch";
            record.writeBatchCreatedAt = 100;
            record.compileOrigin = "mcp";
            File.WriteAllText(_path, JsonUtility.ToJson(record));
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);

            var current = new UPilotCompileService(_path, _directory, reusedPid ? 123 : 124, 457, "new-producer");
            AssertUnknown(current, "compile_not_observed");
            var payload = current.BuildLastCompileErrorsPayload();
            Assert.That(payload.compileOperationId, Is.Empty);
            Assert.That(payload.requestId, Is.Empty);
            Assert.That(payload.writeBatchId, Is.Empty);
            Assert.That(payload.writeBatchCreatedAt, Is.Zero);
            Assert.That(payload.compileOrigin, Is.Empty);
            Assert.That(payload.reloadId, Is.Empty);
            Assert.That(payload.startedAt, Is.Zero);
            Assert.That(payload.finishedAt, Is.Zero);
            Assert.That(payload.lastProgressAt, Is.Zero);
            Assert.That(payload.lastCompileVerifiedAt, Is.Zero);
            Assert.That(payload.lastCompilerFinishedAt, Is.Zero);
            Assert.That(payload.total, Is.Zero);
            Assert.That(current.HasCompileErrors, Is.False);
            var view = new UPilotCompileTaskView(current.ReadCommittedObservation());
            Assert.That(view.Summary, Is.EqualTo("无"));
            Assert.That(view.EvidenceNotice, Is.Empty);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(bytes));
            Assert.That(File.GetLastWriteTimeUtc(_path), Is.EqualTo(modified));
        }

        [TestCase("producer", "producer_identity_mismatch")]
        [TestCase("project", "producer_identity_mismatch")]
        [TestCase("missing-identity", "producer_identity_mismatch")]
        [TestCase("milestones", "compile_evidence_invalid")]
        public void InvalidRecordStillShowsSpecificDiagnostic(string changed, string reason)
        {
            CreateVerifiedHistory();
            var record = JsonUtility.FromJson<CompileErrorsPayload>(File.ReadAllText(_path));
            switch (changed)
            {
                case "producer": record.compileEvidence.producerEpoch = "unexpected"; break;
                case "project": record.compileEvidence.projectPath = Path.Combine(_directory, "other"); break;
                case "missing-identity": record.compileEvidence.processCreatedAt = 0; break;
                case "milestones": record.compileEvidence.milestones.Clear(); break;
            }
            File.WriteAllText(_path, JsonUtility.ToJson(record));
            var service = Create();
            AssertUnknown(service, reason);
            var view = new UPilotCompileTaskView(service.ReadCommittedObservation());
            Assert.That(view.HasOperation, Is.True);
            Assert.That(view.EvidenceNotice, Does.Contain(service.EvidenceUnavailableMessage));
            Assert.That(view.EvidenceNotice, Does.Not.Contain("任务结果待确认"));
        }

        [Test]
        public void UnreadableRecordShowsDiagnosticEvenWithoutTaskIdentity()
        {
            File.WriteAllText(_path, "not json");
            LogAssert.Expect(LogType.Error, new Regex("恢复编译错误失败"));
            var service = Create();
            AssertUnknown(service, "compile_evidence_read_failed");
            var view = new UPilotCompileTaskView(service.ReadCommittedObservation());
            Assert.That(view.HasOperation, Is.False);
            Assert.That(view.EvidenceNotice, Does.Contain("无法读取编译记录"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SameProcessRetainsTaskAndVerificationAcrossRestore(bool completed)
        {
            var original = Create();
            Signal(original, "OnCompilationStarted");
            Signal(original, "OnCompilationFinished");
            if (completed) Assert.That(original.CompleteVerification(), Is.True);
            var restored = Create();
            restored.ObserveStartup(false, false, false);
            Assert.That(restored.CompileOperationId, Is.EqualTo(original.CompileOperationId));
            Assert.That(restored.Phase, Is.EqualTo(original.Phase));
            Assert.That(restored.ErrorsVerified, Is.EqualTo(completed));
            Assert.That(restored.VerificationPending, Is.EqualTo(!completed));
            Assert.That(new UPilotCompileTaskView(restored.ReadCommittedObservation()).EvidenceNotice, Is.Empty);
            if (!completed) Assert.That(restored.CompleteVerification(), Is.True);
        }

        [Test]
        public void NewProcessCanObserveNewCompileAndIgnoresUnmatchedFinish()
        {
            var old = CreateVerifiedHistory();
            var current = Create(457, "new-producer");
            Signal(current, "OnCompilationStarted");
            var operation = current.CompileOperationId;
            Assert.That(operation, Is.Not.EqualTo(old.CompileOperationId));
            typeof(UPilotCompileService).GetMethod("OnCompilationFinished", Private).Invoke(current, new[] { new object() });
            Assert.That(current.Phase, Is.EqualTo("compiling"));
            Assert.That(current.CompileOperationId, Is.EqualTo(operation));
            Signal(current, "OnCompilationFinished");
            Assert.That(current.CompleteVerification(), Is.True);
            Assert.That(current.Phase, Is.EqualTo("completed"));
            Assert.That(current.ErrorsVerified, Is.True);
        }

        [Test]
        public async Task StartupObservationPreservesHistoricalCompileEvidence()
        {
            CreateVerifiedHistory();
            var before = ParseJson(File.ReadAllText(_path));
            var current = Create(457, "new-producer");
            current.ObserveStartup(false, false, false);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var persistence = current.PersistStartupObservationAsync();
            await AwaitBeforeDeadline(persistence, deadline);
            Assert.That(await persistence, Is.True);
            var after = ParseJson(File.ReadAllText(_path));
            foreach (var field in before.Elements().Where(field => field.Name.LocalName != "startupObservation"))
                Assert.That(XNode.DeepEquals(field, after.Element(field.Name)), Is.True, "Historical field changed: " + field.Name);
            AssertUnknown(current, "compile_not_observed");
            Assert.That(current.CompileOperationId, Is.Empty);
            var restored = Create(457, "new-producer");
            Assert.That(restored.CompileOperationId, Is.Empty);
            Assert.That(restored.ErrorsVerified, Is.False);
        }

        [TestCase("process")]
        [TestCase("created")]
        [TestCase("project")]
        [TestCase("producer")]
        public void ConfiguredOwnerRejectsIdentityReplacementWithoutChangingState(string changed)
        {
            var service = CreateVerifiedHistory();
            var before = JsonUtility.ToJson(service.BuildLastCompileErrorsPayload());
            var original = File.ReadAllBytes(_path);

            Assert.Throws<InvalidOperationException>(() => service.ConfigureEvidenceIdentity(
                changed == "project" ? Path.Combine(_directory, "other") : _directory,
                changed == "process" ? 124 : 123,
                changed == "created" ? 457 : 456,
                changed == "producer" ? "other-producer" : "producer"));

            Assert.That(JsonUtility.ToJson(service.BuildLastCompileErrorsPayload()), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        }













        private static async Task AwaitBeforeDeadline(Task task, DateTime deadline)
        {
            if (!task.IsCompleted)
            {
                var remaining = deadline - DateTime.UtcNow;
                Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero), "The original startup-persistence test deadline expired.");
                await Task.WhenAny(task, Task.Delay(remaining));
                Assert.That(task.IsCompleted, Is.True, "Startup persistence did not finish within the original deadline.");
            }
            try { await task; }
            catch (OperationCanceledException ex) { Assert.Fail("Unexpected cancellation during startup persistence: " + ex); }
        }

        private static XElement ParseJson(string json)
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            return XElement.Load(reader);
        }

        private void AssertPersistedStartup(CompileStartupObservationPayload observation, string reason)
        {
            Assert.That(observation, Is.Not.Null);
            Assert.That(observation.projectPath, Is.EqualTo(_directory));
            Assert.That(observation.processId, Is.EqualTo(123));
            Assert.That(observation.processCreatedAt, Is.EqualTo(456));
            Assert.That(observation.producerEpoch, Is.EqualTo("producer"));
            Assert.That(observation.evidenceUnavailableReason, Is.EqualTo(reason));
            Assert.That(observation.observedAt, Is.GreaterThan(0));
        }












    }
}
