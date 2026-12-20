#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CodingRiver.UPilot.Tests;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowExternalFocusTests
    {
        [Test]
        public async Task ExternalApplicationBeforeAndDuringTextRecoversOnlyMissingInput()
        {
            ExternalForegroundWindow external = null;
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            Exception original = null;
            try
            {
                var input = new TextField { name = "input" }; var other = new Button { text = "Other" };
                window.rootVisualElement.Add(input); window.rootVisualElement.Add(other); window.ShowUtility();
                external = await ExternalForegroundWindow.CreateAsync();
                while (input.panel == null || input.worldBound.height <= 0) { external.Guard(); await Task.Delay(20); }
                UPilotDesktopFocus.Ensure(window, external.Guard);
                external.Activate(); external.RequireForeground();
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.False);
                int changes = 0; bool lostApplied = false, lostUnapplied = false;
                input.RegisterValueChangedCallback(e => {
                    changes++;
                    if (e.newValue == "x" && !lostApplied) { lostApplied = true; other.Focus(); external.Activate(); }
                });
                input.RegisterCallback<KeyDownEvent>(e => {
                    if (e.character != 'y' || lostUnapplied) return;
                    lostUnapplied = true; other.Focus(); external.Activate(); e.PreventDefault(); e.StopImmediatePropagation();
                }, TrickleDown.TrickleDown);
                var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), input,
                    new FlowUiExtendedActionRequest("type_text", new Dictionary<string,string> {
                        ["selector"]="#input", ["value"]="xyz", ["driver"]="uitoolkit-synthetic" }));
                while (binding.NextKind != "observe") {
                    binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), external.Guard);
                    await Task.Yield();
                }
                Assert.That(binding.Observe(external.Guard), Is.True);
                Assert.That(lostApplied && lostUnapplied, Is.True);
                Assert.That(input.text, Is.EqualTo("xyz")); Assert.That(changes, Is.EqualTo(3));
                Assert.That(binding.FocusRecoveryAttempts, Is.EqualTo(2));
                Assert.That(binding.ReplayedInputEvents, Is.EqualTo(1));
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                int commands = 0;
                input.RegisterCallback<ExecuteCommandEvent>(_ => commands++);
                external.Activate();
                var command = new FlowUiCommandBinding(input, "owned-save", false);
                command.FocusOnce(external.Guard); command.SendOnce(external.Guard);
                Assert.That(command.ObserveDelivered(), Is.True); Assert.That(commands, Is.EqualTo(1));
                TestContext.WriteLine($"actual external PID={external.ProcessId}; inputPath=uitoolkit-synthetic; initialExternal=true; midInputExternal=2; recoveries=2; replayedEdges=1; changes=3; commands=1; OS/window/control verified");
            }
            catch (Exception error) { original = error; if (error is OperationCanceledException) Assert.Fail("Unexpected cancellation: " + error); throw; }
            finally {
                if (window != null) window.Close();
                if (external != null) try { await external.CloseAsync(); }
                    catch (Exception error) { Debug.LogException(error); if (original == null) throw; }
            }
        }

        [Test]
        public async Task ExternalApplicationLossSharesThreeRetriesAndDeniedActivationDispatchesNoText()
        {
            ExternalForegroundWindow external = null;
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            Exception original = null;
            try
            {
                var input = new TextField { name="input" }; window.rootVisualElement.Add(input); window.ShowUtility();
                external = await ExternalForegroundWindow.CreateAsync();
                while (input.panel == null || input.worldBound.height <= 0) { external.Guard(); await Task.Delay(20); }
                var focus = new FlowUiFocusRecovery(new FlowUiRootBinding(window.rootVisualElement));
                focus.Ensure(input, external.Guard);
                for (int attempt=1; attempt<=3; attempt++) {
                    external.Activate(); focus.Ensure(input, external.Guard);
                    Assert.That(focus.RecoveryAttempts, Is.EqualTo(attempt)); Assert.That(focus.HasFocus(input), Is.True);
                }
                external.Activate();
                Assert.That(Assert.Throws<InvalidOperationException>(() => focus.Ensure(input, external.Guard)).Message,
                    Is.EqualTo("FLOW_UI_FOCUS_RETRY_LIMIT_EXCEEDED"));
                external.RequireForeground(); Assert.That(focus.RecoveryAttempts, Is.EqualTo(3));
                int delivered = 0; input.RegisterCallback<KeyDownEvent>(_=>delivered++);
                UPilotDesktopFocus.RejectActivationForTesting = w => w == window;
                var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), input,
                    new FlowUiExtendedActionRequest("type_text", new Dictionary<string,string> {
                        ["selector"]="#input", ["value"]="must-not-type", ["driver"]="uitoolkit-synthetic" }));
                Assert.That(Assert.Throws<InvalidOperationException>(() => binding.DispatchOnce(binding.NextKind,
                    Guid.NewGuid().ToString("N"), external.Guard)).Message, Is.EqualTo("UNITY_DESKTOP_FOCUS_DENIED"));
                external.RequireForeground(); Assert.That(delivered, Is.Zero); Assert.That(input.text, Is.Empty);
                UPilotDesktopFocus.RejectActivationForTesting = null;
                UPilotDesktopFocus.Ensure(window, external.Guard); input.Focus();
                UPilotDesktopFocus.RejectActivationForTesting = _ => throw new Exception("Redundant activation attempted");
                UPilotDesktopFocus.Ensure(window, external.Guard);
                TestContext.WriteLine("actual external losses=4; recoveries=3; fourth loss rejected; injected activation denial produced zero key events; already-focused activation skipped");
            }
            catch (Exception error) { original = error; if (error is OperationCanceledException) Assert.Fail("Unexpected cancellation: " + error); throw; }
            finally {
                UPilotDesktopFocus.RejectActivationForTesting = null;
                if (window != null) window.Close();
                if (external != null) try { await external.CloseAsync(); }
                    catch (Exception error) { Debug.LogException(error); if (original == null) throw; }
            }
        }
    }
}
#endif
