using System;
using System.IO;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuneForgeMaintenanceIdentityTests
    {
        private static string Root => Path.Combine(Path.GetTempPath(), "upilot-maintenance-identity-fixture");
        private static string Python => Path.Combine(Root, "python.exe");
        private static string Entry => Path.Combine(Root, "run_upilot_mcp.py");
        private static UPilotMcpServerManager.ServerStopScope Scope() =>
            new(Root, Entry, "", 18011, 18765);

        [Test]
        public void UnavailableMaintenanceEvidencePreservesEveryFailureWithoutMatching()
        {
            foreach (UPilotMcpServerManager.ProcessCommandLineOutcome outcome in
                Enum.GetValues(typeof(UPilotMcpServerManager.ProcessCommandLineOutcome)))
            {
                if (outcome == UPilotMcpServerManager.ProcessCommandLineOutcome.Succeeded) continue;
                var original = new TimeoutException("controlled-query-failure");
                var result = new UPilotMcpServerManager.ProcessCommandLineReadResult {
                    Outcome = outcome, ProcessId = 42, Stage = "process_exit", ElapsedMs = 999,
                    DeadlineUtcMs = 5000, RemainingBudgetMs = 1000, Exception = original,
                    CommandLine = "private-query-output",
                };
                var error = Assert.Throws<ServiceMaintenanceException>(() =>
                    UPilotMcpServerManager.MatchesMaintenanceCommandLine(Scope(), Python, result));
                Assert.That(error.Code, Is.EqualTo("SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED"));
                Assert.That(error.Message, Does.Contain("outcome=" + outcome)
                    .And.Contain("elapsedMs=999").And.Contain("deadlineUtcMs=5000"));
                Assert.That(error.Message, Does.Not.Contain("身份已经变化").And.Not.Contain("private-query-output"));
                Assert.That(error.InnerException, Is.SameAs(original));
                Assert.That(result.DeadlineUtcMs, Is.EqualTo(5000));
            }
        }

        [Test]
        public void MissingMaintenanceEvidenceCannotBeTreatedAsMismatchOrSuccess()
        {
            var error = Assert.Throws<ServiceMaintenanceException>(() =>
                UPilotMcpServerManager.MatchesMaintenanceCommandLine(Scope(), Python, null));
            Assert.That(error.Code, Is.EqualTo("SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED"));
        }

        [Test]
        public void MaintenanceQueryAndHelperCleanupErrorsBothSurvive()
        {
            var query = new TimeoutException("controlled-query");
            var cleanup = new IOException("controlled-cleanup");
            var result = new UPilotMcpServerManager.ProcessCommandLineReadResult {
                Outcome = UPilotMcpServerManager.ProcessCommandLineOutcome.HelperTimedOut,
                Exception = query, CleanupException = cleanup,
            };
            var error = Assert.Throws<ServiceMaintenanceException>(() =>
                UPilotMcpServerManager.MatchesMaintenanceCommandLine(Scope(), Python, result));
            Assert.That(error.Code, Is.EqualTo("SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED"));
            Assert.That(error.InnerException, Is.TypeOf<AggregateException>());
            Assert.That(((AggregateException)error.InnerException).InnerExceptions, Is.EqualTo(new Exception[] { query, cleanup }));
        }

        [TestCase("matching")]
        [TestCase("entry")]
        [TestCase("http")]
        [TestCase("ws")]
        [TestCase("interpreter")]
        [TestCase("malformed")]
        public void AvailableMaintenanceEvidenceRequiresExactFrozenEntryAndPorts(string scenario)
        {
            string entry = scenario == "entry" ? Path.Combine(Root, "other.py") : Entry;
            string executable = scenario == "interpreter" ? Path.Combine(Root, "unrelated.exe") : Python;
            var result = new UPilotMcpServerManager.ProcessCommandLineReadResult {
                Outcome = UPilotMcpServerManager.ProcessCommandLineOutcome.Succeeded,
                CommandLine = scenario == "malformed" ? "(读取命令行失败)"
                    : $"\"{Python}\" \"{entry}\" --http-port {(scenario == "http" ? 18012 : 18011)} --port {(scenario == "ws" ? 18766 : 18765)}",
            };
            Assert.That(UPilotMcpServerManager.MatchesMaintenanceCommandLine(Scope(), executable, result),
                Is.EqualTo(scenario == "matching"));
        }
    }
}
