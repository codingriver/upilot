// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotUiTraceTests
    {
        private const string ProbeProperty = "UPilotUiTraceProbe.Value";
        private UPilotMonoHookController _controller;
        private GameObject _root;
        private string _settings;
        private double _now;
        private Func<double> _clock;
        private Func<MethodInfo, MethodInfo, MethodInfo, string, IUPilotMonoHookHandle> _installer;
        private readonly List<string> _diagnostics = new List<string>();

        [SetUp]
        public void SetUp()
        {
            var settings = UPilotTracerSettings.instance;
            settings.EnsureDefaults();
            _settings = EditorJsonUtility.ToJson(settings);
            settings.masterEnabled = true;
            settings.maxEventsPerSecond = int.MaxValue;
            settings.enableIngressBudget = settings.enablePerObjectRateLimit = false;
            settings.suppressDuplicateEvents = true;
            settings.suppressUnchangedValues = true;
            settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.AllEnabledPoints;
            _clock = UPilotMonoHookController.UiClock;
            _installer = UPilotMonoHookController.UiInstall;
            _now = _clock();
            UPilotMonoHookController.UiClock = () => _now;
            if (!UPilotUiTraceCatalog.Describe().Any(c => c.propertyName == ProbeProperty))
            {
                UPilotUiTraceCatalog.Add<UPilotUiTraceProbe>("Value", o => o.Value);
                UPilotUiTraceCatalog.Add<UPilotUiTraceProbe>("OtherValue", o => o.OtherValue);
                UPilotUiTraceCatalog.Add<UPilotUiTraceProbe>("ThirdValue", o => o.ThirdValue);
            }
            _root = new GameObject("UiTraceTest", typeof(RectTransform), typeof(CanvasGroup), typeof(UPilotUiTraceProbe));
            _controller = new UPilotMonoHookController();
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                foreach (var id in _diagnostics) _controller.StopUiDiagnostic(id);
                _diagnostics.Clear();
                if (_root != null) UnityEngine.Object.DestroyImmediate(_root);
            }
            finally
            {
                UPilotMonoHookController.UiClock = _clock;
                UPilotMonoHookController.UiInstall = _installer;
                EditorJsonUtility.FromJsonOverwrite(_settings, UPilotTracerSettings.instance);
                UPilotTraceRuntime.RefreshSettingsSnapshot();
            }
        }

        private UPilotUiTraceRequest Request(string property = "CanvasGroup.alpha") => new UPilotUiTraceRequest
        {
            requestId = Guid.NewGuid().ToString("N"), targetInstanceIds = new[] { UPilotEntityIds.ToWireId(_root) },
            propertyNames = new[] { property }, captureCalls = false, sampleDeltas = true
        };
        private UPilotUiTraceSnapshot Start(UPilotUiTraceRequest request)
        {
            var value = _controller.StartUiDiagnostic(request);
            _diagnostics.Add(value.diagnosticSessionId); return value;
        }
        private List<UPilotMonoHookEvent> Events(string id) => _controller.ExportUiDiagnostic(id).events;

        [Test]
        public void McpMissingOptionalFieldsUseDocumentedDefaults()
        {
            var request = UPilotMonoHookTracingMcpService.ParseUiRequest("{\"payload\":{\"requestId\":\"defaults\"}}");
            Assert.That(request.captureCalls && request.includeUnknown, Is.True);
            Assert.That(request.sampleDeltas, Is.False);
            Assert.That(request.durationSeconds, Is.EqualTo(30));
            Assert.That(request.cleanupSeconds, Is.EqualTo(10));
            Assert.That(request.stackTraceMaxFrames, Is.EqualTo(16));
            Assert.That(request.stackTraceSampleEveryN, Is.EqualTo(1));
        }

        [Test]
        public void DomainCapacityRejectsNewCaptureBeforeInstallationAndPreservesAcceptedRequests()
        {
            int originalCapacity = UPilotMonoHookController.UiDiagnosticCapacity;
            int installCalls = 0;
            try
            {
                UPilotMonoHookController.UiDiagnosticCapacity = _controller.GetUiDiagnostics().Length + 2;
                var liveRequest = Request(); var live = Start(liveRequest);
                var terminalRequest = Request(); var terminal = Start(terminalRequest);
                _controller.StopUiDiagnostic(terminal.diagnosticSessionId);
                UPilotMonoHookController.UiInstall = (a, b, c, d) => { installCalls++; throw new InvalidOperationException("must_not_install"); };
                var rejected = Request(ProbeProperty); rejected.captureCalls = true;
                var error = Assert.Throws<InvalidOperationException>(() => _controller.StartUiDiagnostic(rejected));
                Assert.That(error.Message, Does.Contain("UI_TRACE_DOMAIN_CAPACITY"));
                Assert.That(installCalls, Is.Zero);
                Assert.That(_controller.GetUiDiagnostics().Length, Is.EqualTo(UPilotMonoHookController.UiDiagnosticCapacity));
                Assert.That(_controller.StartUiDiagnostic(liveRequest).diagnosticSessionId, Is.EqualTo(live.diagnosticSessionId));
                Assert.That(_controller.StartUiDiagnostic(terminalRequest).state, Is.EqualTo("stopped"));
                Assert.That(_controller.GetUiDiagnostic(live.diagnosticSessionId).captureDeadline, Is.EqualTo(live.captureDeadline));
                _root.GetComponent<CanvasGroup>().alpha = .35f; _now += .11; UPilotMonoHookController.PumpUiDiagnostics();
                Assert.That(Events(live.diagnosticSessionId).Count, Is.EqualTo(1), "Capacity must not invalidate an already accepted observer.");
                Assert.That(_controller.StopUiDiagnostic(live.diagnosticSessionId).retainedHandleCount, Is.Zero);
            }
            finally { UPilotMonoHookController.UiDiagnosticCapacity = originalCapacity; }
        }

        [Test]
        public void RequestIsFrozenIdempotentAndConflictDoesNotRestartBudget()
        {
            var request = Request();
            var first = Start(request);
            _now += 5;
            var second = _controller.StartUiDiagnostic(request);
            Assert.That(second.diagnosticSessionId, Is.EqualTo(first.diagnosticSessionId));
            Assert.That(second.captureDeadline, Is.EqualTo(first.captureDeadline));
            request.durationSeconds = 40;
            Assert.Throws<InvalidOperationException>(() => _controller.StartUiDiagnostic(request));
            Assert.That(_controller.GetUiDiagnostic(first.diagnosticSessionId).effectiveRequest.durationSeconds, Is.EqualTo(30));
            var stopped = _controller.StopUiDiagnostic(first.diagnosticSessionId);
            _now += 5;
            Assert.That(_controller.StopUiDiagnostic(first.diagnosticSessionId).cleanupDeadline, Is.EqualTo(stopped.cleanupDeadline));
        }

        [Test]
        public void SampledDeltaHasNoStackAndDoesNotChangeGlobalSettings()
        {
            string before = EditorJsonUtility.ToJson(UPilotTracerSettings.instance);
            var first = Start(Request());
            _root.GetComponent<CanvasGroup>().alpha = .25f;
            _now += .11;
            UPilotMonoHookController.PumpUiDiagnostics();
            var e = Events(first.diagnosticSessionId).Single();
            Assert.That(e.observationSource, Is.EqualTo("sampled_delta"));
            Assert.That(e.stackTrace, Is.Null.Or.Empty);
            Assert.That(e.valueChangedKnown && e.valueChanged, Is.True);
            Assert.That(e.sampleIntervalMs, Is.EqualTo(110).Within(.01));
            Assert.That(e.requestedValue, Is.Null.Or.Empty);
            Assert.That(EditorJsonUtility.ToJson(UPilotTracerSettings.instance), Is.EqualTo(before));
        }

        [Test]
        public void SubtreeIsFrozenAndDestroyedTargetKeepsItsOriginalIdentity()
        {
            var request = Request(); request.scope = "subtree";
            var first = Start(request);
            var child = new GameObject("LaterChild", typeof(CanvasGroup)); child.transform.SetParent(_root.transform);
            child.GetComponent<CanvasGroup>().alpha = .2f;
            ulong original = UPilotEntityIds.ToWireId(_root.GetComponent<CanvasGroup>());
            UnityEngine.Object.DestroyImmediate(_root.GetComponent<CanvasGroup>());
            _now += .11; UPilotMonoHookController.PumpUiDiagnostics();
            var e = Events(first.diagnosticSessionId).Single();
            Assert.That(e.instanceId, Is.EqualTo(original));
            Assert.That(e.afterKnown, Is.False);
            Assert.That(_controller.GetUiDiagnostic(first.diagnosticSessionId).targetCount, Is.EqualTo(1));
        }

        [Test]
        public void MoreThan128ExpandedObjectsRejectsWithoutPartialSession()
        {
            for (int i = 0; i < 128; i++) new GameObject("Child" + i).transform.SetParent(_root.transform);
            var request = Request(); request.scope = "subtree";
            int before = _controller.GetUiDiagnostics().Length;
            Assert.Throws<ArgumentException>(() => _controller.StartUiDiagnostic(request));
            Assert.That(_controller.GetUiDiagnostics().Length, Is.EqualTo(before));
        }

        [Test]
        public void OriginalDeadlineStopsSamplingAndMasterDisableRevokesAdmission()
        {
            var first = Start(Request());
            _now += 31; UPilotMonoHookController.PumpUiDiagnostics();
            Assert.That(_controller.GetUiDiagnostic(first.diagnosticSessionId).state, Is.EqualTo("stopped"));
            var second = Start(Request());
            UPilotTracerSettings.instance.masterEnabled = false;
            _root.GetComponent<CanvasGroup>().alpha = .4f;
            _now += .11; UPilotMonoHookController.PumpUiDiagnostics();
            Assert.That(Events(second.diagnosticSessionId), Is.Empty);
            Assert.That(_controller.GetUiDiagnostic(second.diagnosticSessionId).reason, Is.EqualTo("tracer_disabled"));
        }

        [Test]
        public void SameLifetimeDoesNotStopButNewLifetimeTerminatesOriginal()
        {
            var first = Start(Request());
            UPilotMonoHookController.UiServiceLifetimeChanged("life-a", "life-a");
            Assert.That(_controller.GetUiDiagnostic(first.diagnosticSessionId).state, Is.EqualTo("capturing"));
            UPilotMonoHookController.UiServiceLifetimeChanged("life-a", "life-b");
            Assert.That(_controller.GetUiDiagnostic(first.diagnosticSessionId).reason, Is.EqualTo("service_lifetime_changed"));
        }

        [Test]
        public void ManagedCallsPreserveSameValueCallCountExceptionAndOriginalAfterStop()
        {
            var request = Request(ProbeProperty); request.captureCalls = true; request.sampleDeltas = false;
            request.captureStackTrace = true;
            var first = Start(request);
            Assert.That(first.coverage.Single().callState, Is.EqualTo("installed"), first.coverage.Single().reason);
            var probe = _root.GetComponent<UPilotUiTraceProbe>();
            probe.Value = 7; probe.Value = 7;
            var expected = new InvalidOperationException("original-ui-test-exception"); probe.Failure = expected;
            var actual = Assert.Throws<InvalidOperationException>(() => probe.Value = 9);
            Assert.That(actual, Is.SameAs(expected));
            Assert.That(probe.Calls, Is.EqualTo(3));
            var events = Events(first.diagnosticSessionId);
            Assert.That(events.Count, Is.EqualTo(3));
            Assert.That(events[1].valueChangedKnown, Is.True);
            Assert.That(events[1].valueChanged, Is.False);
            Assert.That(events[1].requestedValue, Is.EqualTo("7"));
            Assert.That(events[0].stackTrace, Is.Not.Empty);
            Assert.That(events[2].exceptionType, Does.Contain("InvalidOperationException"));
            _controller.StopUiDiagnostic(first.diagnosticSessionId);
            probe.Failure = null; probe.Value = 11;
            Assert.That(probe.Value, Is.EqualTo(11)); Assert.That(probe.Calls, Is.EqualTo(4));
            Assert.That(Events(first.diagnosticSessionId).Count, Is.EqualTo(3));
        }

        [Test]
        public void CompetingDiagnosticDoesNotStealPhysicalHookAndCanSample()
        {
            var request = Request(ProbeProperty); request.captureCalls = true;
            var first = Start(request);
            Assert.That(first.coverage.Single().callState, Is.EqualTo("installed"));
            var secondRequest = Request(ProbeProperty); secondRequest.captureCalls = true;
            var second = Start(secondRequest);
            Assert.That(second.coverage.Single().callState, Is.EqualTo("unsupported"));
            _root.GetComponent<UPilotUiTraceProbe>().Value = 3;
            _now += .11; UPilotMonoHookController.PumpUiDiagnostics();
            Assert.That(Events(second.diagnosticSessionId).Single().observationSource, Is.EqualTo("sampled_delta"));
            Assert.That(Events(first.diagnosticSessionId).Any(e => e.observationSource == "managed_call"), Is.True);
        }

        [Test]
        public void FailedInstallationStopsAndReleasesAcquiredHandlesInReverseOrder()
        {
            var handles = new List<FakeHandle>();
            var released = new List<int>();
            UPilotMonoHookController.UiInstall = (target, replacement, proxy, owner) =>
            {
                if (handles.Count == 2) throw new InvalidOperationException("ui-install-failure");
                int index = handles.Count;
                var handle = new FakeHandle { OnRelease = () => released.Add(index) }; handles.Add(handle); return handle;
            };
            var request = Request(ProbeProperty); request.captureCalls = true;
            request.propertyNames = new[] { ProbeProperty, "UPilotUiTraceProbe.OtherValue", "UPilotUiTraceProbe.ThirdValue" };
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: ui-install-failure"));
            var first = Start(request);
            Assert.That(first.state, Is.EqualTo("failed"));
            Assert.That(first.retainedHandleCount, Is.Zero);
            Assert.That(released, Is.EqualTo(new[] { 1, 0 }));
            Assert.That(handles.All(h => h.Uninstalls == 1), Is.True);
        }

        [Test]
        public void FailedReleaseRetainsOriginalDeadlineAndReportsOccupiedResource()
        {
            var handle = new FakeHandle { FailRelease = true };
            UPilotMonoHookController.UiInstall = (a, b, c, d) => handle;
            var request = Request(ProbeProperty); request.captureCalls = true;
            var first = Start(request);
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: ui-release-failure"));
            LogAssert.Expect(LogType.Error, new Regex("UI diagnostic resource release unverified"));
            var stopped = _controller.StopUiDiagnostic(first.diagnosticSessionId);
            Assert.That(stopped.state, Is.EqualTo("release_failed")); Assert.That(stopped.retainedHandleCount, Is.EqualTo(1));
            _now += 100;
            Assert.That(_controller.StopUiDiagnostic(first.diagnosticSessionId).cleanupDeadline, Is.EqualTo(stopped.cleanupDeadline));
            Assert.That(handle.Uninstalls, Is.EqualTo(1));
            handle.Installed = false; // Test-owned fake has no native resource.
        }

        [Test]
        public void FilteredConsumptionKeepsOtherSessionsAndExportAdmitsUnknownCompleteness()
        {
            var buffer = new UPilotMonoHookEventBuffer(3);
            buffer.Add(new UPilotMonoHookEvent { diagnosticSessionId = "a", propertyName = "x" });
            buffer.Add(new UPilotMonoHookEvent { diagnosticSessionId = "b", propertyName = "x" });
            buffer.Add(new UPilotMonoHookEvent { diagnosticSessionId = "a", propertyName = "y" });
            Assert.That(buffer.Filtered(1, true, e => e.diagnosticSessionId == "a").Count, Is.EqualTo(1));
            Assert.That(buffer.Snapshot().Select(e => e.diagnosticSessionId), Is.EqualTo(new[] { "b", "a" }));
            var first = Start(Request());
            Assert.That(_controller.ExportUiDiagnostic(first.diagnosticSessionId).retentionCompleteness, Is.EqualTo("unknown"));
        }

        private sealed class FakeHandle : IUPilotMonoHookHandle
        {
            internal bool Installed = true, FailRelease;
            internal int Uninstalls;
            internal Action OnRelease;
            public bool IsInstalled => Installed;
            public void Uninstall() { Uninstalls++; if (FailRelease) throw new InvalidOperationException("ui-release-failure"); Installed = false; OnRelease?.Invoke(); }
            public void Dispose() => Uninstall();
        }
    }
}
