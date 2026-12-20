using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class DarwinProcessEvidenceTests
{
    [Test]
    public void PreservesArgvBoundariesAndStopsBeforeEnvironment()
    {
        var data = BitConverter.GetBytes(4)
            .Concat(Encoding.UTF8.GetBytes("/path\0\0/bin/program\0two words\0\0末尾\0SECRET=value\0")).ToArray();
        Assert.That(DarwinProcessEvidence.ParseArguments(data, data.Length),
            Is.EqualTo(new[] { "/bin/program", "two words", "", "末尾" }));
        Assert.Throws<InvalidDataException>(() => DarwinProcessEvidence.ParseArguments(data, 18));
    }

    [Test]
    public void ConvertsKernelMicrosecondsWithCheckedDotNetEpoch()
    {
        Assert.That(DarwinProcessEvidence.CreatedAtTicks(1, 999999), Is.EqualTo(621355968019999990));
        Assert.Throws<InvalidDataException>(() => DarwinProcessEvidence.CreatedAtTicks(1, 1000000));
        Assert.Throws<OverflowException>(() => DarwinProcessEvidence.CreatedAtTicks(long.MaxValue, 0));
    }

    [Test]
    public async Task ObservesOwnedChildIdentityArgvListenersThenExit()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) Assert.Ignore("Requires Darwin libproc.");
        var budget = MonotonicProbeBudget.FromUtcDeadline(0, 20000);
        var python = Environment.GetEnvironmentVariable("UPILOT_TEST_VERIFIER_PYTHON") ?? "/usr/bin/python3";
        var info = new ProcessStartInfo(python) { UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true };
        string script = "import socket,sys\n" +
            "s4=socket.socket();s4.bind(('127.0.0.1',0));s4.listen()\n" +
            "s6=socket.socket(socket.AF_INET6);s6.bind(('::1',0));s6.listen()\n" +
            "u=socket.socket(socket.AF_INET,socket.SOCK_DGRAM);u.bind(('127.0.0.1',0))\n" +
            "print(s4.getsockname()[1],s6.getsockname()[1],u.getsockname()[1],flush=True)\n" +
            "sys.stdin.read()";
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("中文 \"argv\"");
        info.ArgumentList.Add("");
        using var child = Process.Start(info);
        try
        {
            var ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(budget.RemainingMilliseconds()));
            Assert.That(ready, Is.Not.Null);
            var ports = ready.Split(' ').Select(int.Parse).ToArray();
            Assert.That(DarwinProcessEvidence.ListUserProcesses(budget), Does.Contain(child.Id));
            Assert.That(DarwinProcessEvidence.ReadName(child.Id), Is.Not.Empty);
            var first = DarwinProcessEvidence.ReadIdentity(child.Id);
            Assert.That(first.alive, Is.True);
            Assert.That(first.parentPid, Is.EqualTo(Environment.ProcessId));
            Assert.That(first.createdAt, Is.GreaterThan(DateTime.UnixEpoch.Ticks));
            Assert.That(DarwinProcessEvidence.ReadCreatedAt(child.Id), Is.EqualTo(first.createdAt));
            Assert.That(Path.IsPathRooted(first.executable), Is.True);
            var args = DarwinProcessEvidence.ReadArguments(child.Id);
            Assert.That(args.Skip(1), Is.EqualTo(new[] { "-c", script, "中文 \"argv\"", "" }));
            var listeners = DarwinProcessEvidence.ReadListeningPorts(child.Id, budget);
            Assert.That(listeners, Does.Contain(ports[0]));
            Assert.That(listeners, Does.Contain(ports[1]));
            if (ports[2] != ports[0] && ports[2] != ports[1]) Assert.That(listeners, Does.Not.Contain(ports[2]));
            Assert.That(DarwinProcessEvidence.ReadIdentity(child.Id).createdAt, Is.EqualTo(first.createdAt));
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(budget.RemainingMilliseconds()));
        }
        Assert.That(child.ExitCode, Is.Zero);
        Assert.That(DarwinProcessEvidence.ReadIdentity(child.Id).alive, Is.False);
    }
}
