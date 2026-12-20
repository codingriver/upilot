// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotMacDistributionIntegrationTests
    {
        private static string Manifest(string downloads) =>
            "{\"upmVersion\":\"0.3.76\",\"serverVersion\":\"0.3.76\",\"protocolVersion\":\"1\"," +
            "\"channel\":\"release\",\"commitSha\":\"abc\",\"downloads\":[" + downloads + "]}";

        private static string Download(string platform, string arch, string extra = "") =>
            "{\"platform\":\"" + platform + "\",\"architecture\":\"" + arch +
            "\",\"url\":\"https://example.invalid/server\",\"sha256\":\"" + new string('a', 64) +
            "\",\"sizeBytes\":123,\"fileName\":\"server.zip\"" + extra + "}";

        private const string MacFields = ",\"format\":\"zip-directory-v1\",\"minOsVersion\":\"15.0\"";

        [Test]
        public void ManifestSelectsExactMacArchitectureAndRetainsLegacyWindowsFormat()
        {
            var parsed = UPilotServerRuntimeService.ParseAuthenticatedManifest(Manifest(
                Download("windows", "x64") + "," + Download("macos", "arm64", MacFields) + "," +
                Download("darwin", "x86_64", MacFields)));
            var arm = UPilotServerRuntimeService.PickDownloadForPlatform(parsed, "macos", "arm64");
            var intel = UPilotServerRuntimeService.PickDownloadForPlatform(parsed, "macos", "x64");
            var windows = UPilotServerRuntimeService.PickDownloadForPlatform(parsed, "windows", "x64");
            Assert.That(arm.Architecture, Is.EqualTo("arm64"));
            Assert.That(arm.Format, Is.EqualTo("zip-directory-v1"));
            Assert.That(arm.MinOsVersion, Is.EqualTo("15.0"));
            Assert.That(intel.Platform, Is.EqualTo("darwin"));
            Assert.That(windows.Platform, Is.EqualTo("windows"), "darwin must never match the win substring");
            Assert.That(windows.Format, Is.Empty);
            Assert.That(UPilotServerRuntimeService.PickDownloadForPlatform(parsed, "macos", "arm"), Is.Null);
        }

        [TestCase("", "x64", "")]
        [TestCase("windows", "", "")]
        [TestCase("not-windows", "x64", "")]
        [TestCase("linux", "x64", "")]
        [TestCase("windows", "arm64", "")]
        [TestCase("macos", "universal2", MacFields)]
        [TestCase("macos", "arm64", "")]
        [TestCase("macos", "arm64", ",\"format\":\"exe\",\"minOsVersion\":\"15.0\"")]
        [TestCase("macos", "arm64", ",\"format\":\"zip-directory-v1\",\"minOsVersion\":\"invalid\"")]
        [TestCase("macos", "arm64", ",\"format\":\"zip-directory-v1\",\"minOsVersion\":\"14.0\"")]
        public void ManifestRejectsUnknownOrIncompleteTargets(string platform, string arch, string extra)
        {
            Assert.Throws<UPilotGitHubRequestException>(() => UPilotServerRuntimeService.ParseAuthenticatedManifest(
                Manifest(Download(platform, arch, extra))));
        }

        [Test]
        public void ManifestRejectsDuplicateAliasesAndMalformedFields()
        {
            Assert.Throws<UPilotGitHubRequestException>(() => UPilotServerRuntimeService.ParseAuthenticatedManifest(Manifest(
                Download("macos", "arm64", MacFields) + "," + Download("darwin", "aarch64", MacFields))));
            var valid = Manifest(Download("macos", "arm64", MacFields));
            foreach (var bad in new[] {
                valid.Replace("\"sizeBytes\":123", "\"sizeBytes\":\"123\""),
                valid.Replace("\"sizeBytes\":123", "\"sizeBytes\":1.5"),
                valid.Replace("\"platform\":\"macos\"", "\"platform\":\"macos\",\"platform\":\"windows\""),
                valid.Replace("\"downloads\":[", "\"downloads\":{\"items\":[").Replace("]}", "]}}"),
            })
                Assert.Throws<UPilotGitHubRequestException>(() => UPilotServerRuntimeService.ParseAuthenticatedManifest(bad));
        }

        [Test]
        public void ManifestDoesNotTreatUnrelatedNestedUrlAsDownload()
        {
            var json = Manifest(Download("windows", "x64"));
            json = json.Substring(0, json.Length - 1) + ",\"notes\":{" +
                "\"platform\":\"macos\",\"url\":\"https://example.invalid/notes\"}}";
            var parsed = UPilotServerRuntimeService.ParseAuthenticatedManifest(json);
            Assert.That(parsed.Downloads.Count, Is.EqualTo(1));
        }

        [Test]
        public void DownloadSnapshotKeepsDistributionAndWorkerSeparate()
        {
            var source = new UPilotDownloadState { TargetPath = "distribution.zip", WorkerPath = "cache/worker" };
            var snapshot = UPilotDownloadHelper.CloneDownloadState(source);
            source.WorkerPath = "changed";
            Assert.That(snapshot.TargetPath, Is.EqualTo("distribution.zip"));
            Assert.That(snapshot.WorkerPath, Is.EqualTo("cache/worker"));
        }

        [Test]
        public async Task LaunchSpecExecutesOnlyPreparedWorkerUnderOriginalBudget()
        {
            await Task.Run(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "upilot-mac-launch-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    var archive = Path.Combine(root, "server.zip");
                    var worker = Path.Combine(root, "upilot-mcp-server");
                    File.WriteAllText(archive, "test archive placeholder");
                    File.WriteAllText(worker, "test worker placeholder");
                    var budget = MonotonicProbeBudget.FromUtcDeadline(0, 30000);
                    var calls = 0;
                    var spec = ServerLaunchSpec.Create(UPilotServerRuntimeMode.StandaloneExe, "", "", archive,
                        root, "", 8011, 8012, "INFO", "release", "ManagedExe", budget,
                        (distribution, received) => {
                            calls++;
                            Assert.That(distribution, Is.EqualTo(archive));
                            Assert.That(received.DeadlineMs, Is.EqualTo(budget.DeadlineMs));
                            return worker;
                        });
                    Assert.That(calls, Is.EqualTo(1));
                    Assert.That(spec.distributionExecutablePath, Is.EqualTo(archive));
                    Assert.That(spec.expectedEntry, Is.EqualTo(worker));
                    Assert.That(spec.serviceExecutablePaths, Is.EqualTo(new[] { worker }));
                    Assert.That(spec.StartInfo().FileName, Is.EqualTo(worker));
                }
                finally { Directory.Delete(root, true); }
            });
        }

        [Test]
        public async Task ManagedPreparationRejectsWrongHashBeforeAnyPreparation()
        {
            await Task.Run(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "upilot-mac-download-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    var path = Path.Combine(root, "server.zip");
                    File.WriteAllText(path, "untrusted archive");
                    var calls = 0;
                    Assert.Throws<UPilotServerPreparationException>(() =>
                        UPilotServerRuntimeService.PrepareVerifiedManagedDistribution(path, new FileInfo(path).Length,
                            new string('0', 64), MonotonicProbeBudget.FromUtcDeadline(0, 30000),
                            prepare: (distribution, budget, token) => { calls++; return "worker"; }));
                    Assert.That(calls, Is.Zero);
                    Assert.That(File.ReadAllText(path), Is.EqualTo("untrusted archive"));
                }
                finally { Directory.Delete(root, true); }
            });
        }
    }
}
