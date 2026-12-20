using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using System.Reflection;
using NUnit.Framework;
using System.Threading.Tasks;
using System.Runtime.Serialization.Json;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotOutputPathsTests
    {
        [Test]
        public void StateLayoutAdoptsOneStoreAndPreservesConflicts()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-layout-" + Guid.NewGuid().ToString("N"));
            string old = Path.Combine(project, UPilotOutputPaths.LegacyState, "TestRuns");
            string target = Path.Combine(project, UPilotOutputPaths.TestState);
            Directory.CreateDirectory(project);
            try
            {
                UPilotStateLayout.Adopt(project, UPilotOutputPaths.TestState);
                Assert.That(Directory.Exists(Path.Combine(project, "Library")), Is.False);
                Directory.CreateDirectory(old);
                File.WriteAllText(Path.Combine(old, "active-run.txt"), "original");
                UPilotStateLayout.Adopt(project, UPilotOutputPaths.TestState);
                UPilotStateLayout.Adopt(project, UPilotOutputPaths.TestState);
                Assert.That(File.ReadAllText(Path.Combine(target, "active-run.txt")), Is.EqualTo("original"));
                Assert.That(Directory.Exists(old), Is.False);
                Directory.CreateDirectory(old);
                File.WriteAllText(Path.Combine(old, "active-run.txt"), "other");
                Assert.Throws<IOException>(() => UPilotStateLayout.Adopt(project, UPilotOutputPaths.TestState));
                Assert.That(File.ReadAllText(Path.Combine(target, "active-run.txt")), Is.EqualTo("original"));
                Assert.That(File.ReadAllText(Path.Combine(old, "active-run.txt")), Is.EqualTo("other"));
            }
            finally { Directory.Delete(project, true); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FrozenTransferPublishesFromItsOriginalStage(bool legacy)
        {
            await Task.Run(() =>
            {
                string project = Path.Combine(Path.GetTempPath(), "upilot-transfer-layout-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                try
                {
                    string stageKey = new string('a', 64);
                    string stage = UPilotOutputPaths.Resolve(
                        (legacy ? UPilotOutputPaths.LegacyState + "/FlowAssetTransfers" : UPilotOutputPaths.FlowAssetTransfers)
                        + "/" + stageKey, project);
                    var frozen = new UPilotAssetTransferService.FrozenFlowTransfer {
                        projectRoot = project, stageKey = stageKey,
                        sourcePath = "Assets/source.txt", destinationPath = "Assets/result.txt",
                        sourceGuid = Guid.NewGuid().ToString("N"), destinationGuid = Guid.NewGuid().ToString("N"),
                        sourceAbsolute = Path.Combine(project, "Assets", "source.txt"),
                        destinationAbsolute = Path.Combine(project, "Assets", "result.txt"),
                        stagedAsset = Path.Combine(stage, "asset"), stagedMeta = Path.Combine(stage, "asset.meta")
                    };
                    File.WriteAllText(frozen.sourceAbsolute, "content");
                    File.WriteAllText(frozen.sourceAbsolute + ".meta", "guid: " + frozen.sourceGuid + "\n");
                    UPilotAssetTransferService.PrepareFlowTransferDisk(frozen, () => { });
                    UPilotAssetTransferService.StageFlowTransfer(frozen, () => { });
                    Assert.That(File.ReadAllText(frozen.stagedAsset), Is.EqualTo("content"));
                    File.Move(frozen.stagedAsset, frozen.destinationAbsolute);
                    File.Move(frozen.stagedMeta, frozen.destinationAbsolute + ".meta");
                    frozen.imported = true; // Exercise only the disk verification following import.
                    UPilotAssetTransferService.VerifyFlowTransferDisk(frozen, () => { });
                    Assert.That(frozen.verified, Is.True);
                    Assert.That(Directory.Exists(stage), Is.False);
                }
                finally { Directory.Delete(project, true); }
            });
        }

        [Test]
        public void DefaultDiagnosticsUseOwningProjectEvenWhenWorkingDirectoryChanges()
        {
            string cwd = Directory.GetCurrentDirectory();
            string temporary = Path.Combine(Path.GetTempPath(), "upilot-output-paths-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                Directory.SetCurrentDirectory(temporary);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var profiler = typeof(UPilotRuntimeDiagnosticsService).GetMethod("ResolveProfilerPath", flags);
                var snapshot = typeof(UPilotSnapshotService).GetMethod("ResolveOutputDirectory", flags);
                string profilerPath = (string)profiler.Invoke(null, new object[] { "", "test", ".json" });
                string snapshotPath = (string)snapshot.Invoke(null, new object[] { "", "snapshot-test" });
                Assert.That(profilerPath, Does.StartWith(UPilotOutputPaths.Resolve(UPilotOutputPaths.Profiler, UPilotProjectConfig.ProjectRoot) + Path.DirectorySeparatorChar));
                Assert.That(snapshotPath, Does.StartWith(UPilotOutputPaths.Resolve(UPilotOutputPaths.Snapshots, UPilotProjectConfig.ProjectRoot) + Path.DirectorySeparatorChar));
                Assert.That(Logger.ProjectLogsDirectory, Is.EqualTo(UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, UPilotProjectConfig.ProjectRoot)));
                Assert.That(Directory.GetFileSystemEntries(temporary), Is.Empty);
            }
            finally
            {
                Directory.SetCurrentDirectory(cwd);
                Directory.Delete(temporary, true);
            }
        }

        [Test]
        public async Task CompletedGroupsRespectCalendarBoundaryProtectionAndRecentReferences()
        {
            await Task.Run(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(project);
                try
                {
                    var today = new DateTimeOffset(DateTime.Today);
                    long At(int days) => today.AddDays(days).AddHours(12).ToUnixTimeMilliseconds();
                    string Make(string category, string id) {
                        string path = UPilotOutputPaths.Resolve(category + "/" + id, project);
                        Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "evidence.txt"), id); return path;
                    }
                    string workspace = Make(UPilotOutputPaths.FlowWorkspaces, "live");
                    string expired = Make(UPilotOutputPaths.FlowReports, "expired");
                    string boundary = Make(UPilotOutputPaths.FlowReports, "boundary");
                    string current = Make(UPilotOutputPaths.FlowReports, "current-predecessor");
                    string unknown = Make(UPilotOutputPaths.FlowReports, "unregistered-active");
                    string image = Make(UPilotOutputPaths.Snapshots, "old-image");
                    string recent = Make(UPilotOutputPaths.FlowReports, "recent-report");
                    Assert.That(UPilotOutputRetention.Complete(project, "expired", At(-3), new[] { expired }), Is.True);
                    Assert.That(UPilotOutputRetention.Complete(project, "boundary", At(-2), new[] { boundary }), Is.True);
                    Assert.That(UPilotOutputRetention.Complete(project, "current", At(-30), new[] { current }), Is.True);
                    Assert.That(UPilotOutputRetention.Complete(project, "snapshot", At(-20), new[] { image }), Is.True);
                    Assert.That(UPilotOutputRetention.Complete(project, "recent", At(0), new[] { recent }, new[] { Path.Combine(image, "evidence.txt") }), Is.True);
                    var result = UPilotOutputRetention.Sweep(project, today.AddHours(23), 3, new[] { current }, UPilotOutputPaths.ExpirableRoots);
                    Assert.That(result.Errors, Is.Zero); Assert.That(result.Deleted, Is.EqualTo(1));
                    Assert.That(Directory.Exists(expired), Is.False);
                    foreach (var path in new[] { boundary, current, unknown, image, recent }) Assert.That(Directory.Exists(path), Is.True, path);
                    result = UPilotOutputRetention.Sweep(project, today.AddDays(4), 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                    Assert.That(result.Errors, Is.Zero);
                    foreach (var path in new[] { boundary, current, image, recent }) Assert.That(Directory.Exists(path), Is.False, path);
                    Assert.That(Directory.Exists(unknown), Is.True);
                    Assert.That(Directory.Exists(workspace), Is.True);
                }
                finally { Directory.Delete(project, true); }
            });
        }

        [Test]
        public async Task RetentionReaderAllowsAtomicReplacementWithoutChangingItsSnapshot()
        {
            await RunRetentionDiskTest(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-replace-" + Guid.NewGuid().ToString("N"));
                string output = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports + "/completed", project);
                Directory.CreateDirectory(output);
                try
                {
                    var now = DateTimeOffset.Now;
                    long old = now.AddDays(-10).ToUnixTimeMilliseconds();
                    long recent = now.ToUnixTimeMilliseconds();
                    Assert.That(UPilotOutputRetention.Complete(project, "reader-replace", old, new[] { output }), Is.True);
                    string marker = Directory.GetFiles(UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project), "*.json").Single();
                    // Keep the actual production reader open across a concurrent writer's
                    // atomic publish. No scheduling delays or probabilistic thread race.
                    using (var reader = OpenRetentionReader(marker))
                    {
                        Assert.That(UPilotOutputRetention.Complete(project, "reader-replace", recent, new[] { output }), Is.True);
                        var held = (UPilotOutputRetention.Record)new DataContractJsonSerializer(typeof(UPilotOutputRetention.Record)).ReadObject(reader);
                        Assert.That(held.completedAtUtcMs, Is.EqualTo(old));
                        var sweep = UPilotOutputRetention.Sweep(project, now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                        Assert.That(sweep.Errors, Is.Zero);
                        Assert.That(sweep.Deleted, Is.Zero);
                        Assert.That(Directory.Exists(output), Is.True);
                    }
                    using var current = File.OpenRead(marker);
                    var record = (UPilotOutputRetention.Record)new DataContractJsonSerializer(typeof(UPilotOutputRetention.Record)).ReadObject(current);
                    Assert.That(record.completedAtUtcMs, Is.EqualTo(recent));
                }
                finally { Directory.Delete(project, true); }
            });
        }

        [Test]
        public async Task CanceledSweepPreservesInventoryForNextPass()
        {
            await RunRetentionDiskTest(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-cancel-" + Guid.NewGuid().ToString("N"));
                string output = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports + "/completed", project);
                Directory.CreateDirectory(output);
                try
                {
                    using var stop = new System.Threading.CancellationTokenSource();
                    var now = DateTimeOffset.Now;
                    Assert.IsTrue(UPilotOutputRetention.Complete(project, "cancel", now.AddDays(-10).ToUnixTimeMilliseconds(), new[] { output }));
                    string marker = Directory.GetFiles(UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project), "*.json").Single();
                    IEnumerable<string> DuringSweep()
                    {
                        stop.Cancel();
                        yield break;
                    }
                    var canceled = Assert.Throws<OperationCanceledException>(() =>
                        UPilotOutputRetention.Sweep(project, now, 3, DuringSweep(), UPilotOutputPaths.ExpirableRoots, 10, stop.Token));
                    Assert.AreEqual(stop.Token, canceled.CancellationToken);
                    Assert.IsTrue(Directory.Exists(output) && File.Exists(marker));
                    var retry = UPilotOutputRetention.Sweep(project, now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                    Assert.AreEqual(1, retry.Deleted);
                    Assert.IsFalse(Directory.Exists(output) || File.Exists(marker));
                }
                finally { Directory.Delete(project, true); }
            });
        }

        [Test]
        public async Task RetentionReaderAllowsExpiryWhileItsSnapshotIsOpen()
        {
            await RunRetentionDiskTest(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-reader-" + Guid.NewGuid().ToString("N"));
                string output = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports + "/completed", project);
                Directory.CreateDirectory(output);
                try
                {
                    var now = DateTimeOffset.Now;
                    Assert.That(UPilotOutputRetention.Complete(project, "reader-expiry", now.AddDays(-10).ToUnixTimeMilliseconds(), new[] { output }), Is.True);
                    string marker = Directory.GetFiles(UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project), "*.json").Single();
                    using (var reader = OpenRetentionReader(marker))
                    {
                        var sweep = UPilotOutputRetention.Sweep(project, now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                        Assert.That(sweep.Errors, Is.Zero);
                        Assert.That(sweep.Deleted, Is.EqualTo(1));
                        Assert.That(Directory.Exists(output), Is.False);
                        var held = (UPilotOutputRetention.Record)new DataContractJsonSerializer(typeof(UPilotOutputRetention.Record)).ReadObject(reader);
                        Assert.That(held.owner, Is.EqualTo("reader-expiry"));
                    }
                    Assert.That(File.Exists(marker), Is.False);
                    var repeat = UPilotOutputRetention.Sweep(project, now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                    Assert.That(repeat.Errors, Is.Zero);
                    Assert.That(repeat.Deleted, Is.Zero);
                }
                finally { Directory.Delete(project, true); }
            });
        }

        [Test]
        public async Task InvalidRetentionRecordReleasesReaderAndPreservesOutputs()
        {
            await RunRetentionDiskTest(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-invalid-" + Guid.NewGuid().ToString("N"));
                string output = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports + "/completed", project);
                Directory.CreateDirectory(output);
                var failures = new List<Exception>(); var previous = UPilotOutputRetention.ReportFailure;
                UPilotOutputRetention.ReportFailure = (operation, error) => {
                    if (operation.Contains(project)) failures.Add(error);
                    else previous?.Invoke(operation, error);
                };
                try
                {
                    var now = DateTimeOffset.Now;
                    Assert.That(UPilotOutputRetention.Complete(project, "invalid-reader", now.AddDays(-10).ToUnixTimeMilliseconds(), new[] { output }), Is.True);
                    string marker = Directory.GetFiles(UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project), "*.json").Single();
                    File.WriteAllText(marker, "{invalid");
                    var sweep = UPilotOutputRetention.Sweep(project, now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                    Assert.That(sweep.Errors, Is.EqualTo(1));
                    Assert.That(sweep.Deleted, Is.Zero);
                    Assert.That(failures, Has.Count.EqualTo(1));
                    Assert.That(Directory.Exists(output), Is.True);
                    Assert.That(File.ReadAllText(marker), Is.EqualTo("{invalid"));
                    using var exclusive = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    Assert.That(exclusive.CanWrite, Is.True, "A failed record read must release its file handle.");
                }
                finally { UPilotOutputRetention.ReportFailure = previous; Directory.Delete(project, true); }
            });
        }

        private static FileStream OpenRetentionReader(string marker)
        {
            var open = typeof(UPilotOutputRetention).GetMethod("OpenRecord", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(open, Is.Not.Null);
            return (FileStream)open.Invoke(null, new object[] { marker });
        }

        private static async Task RunRetentionDiskTest(Action test)
        {
            try { await Task.Run(test); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected retention test cancellation: " + error); }
        }

        [Test]
        public async Task FixedFilesRequireMatchingBytesAndUnsafeInventoriesArePreserved()
        {
            await Task.Run(() => {
                string project = Path.Combine(Path.GetTempPath(), "upilot-retention-guards-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(project);
                var failures = new List<Exception>(); var previous = UPilotOutputRetention.ReportFailure;
                UPilotOutputRetention.ReportFailure = (_, error) => failures.Add(error);
                try
                {
                    long old = DateTimeOffset.Now.AddDays(-10).ToUnixTimeMilliseconds();
                    string path = UPilotOutputPaths.Resolve(UPilotOutputPaths.QuickDebugObjectDump, project);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, "original");
                    Assert.That(UPilotOutputRetention.Complete(project, "fixed", old, files: new[] { path }), Is.True);
                    File.WriteAllText(path, "new pending output");
                    var result = UPilotOutputRetention.Sweep(project, DateTimeOffset.Now, 3, Array.Empty<string>(), UPilotOutputPaths.ExpirableRoots);
                    Assert.That(result.Errors, Is.Zero); Assert.That(result.Protected, Is.EqualTo(1));
                    Assert.That(File.ReadAllText(path), Is.EqualTo("new pending output"));
                    Assert.That(UPilotOutputRetention.Complete(project, "category", old, new[] { UPilotOutputPaths.FlowReports }), Is.False);
                    string outside = Path.Combine(project, "Library", "must-stay.json");
                    Assert.That(UPilotOutputRetention.Complete(project, "state", old, files: new[] { outside }), Is.False);
                    Assert.That(failures, Has.Count.EqualTo(1));
                    Assert.Throws<ArgumentException>(() => UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, "relative"));
                }
                finally { UPilotOutputRetention.ReportFailure = previous; Directory.Delete(project, true); }
            });
        }
    }
}
