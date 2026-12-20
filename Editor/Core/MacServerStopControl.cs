// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    // Stateless effects invoked by the Manager under the accepted operation's budget.
    internal static class MacServerStopControl
    {
        internal static async Task SendAsync(int port, byte[] body, string token, MonotonicProbeBudget budget)
        {
            budget.ThrowIfExpired("macOS 自停派发超过原期限。");
            using var auth = new HMACSHA256(Encoding.UTF8.GetBytes(token));
            var signature = BitConverter.ToString(auth.ComputeHash(body)).Replace("-", "").ToLowerInvariant();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/control/stop");
            request.Headers.Authorization = new AuthenticationHeaderValue("UPilot-HMAC-SHA256", signature);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var timeout = new CancellationTokenSource(budget.RemainingMilliseconds(2000));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode >= 500)
                throw new HttpRequestException($"macOS 自停请求返回 HTTP {(int)response.StatusCode}，执行结果未知。");
            if (response.StatusCode != HttpStatusCode.Accepted)
                throw new InvalidOperationException($"macOS 服务拒绝自停请求 (HTTP {(int)response.StatusCode})。");
        }

        // Darwin SDK <netinet/in_pcb.h>, <netinet/tcp_var.h>. The native CI probe
        // compares these sizes/offsets for each target architecture with its SDK.
        internal const int GenerationSize = 24, TcpPcb64Size = 472, LocalPortOffset = 22, StateOffset = 292;

        [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
        private static extern int sysctlbyname(string name, [Out] byte[] output, ref UIntPtr bytes, IntPtr input, UIntPtr inputSize);

        private static bool NoListener(int http, int ws)
        {
            const string name = "net.inet.tcp.pcblist64";
            var bytes = UIntPtr.Zero;
            if (sysctlbyname(name, null, ref bytes, IntPtr.Zero, UIntPtr.Zero) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Darwin TCP table size query failed.");
            var capacity = bytes.ToUInt64();
            if (capacity < 2 * GenerationSize || capacity > 64 * 1024 * 1024)
                throw new InvalidDataException("Darwin TCP table exceeded its size contract.");
            var data = new byte[(int)capacity];
            if (sysctlbyname(name, data, ref bytes, IntPtr.Zero, UIntPtr.Zero) != 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 12) return false; // ENOMEM: table grew during observation.
                throw new Win32Exception(error, "Darwin TCP listener query failed.");
            }
            int size = checked((int)bytes.ToUInt64());
            if (size > data.Length || size < 2 * GenerationSize || (size - 2 * GenerationSize) % TcpPcb64Size != 0 ||
                BitConverter.ToInt32(data, 0) != GenerationSize || BitConverter.ToInt32(data, size - GenerationSize) != GenerationSize)
                throw new InvalidDataException("Incomplete or incompatible Darwin TCP table.");
            if (BitConverter.ToInt64(data, 8) != BitConverter.ToInt64(data, size - GenerationSize + 8))
                return false; // PCB generation changed during this snapshot.
            for (int cursor = GenerationSize; cursor < size - GenerationSize; cursor += TcpPcb64Size)
            {
                if (BitConverter.ToInt32(data, cursor) != TcpPcb64Size)
                    throw new InvalidDataException("Unrecognized Darwin TCP record size.");
                if (BitConverter.ToInt32(data, cursor + StateOffset) != 1) continue; // TCPS_LISTEN
                var port = data[cursor + LocalPortOffset] * 256 + data[cursor + LocalPortOffset + 1];
                if (port == http || port == ws) return false;
            }
            return true;
        }

        internal static bool EndpointsReleased(int http, int ws)
        {
            // Darwin can admit a wildcard bind while a specific-address listener exists.
            // Bind both families and inspect the kernel LISTEN table while holding the sockets.
            var sockets = new List<Socket>(4);
            try
            {
                foreach (var port in new[] { http, ws })
                {
                    foreach (var address in new[] { IPAddress.Any, IPAddress.IPv6Any })
                    {
                        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        sockets.Add(socket);
                        if (address.AddressFamily == AddressFamily.InterNetworkV6) socket.DualMode = false;
                        // asyncio's Darwin TCP server uses SO_REUSEADDR. Closed HTTP/WS
                        // connections in TIME_WAIT must not block a verified restart.
                        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        socket.Bind(new IPEndPoint(address, port));
                    }
                }
                return NoListener(http, ws);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse) { return false; }
            finally { foreach (var socket in sockets) socket.Dispose(); }
        }
    }
}
