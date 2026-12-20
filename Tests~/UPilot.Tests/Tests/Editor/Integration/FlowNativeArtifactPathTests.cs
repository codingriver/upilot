using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowNativeArtifactPathTests
    {
        [Test]
        public async Task VerifiedArtifactRetainsProjectRelativePathInReportRegistration()
        {
            string root = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            string relative = UPilotOutputPaths.TestWorkspaces + "/FlowFocusArtifactTests/" + Guid.NewGuid().ToString("N") + "/evidence.json";
            string path = Path.GetFullPath(Path.Combine(root, relative));
            var clock = Stopwatch.StartNew();
            void Guard() { if (clock.Elapsed.TotalSeconds >= 10) throw new TimeoutException("Artifact fixture exceeded its original deadline."); }
            var native = new FlowUnityNativeResources(null, root, "artifact-path-test");
            var request = new FlowNativeResourceRequest("run", "operation", "instance", "owned-artifact", FlowNativeResourceKind.Artifact,
                "{\"kind\":\"focus-test\",\"path\":\"" + relative + "\",\"content\":\"{\\\"verified\\\":true}\"}",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000);
            Exception original = null;
            try
            {
                var prepared = native.Prepare(request);
                var phase = new FlowCommittedResourcePhase(request, FlowNativeResourceOperation.Acquire, "ticket", prepared.FactsJson);
                var observed = await Task.Run(() => native.ExecuteFrozen(phase, Guard));
                Assert.That(observed.Verified && observed.Terminal, Is.True, observed.ErrorCode);
                var parent = new FlowSuiteCheckpointV2 { activeChild = new FlowRunCheckpointV2 { header = new FlowStepRun() } };
                var resource = new FlowResourceCheckpoint { resourceId = request.ResourceId, instanceId = request.InstanceId, kind = "Artifact" };
                // Exercise the production receipt projection without starting a business Step or a second executor.
                var apply = typeof(FlowStepExecutor).GetMethod("V2ApplyResourceObservation", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(apply, Is.Not.Null);
                apply.Invoke(null, new object[] { parent, resource, observed });
                var artifact = parent.activeChild.header.registeredArtifacts.Single();
                Assert.That(artifact.projectRelativePath, Is.EqualTo(relative));
                Assert.That(Path.GetFullPath(artifact.path), Is.EqualTo(path));
                Assert.That(artifact.sha256, Has.Length.EqualTo(64));
                Assert.That(await Task.Run(() => new FileInfo(path).Length), Is.EqualTo(artifact.bytes));
            }
            catch (Exception error)
            {
                original = error;
                if (error is OperationCanceledException) Assert.Fail("Unexpected cancellation: " + error);
                throw;
            }
            finally
            {
                try
                {
                    await Task.Run(() => {
                        Guard();
                        // Only the exact test-owned file and its now-empty unique directory.
                        if (File.Exists(path)) File.Delete(path);
                        string directory = Path.GetDirectoryName(path);
                        if (Directory.Exists(directory)) Directory.Delete(directory, false);
                    });
                }
                catch (Exception error) { UnityEngine.Debug.LogException(error); if (original == null) throw; }
            }
        }
    }
}
