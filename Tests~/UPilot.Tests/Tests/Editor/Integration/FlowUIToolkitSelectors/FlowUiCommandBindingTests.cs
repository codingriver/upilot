using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowUiCommandTestWindow : EditorWindow { }
    public sealed class FlowUiCommandBindingTests
    {
        private sealed class TrapTarget : VisualElement
        {
            public int ControllerReads;
            public override FocusController focusController
            { get { ControllerReads++; throw new InvalidOperationException("custom focus controller getter"); } }
#if UNITY_6000_0_OR_NEWER
            public int FocusReads;
            public override bool focusable { get { FocusReads++; throw new InvalidOperationException("custom focus getter"); } set => base.focusable = value; }
#endif
        }



        [UnityTest]
        public IEnumerator ConsumedCommandsHaveOneActualTargetReceiptWithoutRootBubbleFallback()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiCommandTestWindow>();
            try
            {
                var target = new Button { name = "commandTarget", text = "Command target" }; target.style.height = 32;
                var sentinel = new Button { text = "Initial focus" }; sentinel.style.height = 32;
                window.rootVisualElement.Add(sentinel); window.rootVisualElement.Add(target); window.Show();
                while ((target.panel == null || !Finite(target.worldBound.height) || target.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(target.panel, Is.Not.Null); Assert.That(target.worldBound.height, Is.GreaterThan(0));
                int executes = 0, validates = 0, rootBubble = 0;
                target.RegisterCallback<ExecuteCommandEvent>(evt => { executes++; evt.StopPropagation(); });
                target.RegisterCallback<ValidateCommandEvent>(evt => { validates++; evt.StopPropagation(); });
                window.rootVisualElement.RegisterCallback<ExecuteCommandEvent>(_ => rootBubble++);
                window.rootVisualElement.RegisterCallback<ValidateCommandEvent>(_ => rootBubble++);
                foreach (bool validate in new[] { false, true })
                {
                    var binding = new FlowUiCommandBinding(target, "upilot-owned-probe", validate);
                    Assert.That(binding.Dispatched, Is.False); Assert.That(binding.Delivered, Is.False);
                    binding.FocusOnce(() => { }); binding.SendOnce(() => { });
                    Assert.That(binding.ObserveDelivered(), Is.True); Assert.That(binding.PropagationStopped, Is.True);
                    Assert.Throws<InvalidOperationException>(() => binding.SendOnce(() => { }));
                }
                Assert.That(executes, Is.EqualTo(1)); Assert.That(validates, Is.EqualTo(1)); Assert.That(rootBubble, Is.Zero);
                var interrupted = new FlowUiCommandBinding(target, "upilot-owned-probe", false); interrupted.FocusOnce(() => { });
                // Native send is synchronous; this tests a real post-effect guard, not asynchronous cancellation.
                Assert.Throws<OperationCanceledException>(() => interrupted.SendOnce(() => { if (executes == 2) throw new OperationCanceledException(); }));
                Assert.That(interrupted.Dispatched, Is.True); Assert.That(interrupted.Delivered, Is.False);
                Assert.Throws<InvalidOperationException>(() => interrupted.SendOnce(() => { }));
                Assert.That(executes, Is.EqualTo(2)); Assert.That(rootBubble, Is.Zero);
            }
            finally { if (window != null) window.Close(); }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
