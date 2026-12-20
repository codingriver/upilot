#if UNITY_EDITOR_WIN
using System;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class RuntimeUiToolkitPlayModeTests
    {
        [Test]
        public async Task ComponentInputWhileExternalApplicationIsForegroundDoesNotActivateUnity()
        {
            ExternalForegroundWindow external = null; Exception original = null;
            bool background = Application.runInBackground;
            try {
                Application.runInBackground = true;
                external = await ExternalForegroundWindow.CreateAsync(); external.Activate();
                int changes=0; _field.RegisterValueChangedCallback(_=> { external.RequireForeground(); changes++; });
                var binding = RuntimeUiAutomationService.Bind(_owner,"uitoolkit","input");
                var before = RuntimeUiAutomationService.FreezePhasedInput(binding);
                var sequence = RuntimeUiAutomationService.CreatePhasedInputSequence(binding,before.text,"xyz","replace");
                RuntimeUiAutomationService.PreparePhasedInput(binding,before.text,external.RequireForeground);
                while (!RuntimeUiAutomationService.IsPhasedInputFocused(binding)) { external.RequireForeground(); await Task.Yield(); }
                var receipt=RuntimeUiAutomationService.DispatchPhasedInput(binding,sequence,"xyz",external.RequireForeground,out var observed);
                external.RequireForeground(); Assert.That(receipt.dispatched,Is.True); Assert.That(observed.text,Is.EqualTo("xyz"));
                Assert.That(sequence.Next,Is.EqualTo(sequence.Edges.Count)); Assert.That(changes,Is.EqualTo(4));
                RuntimeUiAutomationService.Click(RuntimeUiAutomationService.Bind(_owner,"uitoolkit","save"));
                external.RequireForeground(); Assert.That(_clicks,Is.EqualTo(1));
                TestContext.WriteLine($"backend=uitoolkit; inputPath=unity-component-key-events; external PID={external.ProcessId}; OS foreground unchanged before/during/after delivery; characters=3; clear=1; clicks=1");
            }
            catch(Exception error) { original=error; if (error is OperationCanceledException) Assert.Fail("Unexpected cancellation: " + error); throw; }
            finally {
                Application.runInBackground=background;
                if(external!=null) try { await external.CloseAsync(); }
                    catch(Exception error) { Debug.LogException(error); if(original==null) throw; }
            }
        }
    }
}
#endif
