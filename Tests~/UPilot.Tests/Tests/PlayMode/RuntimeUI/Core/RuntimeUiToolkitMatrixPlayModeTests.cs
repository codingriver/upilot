#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class RuntimeUiToolkitPlayModeTests
    {
        [UnityTest]
        public IEnumerator ActualAncestorOverflowClipPreventsNativePointerDispatch()
        {
            var root = _owner.GetComponent<UIDocument>().rootVisualElement;
            var clip = new VisualElement { name = "owned-clip" };
            Layout(clip, 10, 130); clip.style.width = 30; clip.style.height = 30;
            clip.style.overflow = Overflow.Hidden;
            _button.RemoveFromHierarchy(); root.Add(clip); clip.Add(_button);
            _button.style.left = 100; _button.style.top = 0;
            yield return null; yield return null;
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            Assert.That(clip.worldBound.Contains(_button.worldBound.center), Is.False);
            Assert.That(RuntimeUiAutomationService.Observe(binding).visible, Is.False);
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code,
                Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.That(_clicks, Is.Zero);
            clip.style.overflow = Overflow.Visible;
            yield return null; yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.True);
            RuntimeUiAutomationService.Click(binding);
            Assert.That(_clicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator NativeClickSelfDestructionDoesNotReplayOnARebuiltSameNameElement()
        {
            var root = _button.parent;
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            _button.clicked += () => _button.RemoveFromHierarchy();
            var receipt = RuntimeUiAutomationService.Click(binding);
            Assert.That(receipt.dispatched, Is.True);
            Assert.That(receipt.businessEffectVerified, Is.False);
            Assert.That(_clicks, Is.EqualTo(1));
            int replacementClicks = 0;
            var replacement = new Button(() => replacementClicks++) { name = "save" };
            Layout(replacement, 10, 130); root.Add(replacement);
            yield return null; yield return null;
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code,
                Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
            Assert.That(replacementClicks, Is.Zero); Assert.That(_clicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator ExplicitPlayerObjectScopeRejectsDontDestroyOnLoadEvenByExactInstanceId()
        {
            var selector = new FlowObjectSelector { instanceId = UPilotEntityIds.ToWireId(_owner).ToString() };
            UnityEngine.Object.DontDestroyOnLoad(_owner);
            yield return null;
            Assert.That(_owner.scene.name, Is.EqualTo("DontDestroyOnLoad"));
            Assert.That(Assert.Throws<FlowStepException>(() => FlowTargetService.ResolveObject(selector, allowMissing: true)).Code,
                Is.EqualTo("STEP_TARGET_SCOPE_UNSUPPORTED"));
            Assert.That(Assert.Throws<FlowStepException>(() => FlowTargetService.BindObject(_owner)).Code,
                Is.EqualTo("STEP_TARGET_SCOPE_UNSUPPORTED"));
        }

        [UnityTest]
        public IEnumerator DelayedNativeBusinessResultIsObservedPassivelyWithoutRepeatingClick()
        {
            bool started = false, released = false;
            var label = new Label("pending") { name = "business-result" };
            Layout(label, 10, 210); _owner.GetComponent<UIDocument>().rootVisualElement.Add(label);
            _button.clicked += () => started = true;
            Action release = () => { Assert.That(started, Is.True); released = true; label.text = "saved"; };
            _suiteProbeDeadline = Time.realtimeSinceStartupAsDouble + 15;
            var registry = new FlowStepDiscovery(new[]
            {
                new KeyValuePair<Type, FlowStepAttribute>(typeof(RuntimeUiClickStep), new FlowStepAttribute("upilot.runtime_ui_click")),
                new KeyValuePair<Type, FlowStepAttribute>(typeof(RuntimeUiWaitStep), new FlowStepAttribute("upilot.runtime_ui_wait")),
                new KeyValuePair<Type, FlowStepAttribute>(typeof(RuntimeUiAssertStep), new FlowStepAttribute("upilot.runtime_ui_assert")),
            });
            string target = "{\"instanceId\":\"" + UPilotEntityIds.ToWireId(_owner) + "\"}";
            string click = "{\"backend\":\"uitoolkit\",\"target\":" + target + ",\"elementName\":\"save\"}";
            string condition = "{\"backend\":\"uitoolkit\",\"target\":" + target + ",\"elementName\":\"business-result\",\"condition\":\"text\",\"expected\":\"saved\"}";
            string Action(string id, string step, string arguments) => "{\"kind\":\"Action\",\"nodeId\":\"" + id
                + "\",\"stepId\":\"" + step + "\",\"arguments\":" + arguments + ",\"timeoutMs\":5000,\"pollIntervalMs\":1}";
            string planJson = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"delayed business\",\"budget\":{\"totalMs\":600000},"
                + "\"caseDefinitions\":[{\"caseId\":\"delayed-business\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":["
                + Action("click", "upilot.runtime_ui_click", click) + "," + Action("wait", "upilot.runtime_ui_wait", condition)
                + "," + Action("assert", "upilot.runtime_ui_assert", condition) + "]}}],"
                + "\"selection\":[{\"selectionId\":\"delayed-business/default\",\"caseId\":\"delayed-business\",\"inputs\":{}}]}";
            _suiteProbeDirectory = Path.Combine(Application.dataPath, "..", UPilotOutputPaths.TestWorkspaces, "RuntimeUiSuiteTests/" + Guid.NewGuid().ToString("N"));
            _suiteProbe = new FlowExecutorHostBinding(registry, Path.Combine(_suiteProbeDirectory, "active.json"),
                failureDiagnostic: TestContext.WriteLine);
            StartSuiteProbe(planJson, registry, "delayed-business-" + Guid.NewGuid().ToString("N"));
            while ((!started || SuiteProbeRecord("wait").stage != "Executing")
                && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
            { _suiteProbe.Tick(); RememberSuiteProbeReports(); yield return null; }
            Assert.That(started, Is.True); Assert.That(released, Is.False);
            Assert.That(_suiteProbe.Busy, Is.True); Assert.That(label.text, Is.EqualTo("pending"));
            Assert.That(SuiteProbeRecord("wait").stage, Is.EqualTo("Executing"));
            Assert.That(_clicks, Is.EqualTo(1));
            release();
            while (_suiteProbe.Busy && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
            { _suiteProbe.Tick(); RememberSuiteProbeReports(); yield return null; }
            Assert.That(_suiteProbe.Busy, Is.False);
            Assert.That(_suiteProbe.SuiteState.status, Is.EqualTo("Succeeded"));
            Assert.That(_clicks, Is.EqualTo(1)); Assert.That(label.text, Is.EqualTo("saved"));
        }
    }
}
#endif
