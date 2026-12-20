using System;
using System.Collections;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowTextAssignmentProbe : EditorWindow { }

    public sealed class FlowTextAssignmentTests
    {
        [UnityTest]
        public IEnumerator BoundSetterRejectsUnsafeWritesAndNeverReplays()
        {
            var window = ScriptableObject.CreateInstance<FlowTextAssignmentProbe>();
            try
            {
                var field = new TextField { name = "field", value = "original" };
                window.rootVisualElement.Add(field);
                window.ShowUtility();
                var target = new EditorAutomationTarget { windowType = typeof(FlowTextAssignmentProbe).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = field.name };
                double deadline = EditorApplication.timeSinceStartup + 10;
                while (!UPilotEditorAutomationService.Query(target).interactable && EditorApplication.timeSinceStartup < deadline)
                { window.Repaint(); yield return null; }
                var binding = UPilotEditorAutomationService.PrepareBoundTarget(target, false);
                GenericOkPayload Apply(string strategy = "set")
                {
                    using var input = UPilotEditorAutomationService.BeginPreparedInput(binding, "!", "append", () => { }, strategy);
                    Assert.True(input.MoveNext());
                    return input.Current;
                }
                int writes = 0;
                field.RegisterValueChangedCallback(_ => { writes++; field.SetValueWithoutNotify("rewritten"); });
                field.isReadOnly = true;
                Assert.AreEqual("ELEMENT_READ_ONLY", Apply().state);
                field.isReadOnly = false;
                field.SetValueWithoutNotify("external");
                Assert.AreEqual("ELEMENT_INPUT_BASELINE_CHANGED", Apply().state);
                Assert.AreEqual("external", field.value);
                field.SetValueWithoutNotify("original");
                field.SetEnabled(false);
                Assert.AreEqual("ELEMENT_NOT_INTERACTABLE", Apply().state);
                field.SetEnabled(true);
                field.Blur();
                using (FlowFocusBudget.EnterCallback(key => new FlowFocusBudgetState {
                    targetKey = key, initialAttempted = true, recoveryAttempts = FlowFocusBudget.DefaultRecoveryLimit }))
                {
                    var error = Assert.Throws<InvalidOperationException>(() => Apply("focus_set"));
                    Assert.AreEqual("ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED", error.Message);
                }
                Assert.Zero(writes);
                Assert.AreEqual("ELEMENT_INPUT_VALUE_MISMATCH", Apply().state);
                Assert.AreEqual(1, writes);
                Assert.AreEqual("rewritten", field.value);
            }
            finally { if (window != null) window.Close(); }
        }
    }
}
