#if (UNITY_6000_3 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_3) || (UNITY_6000_4 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_4)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Editor.Tests;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using Core = CodingRiver.UPilot.Flow.Core;
using UnityEditor;
using UnityEditor.UIElements.TestFramework;
using UnityEngine;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Native credential component fixture. This key is never a Core execution owner and never runs a Step.
    // Identity data below are test inputs, not evidence that public Start accepted a production run.
    internal sealed class NativeCredentialKey : IFlowExecutor
    {
        private static Exception Unused() => new InvalidOperationException("Native credential key must never execute.");
        public FlowStepRun State => throw Unused();
        public FlowStepSuiteRun SuiteState => throw Unused();
        public string OperationId => throw Unused();
        public bool Busy => throw Unused();
        public bool InitialRecoveryPending => throw Unused();
        public string InitialRecoveryError => throw Unused();
        public bool ReleasingTerminalResources => throw Unused();
        public bool ReleasingImmediateStopResources => throw Unused();
        public long ExecutionDeadlineUtcMs => throw Unused();
        public FlowStepValidation Validate(FlowStepPlan plan) => throw Unused();
        public FlowStepRun Start(FlowStepPlan plan, string operationId, string captureSessionId = "") => throw Unused();
        public FlowStepSuiteRun StartSuite(FlowStepSuitePlan plan, string operationId, FlowStepSuiteAcceptanceSnapshot acceptanceSnapshot = null) => throw Unused();
        public FlowStepRun Historical(string runId, string operationId = null) => throw Unused();
        public FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId) => throw Unused();
        public void RequestCancel() => throw Unused();
        public void RequestSuiteCancel() => throw Unused();
        public void SaveCheckpoint(string runId, string instanceId, string checkpointJson) => throw Unused();
        public void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => throw Unused();
        public void PublishOutput(string runId, string instanceId, string key, string valueJson) => throw Unused();
        public void StartRunCapture(string runId, string instanceId) => throw Unused();
        public void ObserveRunCapture(string runId, string instanceId) => throw Unused();
        public string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel) => throw Unused();
        public string SnapshotError(string runId, string instanceId, string evidenceKey) => throw Unused();
        public void RegisterArtifact(string runId, string instanceId, string kind, string path) => throw Unused();
        public string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => throw Unused();
        public string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => throw Unused();
    }
    internal sealed class OfficialNativeOriginFixture : IDisposable
    {
        internal readonly OfficialUiToolkitFixtureResources Provider;
        internal readonly FixtureNativeScenario Scenario;
        internal readonly Stopwatch Budget = Stopwatch.StartNew();
        internal EditorWindow Owned;
        internal bool SetupAttempted;
        private readonly Type _eventType = typeof(PanelSimulator).Assembly.GetType("UnityEngine.UIElements.TestFramework.EventHelpers", true);
        internal readonly string OriginalTestId = TestContext.CurrentTestExecutionContext.CurrentTest.Id;
        internal OfficialNativeOriginFixture(OfficialUiToolkitFixtureResources provider = null)
        { Provider = provider ?? new OfficialUiToolkitFixtureResources("sdk-fixture-editor"); Scenario = new FixtureNativeScenario(Provider); }
        internal object EventOwner => _eventType.GetField("_initializedTestId", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        internal Func<bool>[] ReadyStages(bool bind = true) => new Func<bool>[] {
            () => {
                Assert.That(EventOwner, Is.Null, "Never borrow another SDK test setup.");
                Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                Assert.That(Fact(Scenario.HostFacts, "originLeaseId"), Is.Not.Empty, "First Host.Prepare already records origin.");
                Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create); Owned = Scenario.OwnedWindow;
                Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show); return true;
            },
            () => Owned != null && Owned.rootVisualElement.panel != null,
            () => {
                Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Create);
                Assert.That(Fact(Scenario.SessionFacts, "originLeaseId"), Is.EqualTo(Fact(Scenario.HostFacts, "originLeaseId")));
                SetupAttempted = true; Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventSetUp);
                if (bind) Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind);
                return true;
            }
        };
        internal IEnumerator Run(params Func<bool>[] stages) => FlowNUnit.Run(new Client(this, stages));
        internal void ExplicitRelease()
        {
            Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Detach);
            Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventTearDown);
            Scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Dispose);
            Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned);
            Assert.That(Owned == null, Is.True);
        }
        internal static string Fact(string json, string name) => Core.FlowJsonSchema.Property(Core.FlowJsonCodec.ParseObject(json), name)?.Value ?? "";
        internal static string ChangeFact(string json, string name, string stringValue)
        {
            var facts = Core.FlowJsonCodec.ParseObject(json);
            Core.FlowJsonCodec.SetProperty(facts, name, new System.Xml.Linq.XElement("root", new System.Xml.Linq.XAttribute("type", "string"), stringValue));
            return Core.FlowCanonicalJson.Write(facts);
        }
        private sealed class Client : IFlowContinuationClient
        {
            private readonly OfficialNativeOriginFixture _fixture;
            private readonly Func<bool>[] _stages;
            private readonly NativeCredentialKey _key = new();
            private readonly FlowStartReceipt _receipt;
            private int _index;
            internal Client(OfficialNativeOriginFixture fixture, Func<bool>[] stages)
            { _fixture = fixture; _stages = stages; _receipt = new FlowStartReceipt(FlowStartStatus.Accepted, fixture.Scenario.RunId, "native-provider-test", "component-only"); }
            public FlowContinuationObservation StartOnce()
            {
                var type = typeof(FlowNUnit).Assembly.GetType("CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework.FlowNUnitInvocationProvider", true);
                var provider = (IFlowFixtureInvocationProvider)type.GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                provider.Bind(_key, new FlowInvocationIdentity(new FlowStepSuiteRun {
                    suiteRunId = _receipt.SuiteRunId, operationId = _receipt.OperationId, planHash = "component-only",
                    serviceLifecycleId = "component-only", editorIdentity = "component-only", deadlineUtcMs = long.MaxValue,
                }));
                return ContinueOriginal();
            }
            public FlowContinuationObservation ContinueOriginal()
            {
                Assert.That(_fixture.Budget.Elapsed.TotalSeconds, Is.LessThan(30), "Original component observation budget expired.");
                if (_index < _stages.Length && _stages[_index]()) _index++;
                return ObserveOriginal();
            }
            public FlowContinuationObservation ObserveOriginal() => new(_receipt, _index == _stages.Length, "Succeeded", "");
        }
        public void Dispose()
        {
            // Test-owned exact-reference cleanup only. No production ticket, implicit provider release or renewed wait budget.
            // The Stopwatch bounds observation only. These synchronous exact-owned SDK calls still run after
            // expiry and cannot be interrupted by it; this does not prove cleanup is time-preemptible.
            // A failed Create verification may have returned exact owned facts before the test assigned Owned.
            try { if (Owned == null) Owned = Scenario.OwnedWindow; }
            catch (Exception error) { UnityEngine.Debug.LogException(error); }
            try
            {
                var table = (IDictionary)typeof(OfficialUiToolkitFixtureResources).GetField("_simulators", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Provider);
                foreach (EditorWindowPanelSimulator simulator in table.Values) if (simulator.window != null) simulator.SetWindow(null);
            }
            catch (Exception error) { UnityEngine.Debug.LogException(error); }
            try
            {
                if (SetupAttempted && (string)EventOwner == OriginalTestId && TestContext.CurrentTestExecutionContext.CurrentTest.Id == OriginalTestId)
                    _eventType.GetMethod("TestTearDown", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);
            }
            catch (Exception error) { UnityEngine.Debug.LogException(error is TargetInvocationException invoke && invoke.InnerException != null ? invoke.InnerException : error); }
            try
            {
                if (Owned != null)
                {
                    // Create can return an exact test-owned instance before Show attaches a HostView.
                    // Unity 6000.4 Close dereferences m_Parent; never Show just to make cleanup possible.
                    var parentField = typeof(EditorWindow).GetField("m_Parent", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (parentField == null) throw new MissingFieldException(typeof(EditorWindow).FullName, "m_Parent");
                    if ((UnityEngine.Object)parentField.GetValue(Owned) == null) UnityEngine.Object.DestroyImmediate(Owned);
                    else Owned.Close();
                    Assert.That(Owned == null, Is.True, "Exact test-owned fixture window cleanup is unverified.");
                }
            }
            catch (Exception error) { UnityEngine.Debug.LogException(error); }
            if (Budget.Elapsed.TotalSeconds >= 30) TestContext.WriteLine("Original component budget expired; no additional observation budget was started.");
        }
    }
}
#endif
