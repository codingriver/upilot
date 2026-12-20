// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    // EditMode runs synchronously; every case restores the shared SessionState before yielding.
    public sealed class UPilotBridgeHandshakeTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string LifetimeKey = "UPilot.ServiceLifetime";
        private const long ConnectionEpoch = 1;
        private string _savedLifetime;
        private string _logPath;
        private long _logStartOffset;
        private const int MaxTestLogBytes = 256 * 1024;
        private Logger.LogLevel _savedLevel;
        private bool _savedConsole;
        private StackTraceLogType _savedStack;
        private UPilotBridge _bridge;
        private UPilotMcpServerManager _manager;
        private BridgeLifecycleFixture _lifecycle;
        private ConcurrentQueue<Action> _queue;
        private int _resetCount;
        private int _dispatchCount;
        private readonly List<string> _blocked = new();
        private readonly List<string> _retirementDrops = new();

        private static void Set(object target, string name, object value) =>
            target.GetType().GetField(name, Private).SetValue(target, value);
        private static T Get<T>(object target, string name) =>
            (T)target.GetType().GetField(name, Private).GetValue(target);

        [SetUp]
        public void SetUp()
        {
            _savedLifetime = UPilotServiceLifetime.Id;
            _savedLevel = Logger.MinLevel;
            _savedConsole = Logger.LogToUnityConsole;
            _logPath = new UPilotDailyLogFile(UPilotOutputPaths.Resolve(UPilotOutputPaths.UnityLog, UPilotProjectConfig.ProjectRoot)).PathFor(DateTime.Now.Date);
            _logStartOffset = File.Exists(_logPath) ? new FileInfo(_logPath).Length : 0;
            _savedStack = Application.GetStackTraceLogType(LogType.Log);
            Logger.MinLevel = Logger.LogLevel.Error;
            Logger.LogToUnityConsole = false;
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            _bridge = (UPilotBridge)FormatterServices.GetUninitializedObject(typeof(UPilotBridge));
            Set(_bridge, "_helloConnectionEpoch", ConnectionEpoch);
            _lifecycle = new BridgeLifecycleFixture(_bridge, "owned-session", ConnectionEpoch, "owned-instance", authenticated: false);
            _manager = _lifecycle.Manager;
            Set(_manager, "_serverLifetime", "old-lifetime");
            _manager.ServiceLifetimeChanged += _ => ++_resetCount;
            _queue = new ConcurrentQueue<Action>();
            Set(_bridge, "_controlQueue", _queue);
            Set(_bridge, "_lifecycleManager", _manager);
            Set(_bridge, "_sessionId", "owned-session");
            Set(_bridge, "_readyHelloId", "owned-hello");
            Set(_bridge, "_started", true);
            Set(_bridge, "_isAuthenticated", false);
            Set(_bridge, "_admissionClosed", true);
            Set(_bridge, "_mainThreadQueue", new ConcurrentQueue<Action>());
            var compile = new UPilotCompileService(
                Path.Combine(Path.GetTempPath(), "UPilotCompileFixture-" + Guid.NewGuid().ToString("N") + ".json"),
                Path.GetTempPath(), 123, 456, "isolated-producer");
            Set(_bridge, "_compileService", compile);
            Set(_bridge, "_businessHost", new UPilotBridgeBusinessHost(_bridge, compile, false));
            _resetCount = 0;
            _dispatchCount = 0;
            var router = new UPilotCommandRouter();
            foreach (var command in new[] { "compile.errors.get", "resource.editorState", "test.status", "test.results",
                "compile.request", "test.run", "service.restart" })
                router.Register(command, (id, json, token) => { ++_dispatchCount; return Task.CompletedTask; });
            Set(_bridge, "_router", router);
            _blocked.Clear();
            _retirementDrops.Clear();
            _bridge.HelloAppliedOverride = () => { };
            Application.logMessageReceived += Capture;
        }

        [TearDown]
        public void TearDown()
        {
            Application.logMessageReceived -= Capture;
            _lifecycle?.Dispose();
            Logger.CloseDiagnostics("hello|owned-session");
            SessionState.SetString(LifetimeKey, _savedLifetime);
            typeof(UPilotServiceLifetime).GetField("_id", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, _savedLifetime);
            Logger.MinLevel = _savedLevel;
            Logger.LogToUnityConsole = _savedConsole;
            Application.SetStackTraceLogType(LogType.Log, _savedStack);
        }

        private void Capture(string message, string stack, LogType type)
        {
            if (type == LogType.Log && message.Contains("event=service_reset_blocked")) _blocked.Add(message);
            if (type == LogType.Log && message.Contains("event=connection_cycle_retirement_dropped")) _retirementDrops.Add(message);
        }















        private void Receive(string lifetime = "new-lifetime", CancellationToken token = default, string invalidAck = null,
            string rejectionCode = null, string rejectionReason = null)
        {
            var ack = new HelloAckMessage
            {
                id = "owned-hello", type = "result", name = "session.hello", sessionId = "owned-session",
                payload = new HelloAckPayload { accepted = true, identityContractVersion = 1, bridgeReadyContractVersion = UPilotBridge.BridgeReadyContractVersion,
                    verificationLevel = "windows-pid-creation-executable-role-project", serverLifecycleId = lifetime,
                    server_instance_id = "owned-instance", server_pid = _lifecycle.ServerProcessId,
                    configured_project_path = UPilotProjectConfig.ProjectRoot,
                    server_version = UPilotServerRuntimeService.BridgeRuntimeVersion }
            };
            if (invalidAck == "missing_payload") ack.payload = null;
            else if (invalidAck == "rejected")
            {
                ack.payload.accepted = false;
                ack.payload.rejectionCode = rejectionCode;
                ack.payload.rejectionReason = rejectionReason;
            }
            else if (invalidAck == "identity_contract") ack.payload.identityContractVersion = 2;
            else if (invalidAck == "ready_contract") ack.payload.bridgeReadyContractVersion = UPilotBridge.BridgeReadyContractVersion + 1;
            else if (invalidAck == "verification_missing") ack.payload.verificationLevel = "";
            else if (invalidAck == "os_identity_missing")
            {
                ack.payload.server_pid = 0;
                ack.payload.server_instance_id = "";
                ack.payload.server_entry_path = "";
            }
            else if (invalidAck == "project_missing") ack.payload.configured_project_path = "";
            else if (invalidAck == "project_other") ack.payload.configured_project_path = Path.Combine(UPilotProjectConfig.ProjectRoot, "other-project");
            else if (invalidAck == "version_missing") ack.payload.server_version = "";
            else if (invalidAck == "version_unknown") ack.payload.server_version = " unknown ";
            else if (invalidAck == "version_different") ack.payload.server_version += "-different";
            var json = JsonUtility.ToJson(ack);
            var task = (Task)typeof(UPilotBridge).GetMethod("HandleMessageJsonAsync", Private).Invoke(
                _bridge, new object[] { json, JsonUtility.FromJson<BridgeEnvelope>(json), token });
            Assert.That(task.IsCompleted, Is.True, "Hello receipt must not wait for the Editor pump.");
            task.GetAwaiter().GetResult();
        }

        private void Pump()
        {
            while (_queue.TryDequeue(out var action)) action();
        }

        private void ReceiveCommand(string name, CancellationToken token = default, string runGuid = "owned-run")
        {
            var envelope = new BridgeEnvelope { id = Guid.NewGuid().ToString("N"), type = "command",
                name = name, sessionId = "owned-session" };
            var json = JsonUtility.ToJson(envelope);
            if (name == "test.results" && runGuid != null)
            {
                var payload = JsonUtility.ToJson(new TestResultsMessage { payload = new TestResultsPayload { runGuid = runGuid } });
                json = json.Substring(0, json.Length - 1) + "," + payload.Substring(1);
            }
            var task = (Task)typeof(UPilotBridge).GetMethod("HandleMessageJsonAsync", Private).Invoke(
                _bridge, new object[] { json, envelope, token });
            Assert.That(task.IsCompleted, Is.True, "Pre-auth classification must not wait for the Editor pump.");
            task.GetAwaiter().GetResult();
        }

        private bool IsReadWaiting(CancellationToken token = default, ClientWebSocket socket = null,
            long epoch = ConnectionEpoch, string sessionId = "owned-session") =>
            (bool)typeof(UPilotBridge).GetMethod("IsInfrastructureReadWaitingForHello", Private).Invoke(
                _bridge, new object[] { "", new BridgeEnvelope { name = "compile.errors.get", sessionId = sessionId },
                    token, socket, epoch });

        private static void ExpectLifecycle(params string[] events)
        {
            foreach (var eventName in events)
                LogAssert.Expect(LogType.Log, new Regex(@"^\[UPilot\]\[Lifecycle\][^\r\n]* event=" +
                    Regex.Escape(eventName) + @"\n"));
        }





















        private string ReadTestLogWindow()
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

        private void AssertDiscardedOnce()
        {
            Assert.That(_resetCount, Is.Zero);
            Assert.That(Get<string>(_manager, "_serverLifetime"), Is.EqualTo("old-lifetime"));
            Assert.That(Get<bool>(_bridge, "_isAuthenticated"), Is.False);
            Assert.That(Get<bool>(_bridge, "_admissionClosed"), Is.True);
            Assert.That(Get<object>(_bridge, "_pendingAuthenticationHello"), Is.Null);
            Assert.That(_blocked.Count, Is.EqualTo(1));
            Assert.That(_blocked[0], Does.Contain("requestStack:\n").And.Contain("executionStack:\n"));
            var contents = ReadTestLogWindow();
            Assert.That(contents, Does.Contain(_blocked[0]));
            var eventId = _blocked[0].Split(new[] { "eventId=" }, StringSplitOptions.None)[1].Substring(0, 32);
            Assert.That(contents.Split(new[] { eventId }, StringSplitOptions.None).Length - 1, Is.EqualTo(1));
        }











        [TestCase(false)]
        [TestCase(true)]
        public void EmptyServerLifetimeFailsAuthenticationWithoutAdvancingLocalLifetime(bool includeInfo)
        {
            if (includeInfo)
            {
                Logger.MinLevel = Logger.LogLevel.Info;
                Logger.LogToUnityConsole = true;
                ExpectLifecycle("hello_received", "hello_enqueued");
            }
            LogAssert.Expect(LogType.Error, new Regex("hello_apply_failed"));
            Receive(""); Pump();
            Assert.That(ReadTestLogWindow().Contains(" event=hello_received\n"), Is.EqualTo(includeInfo));
            Assert.That(Get<bool>(_bridge, "_isAuthenticated"), Is.False);
            Assert.That(Get<bool>(_bridge, "_admissionClosed"), Is.True);
            Assert.That(Get<string>(_bridge, "_authenticationErrorCode"), Is.EqualTo("hello_apply_failed"));
            Assert.That(UPilotServiceLifetime.Id, Is.EqualTo(_savedLifetime));
            Assert.That(_resetCount, Is.Zero);
        }














    }
}
