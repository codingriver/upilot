#if UNITY_EDITOR_WIN
using System;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public abstract partial class RuntimeUiCanvasPlayModeFixture
    {
        [Test]
        public async Task ComponentInputWhileExternalApplicationIsForegroundDoesNotActivateUnity()
        {
            ExternalForegroundWindow external=null; Exception original=null;
            bool background=Application.runInBackground;
            try {
                Application.runInBackground=true;
                external=await ExternalForegroundWindow.CreateAsync(); external.Activate();
                int changes=0; OnInputChanged(_=> { external.RequireForeground(); changes++; });
                var job=Start("xyz","replace");
                while(!job.Terminal) { external.RequireForeground(); await Task.Yield(); RuntimeUiAutomationService.TickOwnedJobs(); }
                external.RequireForeground(); Assert.That(job.status,Is.EqualTo("succeeded"),job.errorCode+": "+job.errorMessage);
                Assert.That(ReadInput(),Is.EqualTo("xyz")); Assert.That(changes,Is.EqualTo(4));
                RuntimeUiAutomationService.Click(Bind(SaveObject));
                external.RequireForeground(); Assert.That(_saveClicks,Is.EqualTo(1)); Assert.That(_saved,Is.EqualTo("xyz"));
                TestContext.WriteLine($"backend={Backend}; inputPath=unity-component-key-events; external PID={external.ProcessId}; OS foreground unchanged before/during/after delivery; characters=3; clear=1; saveClicks=1");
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
