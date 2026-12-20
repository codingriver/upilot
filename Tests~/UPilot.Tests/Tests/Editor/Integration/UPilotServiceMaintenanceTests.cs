using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotServiceMaintenanceTests
    {
        private string _root, _path, _logPath;
        private long _logStartOffset;
        private const int MaxTestLogBytes = 256 * 1024;
        private long _now;
        private ServiceMaintenanceJournal _journal;
        private UPilotTemporaryUserSettings _userScope;

        [SetUp]
        public void SetUp()
        {
            _userScope = new UPilotTemporaryUserSettings();
            _root = Path.Combine(Path.GetTempPath(), "upilot-maintenance-" + Guid.NewGuid().ToString("N"));
            _path = Path.Combine(_root, "record.json");
            _logPath = new UPilotDailyLogFile(UPilotOutputPaths.Resolve(UPilotOutputPaths.UnityLog, UPilotProjectConfig.ProjectRoot)).PathFor(DateTime.Now.Date);
            _logStartOffset = File.Exists(_logPath) ? new FileInfo(_logPath).Length : 0;
            _now = 1000000;
            _journal = new ServiceMaintenanceJournal(_path, () => _now);
        }



        [TearDown]
        public void TearDown()
        {
            Logger.CloseDiagnostics("maintenance-journal|" + _path);
            if (_journal.Current != null) Logger.CloseDiagnostics(ServiceMaintenanceJournal.MaintenanceScope(_journal.Current));
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            else if (File.Exists(_root)) File.Delete(_root);
            _userScope.Dispose();
        }

        private void ExpectJournalFailure(string operation) =>
            LogAssert.Expect(LogType.Error, new Regex("维护记录" + operation + "失败 path=" + Regex.Escape(_path)));

        private static void ExpectTimeout(ServiceMaintenanceRecord record) =>
            LogAssert.Expect(LogType.Error, new Regex("维护失败 maintenanceId=" + Regex.Escape(record.maintenanceId) + "[\\s\\S]*SERVICE_RESTART_TIMEOUT"));

        private string ReadGeneralLog()
        {
            Assert.That(Logger.LogFilePath, Is.EqualTo(_logPath), "The log path changed after this test captured its starting offset.");
            using var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length - _logStartOffset;
            Assert.That(length, Is.InRange(0L, (long)MaxTestLogBytes),
                "The captured test log window was truncated or exceeded its fixed 256 KiB read budget.");
            stream.Seek(_logStartOffset, SeekOrigin.Begin);
            var bytes = new byte[(int)length];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = stream.Read(bytes, count, bytes.Length - count);
                Assert.That(read, Is.GreaterThan(0), "The captured log window changed while it was being read.");
                count += read;
            }
            return Encoding.UTF8.GetString(bytes);
        }

        private UPilotMcpServerManager CreateManagerProjection(ServiceMaintenanceRecord record, out ServiceLifecycleMachine machine)
        {
            machine = new ServiceLifecycleMachine(() => _now, "maintenance-deadline-fixture",
                record.projectPath, 120000, "maintenance-fixture", deferNotifications: true);
            Assert.That(machine.Restore(null).Accepted, Is.True);
            var accepted = machine.Admit(new LifecycleRequest { RequestId = record.maintenanceId,
                Scope = record.projectPath, Kind = LifecycleOperationKind.Restart, Origin = LifecycleOrigin.Agent,
                TimeoutMs = record.deadlineAtUtcMs - _now, HardRestart = true });
            Assert.That(accepted.Accepted, Is.True);
            record.serverRestartId = accepted.OperationId;
            var manager = (UPilotMcpServerManager)FormatterServices.GetUninitializedObject(typeof(UPilotMcpServerManager));
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            void SetProjectionField(string name, object value) =>
                typeof(UPilotMcpServerManager).GetField(name, fields).SetValue(manager, value);
            SetProjectionField("_machine", machine);
            SetProjectionField("_operationUtc", new ConcurrentDictionary<string, long>());
            SetProjectionField("_completedOperations", new ConcurrentDictionary<string, ServiceOperationSnapshot>());
            SetProjectionField("_clockMono", record.acceptedAtUtcMs);
            SetProjectionField("_clockUtc", record.acceptedAtUtcMs);
            return manager;
        }

        private static void ApplyManagerProjection(ServiceMaintenanceRecord record, UPilotMcpServerManager manager) =>
            ApplyOperationProjection(record, manager.CurrentServiceOperation);

        private static void ApplyOperationProjection(ServiceMaintenanceRecord record, ServiceOperationSnapshot operation)
        {
            var apply = typeof(UPilotServiceMaintenance).GetMethod("ApplyOperation", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(apply, Is.Not.Null);
            apply.Invoke(null, new object[] { record, operation });
        }

        private ServiceMaintenanceRecord RunningRecordWithExecutionFacts()
        {
            var record = _journal.Accept(Request(), 120, 456, null);
            record.status = "running";
            record.serverRestartId = "maintenance-facts-" + Guid.NewGuid().ToString("N");
            record.phase = "synchronizing";
            record.newServerProcessId = 42;
            record.newBridgeSessionId = "retained-original-session";
            record.stopAttempted = record.startAttempted = record.queueReset = true;
            return record;
        }

        private static ServiceOperationSnapshot CompleteOperationFacts(ServiceMaintenanceRecord record) => new ServiceOperationSnapshot {
            id = record.serverRestartId, kind = "restart", projectPath = record.projectPath,
            status = "running", phase = "authenticating", startedAt = record.acceptedAtUtcMs,
            deadline = record.deadlineAtUtcMs, hasExecutionFacts = true, serverProcessId = 84,
            serverInstanceId = "observed-server-instance", bridgeSessionId = "observed-bootstrap-session",
            bootstrapVerified = true, stopDispatched = false, launchDispatched = false, activityInvalidated = false,
        };

        private static void AssertRetainedExecutionFacts(ServiceMaintenanceRecord record)
        {
            Assert.That(record.phase, Is.EqualTo("synchronizing"));
            Assert.That(record.newServerProcessId, Is.EqualTo(42));
            Assert.That(record.newBridgeSessionId, Is.EqualTo("retained-original-session"));
            Assert.That(record.stopAttempted && record.startAttempted && record.queueReset, Is.True);
        }

        // These synchronous tests swap only the in-memory journal, and restore every field in finally.
        // They never dispatch service maintenance or touch the project's maintenance journal.
        private void WithIsolatedRecovery(Action<Type, BindingFlags> test)
        {
            Assert.That(UPilotServiceMaintenance.IsActive, Is.False, "Do not isolate an active maintenance request.");
            var type = typeof(UPilotServiceMaintenance);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var names = new[] { "_journal", "_recoveryChecked", "_storageError", "_recoveryCheckedAt", "_shuttingDown" };
            var previous = new object[names.Length];
            for (var i = 0; i < names.Length; i++) previous[i] = type.GetField(names[i], flags).GetValue(null);
            try
            {
                type.GetField("_journal", flags).SetValue(null, _journal);
                type.GetField("_recoveryChecked", flags).SetValue(null, false);
                type.GetField("_storageError", flags).SetValue(null, "");
                type.GetField("_shuttingDown", flags).SetValue(null, false);
                type.GetMethod("RefreshUpdateSubscription", flags).Invoke(null, null);
                test(type, flags);
            }
            finally
            {
                for (var i = 0; i < names.Length; i++) type.GetField(names[i], flags).SetValue(null, previous[i]);
                type.GetMethod("RefreshUpdateSubscription", flags).Invoke(null, null);
            }
        }

        private static int MaintenanceUpdates => EditorApplication.update?.GetInvocationList().Count(callback =>
            callback.Method.DeclaringType == typeof(UPilotServiceMaintenance) && callback.Method.Name == "Update") ?? 0;















        private ServiceRestartRequest Request(string target = "server") => new()
        {
            maintenanceId = Guid.NewGuid().ToString("D"), target = target, reason = "test fixture",
            expectedProjectPath = _root, expectedServerProcessId = 123, expectedBridgeSessionId = "old",
            expectedMaintenanceId = "",
        };











        [Test]
        public void ProjectIdentityRequiresTheFullPath()
        {
            Assert.That(ServiceMaintenanceJournal.SamePath(_root, Path.Combine(_root, ".")), Is.True);
            Assert.That(ServiceMaintenanceJournal.SamePath(_root, Path.Combine(_root, "other", Path.GetFileName(_root))), Is.False);
        }

        [Test]
        public void SoftRestartKeepsOriginalDeadlineAndCannotBeReusedAsHard()
        {
            var request = Request();
            request.restartMode = "soft";
            request.deadlineAtUtcMs = _now + 8500;
            request.reservationGeneration = "generation";
            var record = _journal.Accept(request, 120, 456, null);
            Assert.That(record.restartMode, Is.EqualTo("soft"));
            Assert.That(record.deadlineAtUtcMs, Is.EqualTo(request.deadlineAtUtcMs));
            Assert.That(_journal.FindDuplicate(request), Is.SameAs(record));
            request.restartMode = "hard";
            var mismatch = Assert.Throws<ServiceMaintenanceException>(() => _journal.FindDuplicate(request));
            Assert.That(mismatch.Code, Is.EqualTo("SERVICE_RESTART_REQUEST_CONFLICT"));
        }













































    }
}
