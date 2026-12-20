// GitHub Release API transport. Credentials never enter shared headers or redirect URLs.
// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotGitHubRequestException : IOException
    {
        internal UPilotGitHubRequestException(string message, bool retryable, Exception cause = null, int statusCode = 0)
            : base(message, cause == null ? null : new SanitizedCause(cause))
        {
            Retryable = retryable;
            StatusCode = statusCode;
            OriginalExceptionType = cause?.GetType().FullName ?? "";
            OriginalStackTrace = cause?.StackTrace ?? "";
        }

        public bool Retryable { get; }
        public int StatusCode { get; }
        public string OriginalExceptionType { get; }
        public string OriginalStackTrace { get; }

        // Mono's default formatter can bypass inner exception overrides. Format the
        // sanitized cause explicitly so Console/file diagnostics retain its frames.
        public override string ToString()
        {
            var text = GetType().FullName + ": " + Message;
            if (InnerException != null)
                text += Environment.NewLine + " ---> " + InnerException.ToString()
                    + Environment.NewLine + "   --- End of inner exception stack trace ---";
            if (!string.IsNullOrEmpty(StackTrace)) text += Environment.NewLine + StackTrace;
            return text;
        }

        // Preserve diagnostic identity/frames without retaining a message, response or URI.
        private sealed class SanitizedCause : Exception
        {
            private readonly string _type;
            private readonly string _stack;
            internal SanitizedCause(Exception cause) : base("原异常消息已隐藏。")
            {
                _type = cause.GetType().FullName;
                _stack = cause.StackTrace ?? "";
            }
            public override string StackTrace => _stack;
            public override string ToString() => _type + ": " + Message + Environment.NewLine + _stack;
        }
    }

    internal sealed class UPilotGitHubReleaseClient : IDisposable
    {
        private const string RepositoryApi = "https://api.github.com/repos/codingriver/upilot/releases/";
        private const string RepositoryPath = "/repos/codingriver/upilot/releases/";
        private const string BrowserPath = "/codingriver/upilot/releases/";
        private const string ManifestName = "manifest.json";
        private readonly bool _authenticated;

        internal UPilotGitHubReleaseClient(string token, HttpMessageHandler transport = null)
        {
            token = token ?? "";
            foreach (var c in token)
                if (c <= 32 || c > 126)
                    throw new UPilotGitHubRequestException("GitHub API Token 含有无效字符，请重新保存设置。", false);
            _authenticated = token.Length > 0;
            transport = transport ?? new HttpClientHandler { AllowAutoRedirect = false };
            if (transport is HttpClientHandler httpHandler) httpHandler.AllowAutoRedirect = false;
            Http = new HttpClient(new ReleaseHandler(token, transport)) { Timeout = TimeSpan.FromMinutes(5) };
        }

        internal HttpClient Http { get; }

        internal static async Task TestTokenAsync(string draft, CancellationToken cancellationToken,
            HttpMessageHandler transport = null)
        {
            var token = (draft ?? "").Trim();
            if (token.Length == 0) throw Failure("请先输入 GitHub API Token；匿名访问成功不能证明 Token 有效。");
            using var client = new UPilotGitHubReleaseClient(token, transport);
            client.Http.Timeout = TimeSpan.FromSeconds(30);
            var json = await client.ReadTextAsync("https://api.github.com/user", cancellationToken, tokenTest: true);
            UserData user;
            try { user = JsonUtility.FromJson<UserData>(json); }
            catch (Exception ex) { throw new UPilotGitHubRequestException("GitHub Token 测试响应格式无效。", false, ex); }
            if (user == null || user.id <= 0 || string.IsNullOrWhiteSpace(user.login))
                throw Failure("GitHub Token 测试未返回有效的认证用户，无法确认验证成功。");
        }

        internal static bool IsOfficialAssetUrl(string url) => TryParseAssetUrl(url, out _, out _);

        internal async Task<string> ReadManifestAsync(string officialBrowserAssetUrl, CancellationToken cancellationToken)
        {
            if (!_authenticated || !TryParseAssetUrl(officialBrowserAssetUrl, out var releaseUrl, out var assetName))
                return await ReadTextAsync(officialBrowserAssetUrl, cancellationToken);

            var release = await ReadReleaseAsync(releaseUrl, cancellationToken);
            var asset = FindAsset(release, assetName);
            if (asset == null) throw Failure("GitHub Release 中未找到更新清单。请确认发行版资产是否完整。");
            ValidateAsset(asset, asset.name, 0);
            return await ReadTextAsync(AssetApiUrl(asset.id), cancellationToken, true);
        }

        internal async Task<string> ResolveAssetUrlAsync(string officialBrowserAssetUrl, string expectedFileName,
            long expectedSize, CancellationToken cancellationToken)
        {
            if (!_authenticated || !TryParseAssetUrl(officialBrowserAssetUrl, out var releaseUrl, out var assetName))
                return officialBrowserAssetUrl;
            if (string.IsNullOrEmpty(expectedFileName) || !string.Equals(assetName, expectedFileName, StringComparison.Ordinal) || expectedSize <= 0)
                throw Failure("下载清单中的 GitHub 资产名称或大小无效。请重新检查更新。");
            var release = await ReadReleaseAsync(releaseUrl, cancellationToken);
            var asset = FindAsset(release, expectedFileName);
            if (asset == null) throw Failure("GitHub Release 中未找到指定安装包。请确认发行版资产是否完整。");
            ValidateAsset(asset, expectedFileName, expectedSize);
            return AssetApiUrl(asset.id);
        }

        private async Task<ReleaseData> ReadReleaseAsync(string releaseUrl, CancellationToken token)
        {
            var json = await ReadTextAsync(releaseUrl, token);
            ReleaseData release;
            try { release = JsonUtility.FromJson<ReleaseData>(json); }
            catch (Exception ex) { throw new UPilotGitHubRequestException("GitHub Release 元数据格式无效。", false, ex); }
            if (release == null || release.id <= 0 || string.IsNullOrEmpty(release.tag_name) || release.assets == null)
                throw Failure("GitHub Release 元数据缺少有效的发行版身份或资产列表。");
            var expectedCanonical = RepositoryApi + release.id.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(release.url) && !string.Equals(release.url, expectedCanonical, StringComparison.Ordinal))
                throw Failure("GitHub Release 元数据的仓库身份不匹配。");
            var tagPrefix = RepositoryApi + "tags/";
            if (releaseUrl.StartsWith(tagPrefix, StringComparison.Ordinal) &&
                !string.Equals(release.tag_name, Uri.UnescapeDataString(releaseUrl.Substring(tagPrefix.Length)), StringComparison.Ordinal))
                throw Failure("GitHub Release 返回的 tag 与请求不匹配。");
            return release;
        }

        private async Task<string> ReadTextAsync(string url, CancellationToken token, bool manifestAsset = false, bool tokenTest = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (manifestAsset) request.Properties["UPilot.ManifestAsset"] = true;
            if (tokenTest) request.Properties["UPilot.TokenTest"] = true;
            // ResponseHeadersRead ends HttpClient's timeout at the headers. Keep the same
            // deadline active until metadata/manifest content has been fully consumed.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (Http.Timeout != Timeout.InfiniteTimeSpan) deadline.CancelAfter(Http.Timeout);
            try
            {
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                using var cancellation = deadline.Token.Register(response.Dispose);
                deadline.Token.ThrowIfCancellationRequested();
                using var input = await response.Content.ReadAsStreamAsync();
                using var content = new MemoryStream();
                await input.CopyToAsync(content, 81920, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                return Encoding.UTF8.GetString(content.ToArray()).TrimStart('\uFEFF');
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (UPilotGitHubRequestException ex) when (!ex.Retryable) { throw; }
            catch (Exception ex) when (deadline.IsCancellationRequested || ex is OperationCanceledException)
            { throw new UPilotGitHubRequestException("读取 GitHub 更新响应超时，请检查网络后重试。", true, ex); }
            catch (UPilotGitHubRequestException) { throw; }
            catch (Exception ex) { throw new UPilotGitHubRequestException("读取 GitHub 更新响应失败，请检查网络后重试。", true, ex); }
        }

        private static AssetData FindAsset(ReleaseData release, string name)
        {
            AssetData found = null;
            foreach (var asset in release.assets)
            {
                if (asset == null || !string.Equals(asset.name, name, StringComparison.Ordinal)) continue;
                if (found != null) throw Failure("GitHub Release 包含重复的资产名称，无法安全选择下载项。");
                found = asset;
            }
            return found;
        }

        private static void ValidateAsset(AssetData asset, string name, long expectedSize)
        {
            if (asset.id <= 0 || asset.size <= 0 || !string.Equals(asset.name, name, StringComparison.Ordinal))
                throw Failure("GitHub Release 资产的名称、ID 或大小无效。");
            if (!string.IsNullOrEmpty(asset.url) && !string.Equals(asset.url, AssetApiUrl(asset.id), StringComparison.Ordinal))
                throw Failure("GitHub Release 资产的仓库身份不匹配。");
            if (expectedSize > 0 && asset.size != expectedSize)
                throw Failure("GitHub Release 资产大小与下载清单不一致，请重新检查更新。");
        }

        private static string AssetApiUrl(long id) => RepositoryApi + "assets/" + id.ToString(CultureInfo.InvariantCulture);
        private static UPilotGitHubRequestException Failure(string message) => new UPilotGitHubRequestException(message, false);

        private static bool TryParseAssetUrl(string url, out string releaseUrl, out string assetName)
        {
            releaseUrl = null;
            assetName = null;
            if (!TryCleanUri(url, "github.com", out var uri)) return false;
            var path = uri.AbsolutePath;
            if (!path.StartsWith(BrowserPath, StringComparison.Ordinal)) return false;
            var parts = path.Substring(BrowserPath.Length).Split('/');
            if (parts.Length != 3) return false;
            if (parts[0] == "latest" && parts[1] == "download") releaseUrl = RepositoryApi + "latest";
            else if (parts[0] == "download")
            {
                if (!TryDecodeSegment(parts[1], out var tag)) return false;
                releaseUrl = RepositoryApi + "tags/" + Uri.EscapeDataString(tag);
            }
            else return false;
            if (!TryDecodeSegment(parts[2], out assetName)) return false;
            return true;
        }

        private static bool TryDecodeSegment(string encoded, out string value)
        {
            value = null;
            try { value = Uri.UnescapeDataString(encoded); }
            catch (UriFormatException) { return false; }
            if (string.IsNullOrEmpty(value) || value == "." || value == "..") return false;
            foreach (var c in value) if (c <= 32 || c == 127 || c == '/' || c == '\\' || c == '?' || c == '#' || c == '%') return false;
            return true;
        }

        private static bool TryCleanUri(string url, string host, out Uri uri)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase) &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
        }

        private static bool IsAllowedApiUri(Uri uri, out bool asset)
        {
            asset = false;
            if (!TryCleanUri(uri.AbsoluteUri, "api.github.com", out _)) return false;
            var path = uri.AbsolutePath;
            if (!path.StartsWith(RepositoryPath, StringComparison.Ordinal)) return false;
            var suffix = path.Substring(RepositoryPath.Length);
            if (suffix == "latest") return true;
            if (suffix.StartsWith("tags/", StringComparison.Ordinal))
                return TryDecodeSegment(suffix.Substring(5), out _);
            if (!suffix.StartsWith("assets/", StringComparison.Ordinal)) return false;
            var id = suffix.Substring(7);
            if (id.Length == 0) return false;
            foreach (var c in id) if (c < '0' || c > '9') return false;
            asset = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
            return asset;
        }

        public void Dispose() => Http.Dispose();

        [Serializable] private sealed class ReleaseData
        {
            public long id;
            public string url;
            public string tag_name;
            public AssetData[] assets;
        }

        [Serializable] private sealed class UserData
        {
            public long id;
            public string login;
        }

        [Serializable] private sealed class AssetData
        {
            public long id;
            public string name;
            public long size;
            public string url;
        }

        private sealed class ReleaseHandler : DelegatingHandler
        {
            private readonly string _token;
            internal ReleaseHandler(string token, HttpMessageHandler transport) : base(transport) { _token = token; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri;
                if (uri == null || !uri.IsAbsoluteUri || uri.UserInfo.Length != 0 ||
                    (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                    request.Content != null || (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head))
                    throw Failure("更新请求地址或请求方式无效。");
                var tokenTest = request.Properties.ContainsKey("UPilot.TokenTest") &&
                    TryCleanUri(uri.AbsoluteUri, "api.github.com", out _) && uri.AbsolutePath == "/user";
                var allowAuthorization = IsAllowedApiUri(uri, out var initialAsset) || tokenTest;
                var startedHttps = uri.Scheme == Uri.UriSchemeHttps;
                for (var redirects = 0; ; redirects++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var allowedApi = IsAllowedApiUri(uri, out var asset) || tokenTest;
                    allowAuthorization &= allowedApi;
                    using var outgoing = CloneRequest(request, uri, allowedApi, asset, allowAuthorization);
                    HttpResponseMessage response;
                    try { response = await base.SendAsync(outgoing, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (UPilotGitHubRequestException) { throw; }
                    catch (Exception ex) { throw new UPilotGitHubRequestException("GitHub 更新网络请求失败，请检查网络后重试。", true, ex); }

                    var status = (int)response.StatusCode;
                    if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                    {
                        Uri next = null;
                        try
                        {
                            if (response.Headers.Location != null)
                                next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                        }
                        catch (UriFormatException) { }
                        response.Dispose();
                        if (tokenTest) throw Failure("GitHub Token 测试收到意外重定向，无法确认认证结果。");
                        if (redirects >= 8) throw Failure("GitHub 更新请求重定向超过 8 次。请检查下载源。");
                        if (next == null || next.UserInfo.Length != 0 ||
                            (next.Scheme != Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttp) ||
                            ((startedHttps || uri.Scheme == Uri.UriSchemeHttps) && next.Scheme != Uri.UriSchemeHttps))
                            throw Failure("GitHub 更新重定向地址无效或尝试降级到不安全的 HTTP。");
                        uri = next;
                        continue;
                    }
                    // A failed Range probe can legitimately receive 416 and fall back to a single stream.
                    if (status == 416 && request.Headers.Range != null)
                    {
                        response.RequestMessage = request;
                        if (response.Content != null) response.Content = new SafeContent(response.Content);
                        return response;
                    }
                    if (status < 200 || status > 299)
                    {
                        var rateLimited = status == 429 || (status == 403 && (response.Headers.RetryAfter != null ||
                            (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && ContainsZero(remaining))));
                        response.Dispose();
                        throw StatusFailure(status, rateLimited);
                    }
                    if (initialAsset)
                    {
                        var mediaType = response.Content?.Headers.ContentType?.MediaType ?? "";
                        var manifestAsset = request.Properties.TryGetValue("UPilot.ManifestAsset", out var flag) && flag is bool allowed && allowed;
                        if (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) || (!manifestAsset &&
                            (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                             mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))))
                        {
                            response.Dispose();
                            throw Failure("GitHub 安装包接口返回了 JSON 或 HTML，未返回资产内容。");
                        }
                    }
                    // Do not expose the signed redirect URI through response.RequestMessage or content errors.
                    response.RequestMessage = request;
                    if (response.Content != null) response.Content = new SafeContent(response.Content);
                    return response;
                }
            }

            private HttpRequestMessage CloneRequest(HttpRequestMessage original, Uri uri, bool allowedApi, bool asset, bool authorize)
            {
                var next = new HttpRequestMessage(original.Method, uri) { Version = original.Version };
                foreach (var header in original.Headers)
                {
                    if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                    next.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                next.Headers.UserAgent.Clear();
                next.Headers.UserAgent.ParseAdd("UPilot-Unity-Editor");
                next.Headers.Remove("X-GitHub-Api-Version");
                if (allowedApi)
                {
                    next.Headers.Accept.Clear();
                    next.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(asset ? "application/octet-stream" : "application/vnd.github+json"));
                    next.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2026-03-10");
                }
                if (authorize && _token.Length > 0) next.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                return next;
            }

            private static bool ContainsZero(IEnumerable<string> values)
            {
                foreach (var value in values) if (value.Trim() == "0") return true;
                return false;
            }

            private static UPilotGitHubRequestException StatusFailure(int status, bool rateLimited)
            {
                var suffix = "（HTTP " + status.ToString(CultureInfo.InvariantCulture) + "）。";
                if (status == 401) return new UPilotGitHubRequestException("GitHub Token 无效或已过期，请在高级设置 > 设置 > 用户设置 > GitHub API Token 重新配置" + suffix, false, null, status);
                if (rateLimited) return new UPilotGitHubRequestException("GitHub API 请求限流，请稍后重试" + suffix, false, null, status);
                if (status == 403) return new UPilotGitHubRequestException("GitHub 拒绝访问，请检查 Token 的 Contents 读取权限及组织授权" + suffix, false, null, status);
                if (status == 404) return new UPilotGitHubRequestException("无法访问 GitHub 仓库、发行版或资产，请检查权限与发行版状态" + suffix, false, null, status);
                return new UPilotGitHubRequestException("GitHub 更新请求失败" + suffix, status >= 500, null, status);
            }
        }

        // Defer buffering to the downloader and sanitize transport faults from both stream creation and reads.
        private sealed class SafeContent : HttpContent
        {
            private readonly HttpContent _inner;
            internal SafeContent(HttpContent inner)
            {
                _inner = inner;
                foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            protected override bool TryComputeLength(out long length)
            {
                // Reading our own ContentLength asks HttpContent to call this method again.
                var contentLength = _inner.Headers.ContentLength;
                length = contentLength ?? 0;
                return contentLength.HasValue;
            }
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                using var input = await CreateContentReadStreamAsync();
                await input.CopyToAsync(stream);
            }
            protected override async Task<Stream> CreateContentReadStreamAsync()
            {
                try { return new SafeStream(await _inner.ReadAsStreamAsync()); }
                catch (OperationCanceledException) { throw; }
                catch (UPilotGitHubRequestException) { throw; }
                catch (Exception ex) { throw new UPilotGitHubRequestException("读取 GitHub 更新响应失败，请检查网络后重试。", true, ex); }
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private sealed class SafeStream : Stream
        {
            private readonly Stream _inner;
            internal SafeStream(Stream inner) { _inner = inner; }
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count)
            {
                try { return _inner.Read(buffer, offset, count); }
                catch (OperationCanceledException) { throw; }
                catch (UPilotGitHubRequestException) { throw; }
                catch (Exception ex) { throw new UPilotGitHubRequestException("读取 GitHub 更新内容失败，请检查网络后重试。", true, ex); }
            }
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                try { return await _inner.ReadAsync(buffer, offset, count, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (UPilotGitHubRequestException) { throw; }
                catch (Exception ex) { throw new UPilotGitHubRequestException("读取 GitHub 更新内容失败，请检查网络后重试。", true, ex); }
            }
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
