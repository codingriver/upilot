using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotBoundImguiProbe : EditorWindow
    {
        internal Rect ControlRect = new Rect(15, 30, 120, 25);
        internal string ControlType = "Button";
        internal bool Enabled = true;
        internal bool Duplicate;
        internal Rect ClipRect = new Rect(0, 0, 240, 160);
        internal long RepaintSequence;
        internal bool PausePublishing;
        internal string Text = "original", Focused;
        internal int CharacterDowns, CharacterUps;
        internal string KeyTrace = "";

        private void OnGUI()
        {
            if (Event.current.type == EventType.KeyDown || Event.current.type == EventType.KeyUp)
                KeyTrace += Event.current.type + ":" + Event.current.keyCode + ":" + (int)Event.current.character + ":" + Event.current.modifiers + ";";
            if (Event.current.character != '\0' && !char.IsControl(Event.current.character))
            {
                if (Event.current.type == EventType.KeyDown) CharacterDowns++;
                if (Event.current.type == EventType.KeyUp) CharacterUps++;
            }
            if (ControlType == "TextField") { GUI.SetNextControlName("Bound action"); Text = GUI.TextField(ControlRect, Text); }
            else GUI.Button(ControlRect, "Bound action");
            Focused = GUI.GetNameOfFocusedControl();
            if (Event.current.type != EventType.Repaint || PausePublishing) return;
            using (var frame = UPilotWindowInputRegistry.BeginFrame(this))
            {
                var rect = ControlType == "TextField" ? new Rect(GUIUtility.GUIToScreenPoint(ControlRect.position) - position.position, ControlRect.size) : ControlRect;
                frame.Add("Bound action", ControlType, rect, ClipRect, Enabled, Text, () => Focused == "Bound action", () => Text);
                if (Duplicate) frame.Add("Bound action", ControlType, ControlRect, ClipRect, Enabled);
            }
            if (UPilotWindowInputRegistry.TryFind(this, "Bound action", 0, out var evidence, out _, true))
                RepaintSequence = evidence.layoutSequence;
        }
    }

    public sealed class UPilotBoundImguiRepaintTests
    {
        [UnityTest]
        public IEnumerator BoundInputContinuesAfterExpiredEvidenceWithoutRepeatingText()
        {
            double deadline = EditorApplication.timeSinceStartup + 20;
            var window = ScriptableObject.CreateInstance<UPilotBoundImguiProbe>();
            System.Collections.Generic.IEnumerator<GenericOkPayload> input = null;
            try
            {
                window.ControlType = "TextField"; window.position = new Rect(100, 100, 260, 190); window.ShowUtility();
                while (window.RepaintSequence == 0 && EditorApplication.timeSinceStartup < deadline) { window.Repaint(); yield return null; }
                Assert.That(window.RepaintSequence, Is.GreaterThan(0));
                var binding = UPilotEditorAutomationService.PrepareBoundTarget(new EditorAutomationTarget {
                    windowType = typeof(UPilotBoundImguiProbe).FullName, windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "Bound action"
                }, false);
                bool expired = false;
                foreach (var mode in new[] { "replace", "append" })
                {
                    input = UPilotEditorAutomationService.BeginPreparedInput(binding, mode == "replace" ? "ab" : "c", mode,
                        () => Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline)));
                    GenericOkPayload result = null;
                    while (result == null && EditorApplication.timeSinceStartup < deadline)
                    {
                        if (!expired && window.Text == "a")
                        {
                            expired = true; window.PausePublishing = true;
                            double staleAt = EditorApplication.timeSinceStartup + 1.1;
                            int sent = window.CharacterDowns;
                            while (EditorApplication.timeSinceStartup < staleAt && EditorApplication.timeSinceStartup < deadline) yield return null;
                            Assert.That(UPilotEditorAutomationService.IsBoundTargetFresh(binding), Is.False);
                            Assert.That(window.CharacterDowns, Is.EqualTo(sent));
                            window.PausePublishing = false;
                        }
                        if (UPilotEditorAutomationService.IsBoundTargetFresh(binding))
                        {
                            Assert.That(input.MoveNext(), Is.True, "Missing final input receipt"); result = input.Current;
                        }
                        window.Repaint(); yield return null;
                    }
                    Assert.That(result, Is.Not.Null, "Original observation deadline elapsed");
                    Assert.That(result.ok, Is.True, result.state + " mode=" + mode + " expired=" + expired + " text=" + window.Text + " events=" + window.KeyTrace); input.Dispose(); input = null;
                }
                Assert.That(expired, Is.True);
                Assert.That(window.Text, Is.EqualTo("abc"));
                Assert.That(window.CharacterDowns, Is.EqualTo(3)); Assert.That(window.CharacterUps, Is.EqualTo(3));
            }
            finally { input?.Dispose(); if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator EquivalentRepaintPreservesBindingButChangedTargetsAreRejected()
        {
            double deadline = EditorApplication.timeSinceStartup + 15;
            var window = ScriptableObject.CreateInstance<UPilotBoundImguiProbe>();
            try
            {
                window.position = new Rect(100, 100, 260, 190);
                window.ShowUtility();
                IEnumerator RepaintAfter(long sequence)
                {
                    window.Repaint();
                    while (window.RepaintSequence <= sequence && EditorApplication.timeSinceStartup < deadline)
                        yield return null;
                    Assert.That(window.RepaintSequence, Is.GreaterThan(sequence), "No fresh real Repaint within the original deadline.");
                }
                yield return RepaintAfter(0);
                var binding = UPilotEditorAutomationService.PrepareBoundTarget(new EditorAutomationTarget {
                    windowType = typeof(UPilotBoundImguiProbe).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "Bound action"
                }, false);
                yield return RepaintAfter(binding.imgui.layoutSequence);
                Assert.DoesNotThrow(() => UPilotEditorAutomationService.RequireBoundTarget(binding));

                foreach (string change in new[] { "rect", "type", "clip", "disabled", "duplicate" })
                {
                    window.ControlRect = new Rect(15, 30, 120, 25);
                    window.ControlType = "Button";
                    window.ClipRect = new Rect(0, 0, 240, 160);
                    window.Enabled = true;
                    window.Duplicate = false;
                    switch (change)
                    {
                        case "rect": window.ControlRect.x += 10; break;
                        case "type": window.ControlType = "TextField"; break;
                        case "clip": window.ClipRect.width -= 10; break;
                        case "disabled": window.Enabled = false; break;
                        case "duplicate": window.Duplicate = true; break;
                    }
                    yield return RepaintAfter(window.RepaintSequence);
                    var error = Assert.Throws<InvalidOperationException>(() =>
                        UPilotEditorAutomationService.RequireBoundTarget(binding), change);
                    Assert.That(error.Message, Is.EqualTo("STEP_EDITOR_ORIGINAL_IMGUI_LAYOUT_STALE"), change);
                }
            }
            finally { if (window != null) window.Close(); }
            Assert.That(window == null, Is.True, "Test-owned window must be released.");
        }
    }
}
