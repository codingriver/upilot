using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacManagedSourceTests
{
    [Test]
    public async Task ManagedSourceWorkerVerifiesAndStopsAcrossLanguageBoundary()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) Assert.Ignore("Requires Darwin OS observations.");
        var python = Environment.GetEnvironmentVariable("UPILOT_TEST_VERIFIER_PYTHON");
        if (string.IsNullOrEmpty(python) && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Assert.Ignore("Set UPILOT_TEST_VERIFIER_PYTHON to a Python with the Server dependencies.");
        Assert.That(File.Exists(python), Is.True);

        var root = MacCandidateArtifactTests.RepositoryRoot();
        var entry = Path.Combine(root, "upilotserver~", "run_upilot_mcp.py");
        var version = (string)JObject.Parse(File.ReadAllText(Path.Combine(root, "package.json")))["version"];
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot 工程 " + Guid.NewGuid().ToString("N")));
        var project = DarwinProcessEvidence.RealPath(dir.FullName);
        var log = Path.Combine(project, "Logs", "UPilot", "mcp-server.log");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var budget = MonotonicProbeBudget.FromUtcDeadline(0, 30000);
        using var deadline = new CancellationTokenSource(budget.RemainingMilliseconds() - 2000);
        var ct = deadline.Token;
        var one = new TcpListener(IPAddress.Loopback, 0);
        var two = new TcpListener(IPAddress.Loopback, 0);
        int httpPort, wsPort;
        try
        {
            one.Start(); two.Start();
            httpPort = ((IPEndPoint)one.LocalEndpoint).Port;
            wsPort = ((IPEndPoint)two.LocalEndpoint).Port;
        }
        finally { one.Stop(); two.Stop(); }

        var info = new ProcessStartInfo(python) { WorkingDirectory = project, UseShellExecute = false };
        info.Environment["UPILOT_CONTROL_TOKEN"] = token;
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var argument in new[] { entry, "--transport", "http", "--http-port", httpPort.ToString(),
            "--port", wsPort.ToString(), "--project-path", project, "--log-file", log, "--log-level", "INFO" })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info);
        try
        {
            var launchCreatedAt = DarwinProcessEvidence.ReadCreatedAt(child.Id);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            while (true)
            {
                Assert.That(child.HasExited, Is.False, "Worker exited before the HTTP listener was ready.");
                try
                {
                    using var reply = await http.GetAsync($"http://127.0.0.1:{httpPort}/health", ct);
                    if (reply.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(50, ct);
            }
            var identity = DarwinProcessEvidence.ReadIdentity(child.Id);
            Assert.That(identity.createdAt, Is.EqualTo(launchCreatedAt));
            void Verify(string path, int port) => MacServerProcessVerifier.Verify(identity, new[] { python },
                entry, true, path, log, port, wsPort, budget);
            Verify(project, httpPort);
            var wrongProject = Assert.Throws<MacServerIdentityMismatchException>(() => Verify(root, httpPort));
            Assert.That(wrongProject.Message, Does.Contain("工程").And.Contain(project));
            var wrongPort = Assert.Throws<MacServerIdentityMismatchException>(() => Verify(project, wsPort));
            Assert.That(wrongPort.Message, Does.Contain("--http-port"));
            Assert.Throws<System.ComponentModel.Win32Exception>(() => Verify(Path.Combine(project, "missing"), httpPort));
            var stale = identity;
            stale.createdAt--;
            Assert.Throws<InvalidOperationException>(() => MacServerProcessVerifier.Verify(stale, new[] { python },
                entry, true, root, log, wsPort, wsPort, budget));

            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{wsPort}"), ct);
            var hello = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new {
                id = "mac-test", sessionId = "test", timestamp = 1, type = "hello", name = "session.hello", protocolVersion = "1.0",
                payload = new { bridgeVersion = version, projectPath = project, readyBudgetMs = 10000 }
            }));
            await ws.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            WebSocketReceiveResult frame;
            do
            {
                frame = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                Assert.That(frame.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                message.Write(buffer, 0, frame.Count);
                Assert.That(message.Length, Is.LessThan(65536));
            } while (!frame.EndOfMessage);
            var ack = JObject.Parse(Encoding.UTF8.GetString(message.ToArray()))["payload"];
            Assert.That((bool)ack["accepted"], Is.True);
            var body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new {
                operationId = "stop-mac-test", expectedServerInstanceId = (string)ack["server_instance_id"],
                expectedServerLifecycleId = (string)ack["serverLifecycleId"], projectPath = project,
                deadlineAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + budget.RemainingMilliseconds()
            }));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
            await MacServerStopControl.SendAsync(httpPort, body, token, budget);
            await child.WaitForExitAsync(ct);
            Assert.That(child.ExitCode, Is.Zero);
            Assert.That(DarwinProcessEvidence.ReadIdentity(child.Id).alive, Is.False);
            Assert.That(MacServerStopControl.EndpointsReleased(httpPort, wsPort), Is.True);
        }
        catch (OperationCanceledException error)
        {
            Assert.Fail("The fixture did not observe completion inside its operation budget: " + error.GetType().Name);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(); // Only the fixture's own child, never a discovered service.
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(budget.RemainingMilliseconds()));
            }
            dir.Delete(recursive: true);
        }
    }
}
