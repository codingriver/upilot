// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading.Tasks;
using CodingRiver.UPilot.Rendering;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RenderingReportTests
    {
        [Test] public async Task ExportPublishesVerifiedFrozenReportInItsOwnDirectory()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-rendering-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(project);
            try
            {
                string id = Guid.NewGuid().ToString("D");
                var snapshot = new RenderingSnapshot { snapshotId = Guid.NewGuid().ToString("D"), projectPath = project,
                    request = new RenderingScanRequest { requestId = Guid.NewGuid().ToString("D") }, status = new RenderingStatus { terminal = true, status = "completed" } };
                var result = await RenderingReportStore.WriteAsync(project, id, snapshot);
                Assert.That(result.status, Is.EqualTo("completed")); Assert.That(result.workerPending, Is.False); Assert.That(result.sha256.Length, Is.EqualTo(64));
                Assert.That(File.Exists(result.path), Is.True); Assert.That(Path.GetFullPath(result.path), Does.StartWith(Path.GetFullPath(project) + Path.DirectorySeparatorChar));
                StringAssert.Contains(snapshot.snapshotId, await File.ReadAllTextAsync(result.path));
                Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(result.path), "report.tmp")), Is.False);
            }
            finally { if (Directory.Exists(project)) Directory.Delete(project, true); } // exact test-created absolute directory; worker awaited
        }
    }
}
