using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowPolicyScreenshotExportTests
    {
        [Test]
        public async Task ExportUsesOnlyActualVerifiedPngBytesAndRecordsExactDestination()
        {
            await Task.Run(() => {
                string root = Path.Combine(Path.GetTempPath(), "upilot-policy-export-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(root);
                    string source = Path.Combine(root, "capture.png");
                    byte[] bytes = { 137, 80, 78, 71, 13, 10, 26, 10 };
                    File.WriteAllBytes(source, bytes);
                    var observed = new FlowCheckpointFileStore(source).Read(() => { });
                    var run = new FlowStepRun { runId = "case-run" };
                    run.registeredArtifacts.Add(new FlowReportArtifact { kind = "snapshot.file", instanceId = "failed-occurrence",
                        path = source, bytes = bytes.Length, sha256 = observed.Sha256 });
                    var exported = FlowV2PolicyReportFiles.ExportScreenshots(run, null, "suite-run", root, "commit", () => { });
                    Assert.That(exported, Has.Length.EqualTo(1));
                    var artifact = exported.Single();
                    Assert.That(artifact.kind, Is.EqualTo("ui.screenshot"));
                    Assert.That(artifact.instanceId, Is.EqualTo("failed-occurrence"));
                    Assert.That(artifact.sha256, Is.EqualTo(observed.Sha256));
                    Assert.That(File.ReadAllBytes(artifact.path), Is.EqualTo(bytes));
                    Assert.That(artifact.path, Is.EqualTo(source));
                    Assert.That(artifact.projectRelativePath, Is.EqualTo("capture.png"));
                    Assert.That(Directory.Exists(Path.Combine(root, "screenshots")), Is.False);
                    var repeat = FlowV2PolicyReportFiles.ExportScreenshots(run, Path.Combine(root, "screenshots"), "suite-run", root, "same-observation", () => { });
                    Assert.That(repeat.Single().sha256, Is.EqualTo(artifact.sha256));
                    Assert.That(repeat.Single().path, Is.Not.EqualTo(source));
                    Assert.That(File.ReadAllBytes(repeat.Single().path), Is.EqualTo(bytes));
                }
                finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
            });
        }

    }
}
