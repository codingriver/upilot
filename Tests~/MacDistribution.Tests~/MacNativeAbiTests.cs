using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacNativeAbiTests
{
    [Test]
    public void ProductionStatLayoutMatchesActualRunnerSdkCProbe()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) Assert.Ignore("Darwin ABI requires actual macOS SDK and runner.");
        var path = Environment.GetEnvironmentVariable("UPILOT_TEST_MAC_ABI");
        if (string.IsNullOrEmpty(path) && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Assert.Ignore("No native C preflight evidence supplied.");
        path = Path.GetFullPath(MacCandidateArtifactTests.Required("UPILOT_TEST_MAC_ABI"));
        var report = JObject.Parse(File.ReadAllText(path));
        Assert.That((string)report["status"], Is.EqualTo("passed"));
        Assert.That((string)report["commitSha"], Is.EqualTo(MacCandidateArtifactTests.Required("UPILOT_TEST_MAC_COMMIT")));
        var abi = report["nativeAbi"];
        Assert.That((int)abi["tcpGenerationSize"], Is.EqualTo(MacServerStopControl.GenerationSize));
        Assert.That((int)abi["tcpPcb64Size"], Is.EqualTo(MacServerStopControl.TcpPcb64Size));
        Assert.That((int)abi["tcpPcb64PortOffset"], Is.EqualTo(MacServerStopControl.LocalPortOffset));
        Assert.That((int)abi["tcpPcb64StateOffset"], Is.EqualTo(MacServerStopControl.StateOffset));
        Assert.That((int)abi["bsdInfoSize"], Is.EqualTo(DarwinProcessEvidence.BsdSize));
        Assert.That((int)abi["fdInfoSize"], Is.EqualTo(DarwinProcessEvidence.FdSize));
        Assert.That((int)abi["socketFdInfoSize"], Is.EqualTo(DarwinProcessEvidence.SocketSize));
        Assert.That((int)abi["startSecondsOffset"], Is.EqualTo(DarwinProcessEvidence.StartSecondsOffset));
        Assert.That((int)abi["startMicrosecondsOffset"], Is.EqualTo(DarwinProcessEvidence.StartMicrosecondsOffset));
        Assert.That((int)abi["socketFamilyOffset"], Is.EqualTo(DarwinProcessEvidence.SocketFamily));
        Assert.That((int)abi["socketKindOffset"], Is.EqualTo(DarwinProcessEvidence.SocketKind));
        Assert.That((int)abi["tcpStateOffset"], Is.EqualTo(DarwinProcessEvidence.TcpState));
        Assert.That((int)abi["localPortOffset"], Is.EqualTo(DarwinProcessEvidence.LocalPort));
        Assert.That((int)abi["statSize"], Is.EqualTo(UPilotMacServerBundle.StatSize));
        Assert.That((int)abi["statModeOffset"], Is.EqualTo(UPilotMacServerBundle.ModeOffset));
        Assert.That((int)abi["statFileSizeOffset"], Is.EqualTo(UPilotMacServerBundle.SizeOffset));
        Assert.That(Marshal.SizeOf<UPilotMacServerBundle.NativeStat>(), Is.EqualTo((int)abi["statSize"]));
        Assert.That(Marshal.OffsetOf<UPilotMacServerBundle.NativeStat>("Mode").ToInt32(), Is.EqualTo((int)abi["statModeOffset"]));
        Assert.That(Marshal.OffsetOf<UPilotMacServerBundle.NativeStat>("Size").ToInt32(), Is.EqualTo((int)abi["statFileSizeOffset"]));
        Assert.That((int)abi["executableMode"] & 0xf000, Is.EqualTo(0x8000));
        Assert.That((long)abi["executableBytes"], Is.EqualTo(new FileInfo(Path.Combine(Path.GetDirectoryName(path), "macos-abi-probe")).Length));
    }
}
