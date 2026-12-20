// Deterministic Release authentication and redirect tests; no real credentials or network.
// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotGitHubReleaseClientTests
    {
        private const string Token = "github_test_credential_never_real";
        private const string Browser = "https://github.com/codingriver/upilot/releases/";
        private const string Api = "https://api.github.com/repos/codingriver/upilot/releases/";
        private const string Signed = "https://release-assets.githubusercontent.com/file?signature=private-test-signature";



































        [Test]
        public async Task EmptyTokenUsesBrowserAssetWithoutReleaseApi()
        {
            using var client = new UPilotGitHubReleaseClient("", new Handler((request, token) =>
            {
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo(Browser + "latest/download/manifest.json"));
                Assert.That(request.Headers.Authorization, Is.Null);
                return Response("anonymous");
            }));
            Assert.That(await client.ReadManifestAsync(Browser + "latest/download/manifest.json", CancellationToken.None), Is.EqualTo("anonymous"));
        }





























        private static Task<HttpResponseMessage> ThrowTransportFault(HttpRequestMessage request, CancellationToken token)
        {
            throw new HttpRequestException(Token + " " + Signed);
        }

        private static string Asset(long id, string name, long size) =>
            "{\"id\":" + id + ",\"name\":\"" + name + "\",\"size\":" + size + ",\"url\":\"" + Api + "assets/" + id + "\"}";
        private static string Release(string assets, string tag = "v1.2.3") =>
            "{\"id\":1,\"url\":\"" + Api + "1\",\"tag_name\":\"" + tag + "\",\"assets\":[" + assets + "],\"author\":{\"nested\":[{\"field\":\"ignored\"}]}}";
        private static Task<HttpResponseMessage> Response(string text, string mediaType = "application/json", HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, mediaType) });
        private static Task<HttpResponseMessage> Redirect(string url)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(url);
            return Task.FromResult(response);
        }
        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
            internal Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) { _send = send; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _send(request, cancellationToken);
        }
        private sealed class FaultStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new IOException(Token + " " + Signed);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException(Token + " " + Signed);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class UnknownLengthContent : HttpContent
        {
            private readonly byte[] _bytes;
            internal UnknownLengthContent(byte[] bytes) => _bytes = bytes;
            protected override bool TryComputeLength(out long length) { length = 0; return false; }
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
                stream.WriteAsync(_bytes, 0, _bytes.Length);
        }

        private sealed class BlockingReadStream : Stream
        {
            internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool WasDisposed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) WasDisposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
