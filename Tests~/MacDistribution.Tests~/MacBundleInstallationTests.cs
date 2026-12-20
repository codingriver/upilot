using System.Diagnostics;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacBundleInstallationTests
{
    private static MonotonicProbeBudget Budget(int milliseconds = 20000) => MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + milliseconds);
    private static void RequireMac() { if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) Assert.Ignore("Actual POSIX installation requires a macOS runner; portable archive checks run separately."); }
    private static UPilotMacServerBundle.Options Options(BundleFixture input)
    {
        // An OS user home already exists in production. This private equivalent
        // is fixture setup; read-only resolution must not create its cache tree.
        Directory.CreateDirectory(input.HomePath);
        return new UPilotMacServerBundle.Options
        {
            HomeDirectory = input.HomePath, ExpectedArchitecture = (string)input.Metadata["architecture"],
            VerifyWorker = (worker, metadata, budget, token) =>
            {
                token.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("fixture verification deadline");
                Assert.That(File.Exists(worker), Is.True);
            }
        };
    }

    [Test]
    public void ResolveMissingIsReadOnlyAndDoesNotCreateCache()
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var options = Options(input);
        var before = Snapshot(input.HomePath);
        Assert.Throws<FileNotFoundException>(() => UPilotMacServerBundle.ResolveExistingEntry(input.ArchivePath, Budget(), options));
        Assert.That(Snapshot(input.HomePath), Is.EqualTo(before));
        Assert.That(Directory.Exists(input.CachePath), Is.False);
    }

    [Test]
    public async Task ColdInstallAndWarmReusePreserveBytesTimestampsModesAndLinks()
    {
        RequireMac();
        using var input = new BundleFixture(links: true);
        input.Write();
        var budget = Budget();
        var options = Options(input);
        var cold = await Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options));
        var root = Path.GetDirectoryName(cold);
        Assert.That(File.ReadAllText(Path.Combine(root, "alias", "data.txt")), Is.EqualTo("immutable fixture payload"));
        Assert.That(new FileInfo(Path.Combine(root, "_internal", "link")).LinkTarget, Is.EqualTo("data.txt"));
        Assert.That((await RunOwnedProcess("/usr/bin/stat", new[] { "-f", "%Lp", cold }, budget)).Trim(), Is.EqualTo("755"));
        Assert.That((await RunOwnedProcess("/usr/bin/stat", new[] { "-f", "%Lp", Path.Combine(root, "_internal", "data.txt") }, budget)).Trim(), Is.EqualTo("644"));
        var before = Snapshot(input.HomePath);
        var warm = await Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options));
        Assert.That(warm, Is.EqualTo(cold));
        Assert.That(Snapshot(input.HomePath), Is.EqualTo(before));
        Assert.That(UPilotMacServerBundle.ResolveExistingEntry(input.ArchivePath, budget, options), Is.EqualTo(cold));
    }

    [Test]
    public async Task CorruptPublishedCacheIsRejectedAndPreserved()
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var budget = Budget();
        var options = Options(input);
        var worker = await Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options));
        File.WriteAllText(worker, "corrupted cache must survive diagnosis");
        var before = Snapshot(input.HomePath);
        await ExpectFailure<InvalidDataException>(Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options)), budget);
        Assert.That(Snapshot(input.HomePath), Is.EqualTo(before));
    }

    [Test]
    public async Task CacheAncestorSymlinkCannotRedirectInstallationOrCleanup()
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var options = Options(input);
        var external = Path.Combine(input.DirectoryPath, "separate sentinel directory");
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "keep.txt"), "separate owned fixture; installer must not touch");
        Directory.CreateSymbolicLink(Path.Combine(input.HomePath, "Library"), external);
        var before = Snapshot(external);
        var budget = Budget();
        await ExpectFailure<InvalidDataException>(Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options)), budget);
        Assert.That(Snapshot(external), Is.EqualTo(before));
        Assert.That(new DirectoryInfo(Path.Combine(input.HomePath, "Library")).LinkTarget, Is.EqualTo(external));
    }

    [Test]
    public async Task AcceptedArchiveDigestMismatchCannotCreateCache()
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var options = Options(input);
        options.ExpectedArchiveSha256 = new string('0', 64);
        var budget = Budget();
        await ExpectFailure<InvalidDataException>(Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options)), budget);
        Assert.That(Directory.GetFileSystemEntries(input.HomePath), Is.Empty);
    }

    [Test]
    public async Task ConcurrentPreparePublishesOneDirectoryAndBothCallersVerifyIt()
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var budget = Budget();
        var options = Options(input);
        using var gate = new ManualResetEventSlim(false);
        var started = NewSignal();
        var secondVerifying = NewSignal();
        int verifications = 0;
        options.VerifyWorker = (worker, metadata, original, token) =>
        {
            if (Interlocked.Increment(ref verifications) == 2) secondVerifying.TrySetResult(true);
            started.TrySetResult(true);
            if (!gate.Wait(original.RemainingMilliseconds(), token)) throw new TimeoutException("controlled verification gate");
        };
        Task<string> first = null, second = null;
        try
        {
            first = Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options));
            await Observe(started.Task, budget);
            Assert.That(first.IsCompleted, Is.False);
            second = Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, budget, default, options));
            await Observe(secondVerifying.Task, budget);
            Assert.That(second.IsCompleted, Is.False);
            gate.Set();
            await Observe(Task.WhenAll(first, second), budget);
            Assert.That(await first, Is.EqualTo(await second));
            Assert.That(verifications, Is.EqualTo(3), "Both private staging trees and the published winner must be verified.");
            Assert.That(Directory.EnumerateDirectories(input.CachePath, "*", SearchOption.AllDirectories).Any(x => Path.GetFileName(x).Contains("staging", StringComparison.OrdinalIgnoreCase)), Is.False);
        }
        finally { gate.Set(); input.PreserveForDiagnosis = !await CleanupTasks(budget, first, second); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SuspendedPreparationHonorsCancellationOrOriginalDeadlineAndCleansOnlyOwnedStaging(bool expire)
    {
        RequireMac();
        using var input = new BundleFixture();
        input.Write();
        var observation = Budget();
        long clock = 100;
        var operationBudget = MonotonicProbeBudget.FromDeadline(10000, () => Interlocked.Read(ref clock));
        var options = Options(input);
        Directory.CreateDirectory(input.HomePath);
        var sentinel = Path.Combine(input.HomePath, "unrelated-do-not-delete.txt");
        File.WriteAllText(sentinel, "untouched");
        using var cancellation = new CancellationTokenSource();
        using var gate = new ManualResetEventSlim(false);
        var started = NewSignal();
        options.VerifyWorker = (worker, metadata, original, token) =>
        {
            Assert.That(original.DeadlineMs, Is.EqualTo(operationBudget.DeadlineMs));
            started.TrySetResult(true);
            if (!gate.Wait(observation.RemainingMilliseconds(), token)) throw new TimeoutException("test observation expired");
        };
        Task<string> operation = null;
        try
        {
            operation = Task.Run(() => UPilotMacServerBundle.Prepare(input.ArchivePath, operationBudget, cancellation.Token, options));
            await Observe(started.Task, observation);
            Assert.That(operation.IsCompleted, Is.False, "Production Prepare must actually be suspended before cancellation/deadline change.");
            if (expire) { Interlocked.Exchange(ref clock, 10001); gate.Set(); }
            else cancellation.Cancel();
            if (expire) await ExpectFailure<TimeoutException>(operation, observation);
            else await ExpectFailure<OperationCanceledException>(operation, observation);
            Assert.That(operationBudget.DeadlineMs, Is.EqualTo(10000));
            Assert.That(File.ReadAllText(sentinel), Is.EqualTo("untouched"));
            Assert.That(Directory.Exists(input.CachePath) ? Directory.GetFiles(input.CachePath, "*", SearchOption.AllDirectories) : Array.Empty<string>(), Is.Empty);
        }
        finally { cancellation.Cancel(); gate.Set(); input.PreserveForDiagnosis = !await CleanupTasks(observation, operation); }
    }

    internal static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static async Task Observe(Task task, MonotonicProbeBudget budget)
    {
        await Task.WhenAny(task, Task.Delay(budget.RemainingMilliseconds()));
        Assert.That(task.IsCompleted, Is.True, "Fixed observation deadline expired; work termination is unverified.");
    }
    internal static async Task ExpectFailure<T>(Task task, MonotonicProbeBudget budget) where T : Exception
    {
        await Observe(task, budget);
        T failure = null;
        try { await task; }
        catch (T exception) { failure = exception; }
        catch (OperationCanceledException exception) { Assert.Fail("Unexpected cancellation: " + exception); }
        Assert.That(failure, Is.Not.Null, "Expected " + typeof(T).Name);
    }
    private static async Task<bool> CleanupTasks(MonotonicProbeBudget budget, params Task[] tasks)
    {
        var terminated = true;
        foreach (var task in tasks.Where(x => x != null))
        {
            await Task.WhenAny(task, Task.Delay(budget.RemainingMilliseconds()));
            if (!task.IsCompleted)
            {
                _ = task.ContinueWith(x => { _ = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                TestContext.Error.WriteLine("Cleanup deadline expired; owned task termination remains unverified. Private fixture directory retained.");
                terminated = false;
                continue;
            }
            try { await task; } catch (Exception error) { TestContext.Progress.WriteLine("Observed owned task completion during cleanup: " + error.GetType().Name); }
        }
        return terminated;
    }

    internal static string[] Snapshot(string root) => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path =>
        {
            var info = new FileInfo(path);
            var link = info.LinkTarget;
            return Path.GetRelativePath(root, path) + "|" + (link != null ? "link:" + link : Directory.Exists(path) ? "directory" : BundleFixture.HashFile(path)) + "|" + File.GetLastWriteTimeUtc(path).Ticks;
        }).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    internal static async Task<string> RunOwnedProcess(string executable, IEnumerable<string> arguments, MonotonicProbeBudget budget,
        IReadOnlyDictionary<string, string> environment = null, string outputLog = null)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment != null)
        {
            foreach (var key in start.Environment.Keys.Where(x => x.StartsWith("UPILOT_", StringComparison.Ordinal)
                || x.StartsWith("PYTHON", StringComparison.Ordinal) || x.StartsWith("DYLD_", StringComparison.Ordinal)
                || x.StartsWith("CONDA_", StringComparison.Ordinal) || x is "VIRTUAL_ENV" or "LD_LIBRARY_PATH").ToArray())
                start.Environment.Remove(key);
            foreach (var item in environment) start.Environment[item.Key] = item.Value;
        }
        using var process = new Process { StartInfo = start };
        Assert.That(process.Start(), Is.True);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExitAsync();
        Exception primary = null;
        try
        {
            await Observe(Task.WhenAll(exited, stdout, stderr), budget);
            var output = await stdout;
            var error = await stderr;
            if (outputLog != null) File.WriteAllText(outputLog, output + "\n" + error);
            Assert.That(process.ExitCode, Is.Zero, "Owned process failed: " + executable + "\n" + output + "\n" + error);
            return output;
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(); // This exact Process object was started by this test.
                    await Task.WhenAny(exited, Task.Delay(budget.RemainingMilliseconds()));
                    if (!process.HasExited) throw new TimeoutException("Owned process cleanup unverified after fixed deadline.");
                }
            }
            catch (Exception cleanup) when (primary != null) { TestContext.Error.WriteLine("Secondary process cleanup failure: " + cleanup); }
        }
    }
}
