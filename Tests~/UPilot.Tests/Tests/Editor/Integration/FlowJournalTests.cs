using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowJournalTests
    {
        [Test]
        public void NewRunUsesProjectLogLevelForExplicitAndLegacyOptions()
        {
            var global = Logger.MinLevel;
            var project = UPilotFlowProjectSettings.instance.LogLevel;
            var explicitLevel = UPilotFlowProjectSettingsUtility.ApplyOverrides(new FlowRunOptions { LogLevel = "Warning", EnableVerboseLog = true });
            Assert.That(explicitLevel.LogLevel, Is.EqualTo(project.ToString()));
            Assert.That(explicitLevel.EnableVerboseLog, Is.EqualTo(project == FlowDiagnosticLevel.Debug));
            Assert.That(UPilotFlowProjectSettingsUtility.ApplyOverrides(new FlowRunOptions { EnableVerboseLog = true }).LogLevel, Is.EqualTo(project.ToString()));
            Assert.That(Logger.MinLevel, Is.EqualTo(global));
        }

        private static readonly Type Journal = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowJournal", true);
        private static object Call(string name, params object[] args) => Journal.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, args);

        [Test]
        public async Task InvalidPublicPlanReportsEachRequestOnceBeforeStarting()
        {
            var marker = "invalidField" + Guid.NewGuid().ToString("N");
            var request = new FlowPlanRequest("{\"" + marker + "\":true}");
            int red = 0;
            void OnLog(string message, string stack, UnityEngine.LogType type)
            {
                if ((type == UnityEngine.LogType.Error || type == UnityEngine.LogType.Exception) && message.Contains(marker)) red++;
            }
            UnityEngine.Application.logMessageReceived += OnLog;
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Error, new System.Text.RegularExpressions.Regex(marker));
                    try { await FlowPlanClient.RunAsync(request); Assert.Fail("Expected validation rejection."); }
                    catch (InvalidOperationException rejection)
                    {
                        Assert.That(rejection.Message, Does.StartWith("FLOW_PLAN_VALIDATION_REJECTED"));
                        Assert.That(rejection.Message, Does.Contain(marker).And.Contain("\"started\":false"));
                    }
                    Assert.That(red, Is.EqualTo(i + 1));
                }
            }
            finally { UnityEngine.Application.logMessageReceived -= OnLog; }
        }

        [Test]
        public async Task ValidationWarningsKeepTheirSeverityInTheJournal()
        {
            var context = Journal.GetField("_context", BindingFlags.Static | BindingFlags.NonPublic);
            var active = Journal.GetField("_active", BindingFlags.Static | BindingFlags.NonPublic);
            var last = Journal.GetField("_lastOutputDirectory", BindingFlags.Static | BindingFlags.NonPublic);
            object saved = context.GetValue(null), savedActive = active.GetValue(null), savedLast = last.GetValue(null);
            string id = Guid.NewGuid().ToString("N");
            string directory = Path.Combine(Path.GetTempPath(), "flow-validation-warning-" + id);
            try
            {
                Call("Write", new FlowJournalEvent { operationId = id, eventType = "suite.started", level = "INFO",
                    outputDirectory = directory, minimumLevel = "Warning" });
                FlowExecutionService.JournalValidation(id, new FlowExecutionService.FlowValidationResult {
                    ok = true, diagnostics = new[] {
                        new FlowExecutionService.FlowValidationDiagnostic { severity = "warning", message = "warning-kept" },
                        new FlowExecutionService.FlowValidationDiagnostic { severity = "info", message = "detail-hidden" }
                    }
                }, null);
                await (Task)Call("DrainAsync");
                var lines = File.ReadAllLines(Path.Combine(directory, "flow.log"));
                Assert.That(lines.Length, Is.EqualTo(1));
                Assert.That(lines[0], Does.Contain("[WARNING] [validation.check]").And.Contain("warning-kept"));
            }
            finally
            {
                await (Task)Call("DrainAsync");
                context.SetValue(null, saved); active.SetValue(null, savedActive); last.SetValue(null, savedLast);
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestCase("Debug", 7)]
        [TestCase("Info", 6)]
        [TestCase("Warning", 5)]
        [TestCase("Error", 4)]
        [TestCase("Exception", 2)]
        public async Task DiagnosticLevelFiltersRunFileAndKeepsErrorAttribution(string level, int count)
        {
            var context = Journal.GetField("_context", BindingFlags.Static | BindingFlags.NonPublic);
            var active = Journal.GetField("_active", BindingFlags.Static | BindingFlags.NonPublic);
            var last = Journal.GetField("_lastOutputDirectory", BindingFlags.Static | BindingFlags.NonPublic);
            object savedContext = context.GetValue(null), savedActive = active.GetValue(null), savedLast = last.GetValue(null);
            string directory = Path.Combine(Path.GetTempPath(), "upilot-flow-level-" + Guid.NewGuid().ToString("N"));
            try
            {
                Call("Write", new FlowJournalEvent { outputDirectory = directory, minimumLevel = level,
                    eventType = "step.started", level = "DEBUG", operationId = "level-owner", instanceId = "filtered-step",
                    argumentsJson = level == "Debug" ? "{}" : "invalid JSON must never be parsed" });
                Assert.That(((FlowJournalEvent)active.GetValue(null)).instanceId, Is.EqualTo("filtered-step"));
                foreach (string severity in new[] { "INFO", "WARNING", "ERROR", "EXCEPTION" })
                    Call("Write", new FlowJournalEvent { outputDirectory = directory, minimumLevel = level,
                        eventType = "level.test", level = severity });
                Call("ObserveConsole", "ordinary failure", "ordinary stack", UnityEngine.LogType.Error, null, null);
                Call("ObserveConsole", "attributed failure", "original stack", UnityEngine.LogType.Exception, null, null);
                await (Task)Call("DrainAsync");
                string text = await Task.Run(() => File.ReadAllText(Path.Combine(directory, "flow.log")));
                Assert.That(text.Split('\n').Count(line => line.Length > 0), Is.EqualTo(count));
                Assert.That(text, Does.Contain("attributed failure").And.Contain("filtered-step").And.Contain("original stack"));
                Assert.That(text.Contains("ordinary failure"), Is.EqualTo(level != "Exception"));
                Assert.That(await Task.Run(() => Directory.GetFiles(directory).Select(Path.GetFileName).ToArray()), Is.EqualTo(new[] { "flow.log" }));
                string lockPath = (string)Journal.GetField("SharedLockPath", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                Assert.That(lockPath, Is.EqualTo(Path.Combine(UPilotProjectConfig.ProjectRoot, "Logs", "UPilot", "Flow", ".flow-journal.lock")));
                Assert.That(await Task.Run(() => File.Exists(lockPath)), Is.True);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected test cancellation: " + error); }
            finally
            {
                await (Task)Call("DrainAsync");
                context.SetValue(null, savedContext); active.SetValue(null, savedActive); last.SetValue(null, savedLast);
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); });
            }
        }

        [Test]
        public async Task CompletedRunReleasesFrozenContextEvenWhenTerminalLogIsFiltered()
        {
            var context = Journal.GetField("_context", BindingFlags.Static | BindingFlags.NonPublic);
            var active = Journal.GetField("_active", BindingFlags.Static | BindingFlags.NonPublic);
            var last = Journal.GetField("_lastOutputDirectory", BindingFlags.Static | BindingFlags.NonPublic);
            object savedContext = context.GetValue(null), savedActive = active.GetValue(null), savedLast = last.GetValue(null);
            string directory = Path.Combine(Path.GetTempPath(), "upilot-flow-context-" + Guid.NewGuid().ToString("N"));
            try
            {
                Call("Write", new FlowJournalEvent { outputDirectory = directory, minimumLevel = "Error",
                    eventType = "step.started", level = "DEBUG", operationId = "completed-owner" });
                Call("Write", new FlowJournalEvent { outputDirectory = directory, minimumLevel = "Error",
                    eventType = "suite.completed", level = "INFO", operationId = "completed-owner" });
                Assert.That(context.GetValue(null), Is.Null);
                Assert.That(active.GetValue(null), Is.Null);
                string operation = "after-completed-" + Guid.NewGuid().ToString("N");
                Call("Write", new FlowJournalEvent { eventType = "test.observation", level = "ERROR", operationId = operation });
                await (Task)Call("DrainAsync");
                Assert.That(await Task.Run(() => Directory.Exists(directory)), Is.False,
                    "An unrelated observation must not create or append the completed run file.");
                Assert.That((string)Journal.GetProperty("CurrentPath", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null),
                    Is.EqualTo(Path.Combine(directory, "flow.log")), "Display retains the last path without retaining a write context.");
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected test cancellation: " + error); }
            finally
            {
                await (Task)Call("DrainAsync");
                context.SetValue(null, savedContext); active.SetValue(null, savedActive); last.SetValue(null, savedLast);
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); });
            }
        }

        [Test]
        public void JournalRedactsNestedParametersAndPasswordTargets()
        {
            string value = (string)Call("RedactJson", "{\"inputsJson\":\"{\\\"password\\\":\\\"secret-one\\\",\\\"name\\\":\\\"tester\\\"}\",\"argumentsJson\":\"{\\\"target\\\":\\\"password-field\\\",\\\"text\\\":\\\"secret-two\\\"}\"}");
            Assert.That(value, Does.Not.Contain("secret-one").And.Not.Contain("secret-two").And.Contain("tester"));
        }

        [Test]
        public async Task JournalWritesStateSnapshotsAndOriginalIdentity()
        {
            string operation = "journal-test-" + Guid.NewGuid().ToString("N");
            string directory = Path.Combine(Path.GetTempPath(), operation);
            var last = Journal.GetField("_lastOutputDirectory", BindingFlags.Static | BindingFlags.NonPublic);
            object savedLast = last.GetValue(null);
            try
            {
                Call("Write", new FlowJournalEvent { operationId = operation, outputDirectory = directory,
                    minimumLevel = "Info", eventType = "test.observation", detail = "original identity" });
                await (Task)Call("DrainAsync");
                string text = await Task.Run(() => File.ReadAllText(Path.Combine(directory, "flow.log")));
                string line = Array.Find(text.Split('\n'), item => item.Contains(operation));
                Assert.That(line, Is.Not.Null);
                Assert.That(line, Does.Contain("fsmSequence=").And.Contain("uStatusObservedAt=").And.Contain("original identity"));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected test cancellation: " + error); }
            finally
            {
                await (Task)Call("DrainAsync"); last.SetValue(null, savedLast);
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); });
            }
        }
    }
}
