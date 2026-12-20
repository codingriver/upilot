// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CodingRiver.UPilot;
using NUnit.Framework;

namespace MacDistribution.Tests
{
    [TestFixture]
    [Platform("MacOsX")]
    public sealed class MacServerStopControlTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ReleaseRequiresBothPortsAndAddressFamilies(bool ipv6)
        {
            var address = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
            var first = new TcpListener(address, 0);
            var second = new TcpListener(address, 0);
            try
            {
                first.Start();
                second.Start();
                var firstPort = ((IPEndPoint)first.LocalEndpoint).Port;
                var secondPort = ((IPEndPoint)second.LocalEndpoint).Port;
                Assert.That(firstPort, Is.Not.EqualTo(secondPort));
                Assert.That(MacServerStopControl.EndpointsReleased(firstPort, secondPort), Is.False);
                second.Stop();
                Assert.That(MacServerStopControl.EndpointsReleased(secondPort, firstPort), Is.False);
                first.Stop();
                Assert.That(MacServerStopControl.EndpointsReleased(firstPort, secondPort), Is.True);
            }
            finally { first.Stop(); second.Stop(); }
        }

        [Test]
        public void ClosedServerConnectionInTimeWaitAllowsImmediateReuse()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            var other = new TcpListener(IPAddress.Loopback, 0);
            server.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try
            {
                server.Start();
                other.Start();
                var port = ((IPEndPoint)server.LocalEndpoint).Port;
                var ws = ((IPEndPoint)other.LocalEndpoint).Port;
                using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                client.ReceiveTimeout = 2000;
                client.Connect(IPAddress.Loopback, port);
                using (var accepted = server.AcceptSocket()) accepted.Shutdown(SocketShutdown.Send);
                Assert.That(client.Receive(new byte[1]), Is.Zero);
                client.Close();
                server.Stop();
                other.Stop();
                Assert.That(MacServerStopControl.EndpointsReleased(port, ws), Is.True);
            }
            finally { server.Stop(); other.Stop(); }
        }

        [TestCase(202)]
        [TestCase(307)]
        public async Task SignsExactBodyAndRejectsRedirects(int statusCode)
        {
            var portProbe = new TcpListener(IPAddress.Loopback, 0);
            int port;
            try { portProbe.Start(); port = ((IPEndPoint)portProbe.LocalEndpoint).Port; }
            finally { portProbe.Stop(); }
            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            using var timeout = new CancellationTokenSource(5000);
            const string token = "synthetic-control-credential";
            var body = Encoding.UTF8.GetBytes("{\"projectPath\":\"/tmp/测试\"}");
            var send = MacServerStopControl.SendAsync(port, body, token, MonotonicProbeBudget.FromUtcDeadline(0, 5000));
            var context = await server.GetContextAsync().WaitAsync(timeout.Token);
            using var content = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(content, timeout.Token);
            var method = context.Request.HttpMethod;
            var path = context.Request.RawUrl;
            var auth = context.Request.Headers["Authorization"];
            context.Response.StatusCode = statusCode;
            if (statusCode == 307) context.Response.RedirectLocation = $"http://127.0.0.1:{port}/wrong";
            context.Response.ContentLength64 = 0;
            context.Response.Close();
            InvalidOperationException rejection = null;
            try { await send.WaitAsync(timeout.Token); }
            catch (InvalidOperationException error) { rejection = error; }
            Assert.That(rejection == null, Is.EqualTo(statusCode == 202));
            if (rejection != null) Assert.That(rejection.Message, Does.Contain("307"));
            Assert.That(method, Is.EqualTo("POST"));
            Assert.That(path, Is.EqualTo("/control/stop"));
            Assert.That(content.ToArray(), Is.EqualTo(body));
            using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(token));
            var signature = Convert.ToHexString(mac.ComputeHash(body)).ToLowerInvariant();
            Assert.That(auth, Is.EqualTo("UPilot-HMAC-SHA256 " + signature));
        }
    }
}
