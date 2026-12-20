using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacCandidateArtifactTests
{
    [Test]
    public async Task SameRunFinalZipInstallsThroughProductionCSharpAndRunsFullProtocolVerifier()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) Assert.Ignore("Final Mac worker executes only on a macOS Actions runner.");
        var archive = Environment.GetEnvironmentVariable("UPILOT_TEST_MAC_ARCHIVE");
        if (string.IsNullOrEmpty(archive) && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Assert.Ignore("No final candidate archive supplied for this local run.");
        archive = Path.GetFullPath(Required("UPILOT_TEST_MAC_ARCHIVE"));
        var manifestPath = Path.GetFullPath(Required("UPILOT_TEST_MAC_MANIFEST"));
        var commit = Required("UPILOT_TEST_MAC_COMMIT");
        var python = Required("UPILOT_TEST_VERIFIER_PYTHON");
        var output = Path.GetFullPath(Required("UPILOT_TEST_VERIFIER_OUTPUT"));
        Directory.CreateDirectory(output);
        using var owned = new BundleFixture();
        var budget = MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + 480000);
        var metadata = UPilotMacServerBundle.ReadMetadata(archive, budget);
        var manifest = JObject.Parse(File.ReadAllText(manifestPath));
        Assert.That(metadata.commitSha, Is.EqualTo(commit));
        Assert.That((string)manifest["commitSha"], Is.EqualTo(commit));
        Assert.That(metadata.serverVersion, Is.EqualTo((string)manifest["serverVersion"]));
        Assert.That(metadata.upmVersion, Is.EqualTo(metadata.serverVersion));
        var downloads = ((JArray)manifest["downloads"]).OfType<JObject>()
            .Where(x => (string)x["platform"] == "macos" && (string)x["architecture"] == metadata.architecture).ToArray();
        Assert.That(downloads, Has.Length.EqualTo(1));
        Assert.That((string)downloads[0]["sha256"], Is.EqualTo(metadata.archiveSha256));
        Assert.That((string)downloads[0]["fileName"], Is.EqualTo(Path.GetFileName(archive)));
        Assert.That((long)downloads[0]["sizeBytes"], Is.EqualTo(new FileInfo(archive).Length));
        Assert.That(File.ReadAllText(archive + ".sha256"), Is.EqualTo(metadata.archiveSha256 + "  " + Path.GetFileName(archive) + "\n"));
        Directory.CreateDirectory(owned.HomePath);
        var options = new UPilotMacServerBundle.Options
        {
            HomeDirectory = owned.HomePath, ExpectedArchitecture = metadata.architecture,
            ExpectedArchiveSha256 = (string)downloads[0]["sha256"]
        };
        Assert.Throws<FileNotFoundException>(() => UPilotMacServerBundle.ResolveExistingEntry(archive, budget, options));
        Assert.That(Directory.GetFileSystemEntries(owned.HomePath), Is.Empty);
        var worker = await Task.Run(() => UPilotMacServerBundle.Prepare(archive, budget, default, options));
        Assert.That(worker, Does.StartWith(owned.HomePath));
        var cold = MacBundleInstallationTests.Snapshot(owned.HomePath);
        var warm = await Task.Run(() => UPilotMacServerBundle.Prepare(archive, budget, default, options));
        Assert.That(warm, Is.EqualTo(worker));
        Assert.That(MacBundleInstallationTests.Snapshot(owned.HomePath), Is.EqualTo(cold));
        var env = new Dictionary<string, string> { ["HOME"] = owned.HomePath, ["TMPDIR"] = owned.DirectoryPath, ["PYINSTALLER_RESET_ENVIRONMENT"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1" };
        var version = await MacBundleInstallationTests.RunOwnedProcess(worker, new[] { "--version" }, budget, env, Path.Combine(output, "csharp-worker-version.log"));
        Assert.That(version.Trim(), Is.EqualTo(metadata.versionOutput));
        var verifier = Path.Combine(RepositoryRoot(), "upilotserver~", "deploy", "verify_macos_runtime.py");
        await MacBundleInstallationTests.RunOwnedProcess(python, new[]
        {
            verifier, "--archive", archive, "--manifest", manifestPath, "--architecture", metadata.architecture,
            "--commit", commit, "--output-dir", output, "--prepared-worker", worker
        }, budget, env, Path.Combine(output, "csharp-prepared-runtime.log"));
        Assert.That(MacBundleInstallationTests.Snapshot(owned.HomePath), Is.EqualTo(cold), "Runtime must not mutate the installed bundle.");
        File.WriteAllText(worker, "intentional corruption of this test's private cache only");
        var corrupt = MacBundleInstallationTests.Snapshot(owned.HomePath);
        await MacBundleInstallationTests.ExpectFailure<InvalidDataException>(
            Task.Run(() => UPilotMacServerBundle.Prepare(archive, budget, default, options)), budget);
        Assert.That(MacBundleInstallationTests.Snapshot(owned.HomePath), Is.EqualTo(corrupt));
        File.WriteAllText(Path.Combine(output, "csharp-installation.json"), new JObject
        {
            ["status"] = "passed", ["sourceCommit"] = commit, ["archiveSha256"] = metadata.archiveSha256,
            ["architecture"] = metadata.architecture, ["serverVersion"] = metadata.serverVersion,
            ["installer"] = "linked_production_UPilotMacServerBundle", ["coldInstall"] = true,
            ["warmCacheUnchanged"] = true, ["corruptCacheRejectedAndPreserved"] = true,
            ["fullRuntimeVerifierExitCode"] = 0, ["bridge"] = "simulated", ["unityAcceptance"] = "not_run",
            ["signing"] = "ad-hoc", ["notarization"] = "not_run",
            ["githubRunId"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            ["githubRunAttempt"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT")
        }.ToString(Formatting.Indented));
    }

    internal static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.That(value, Is.Not.Null.And.Not.Empty, "Required isolated Actions input: " + name);
        return value;
    }

    internal static string RepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current != null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "upilotserver~", "deploy", "verify_macos_runtime.py"))) return current.FullName;
        throw new DirectoryNotFoundException("Could not locate repository relative to the test assembly.");
    }
}
