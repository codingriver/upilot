// SPDX-License-Identifier: MIT
using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Credentials belong to one operation. A later settings change only invalidates checks,
    // and must not change the credentials of a download that is already running.
    internal sealed class UPilotGitHubOperationContext
    {
        internal UPilotGitHubOperationContext(string token, long generation)
        {
            Token = token;
            Generation = generation;
            DownloadOptions = UPilotUserSettings.CreateDownloadOptions(UPilotUserPreferences.Current.ToData());
        }

        internal string Token { get; }
        internal UPilotDownloadOptions DownloadOptions { get; }
        internal long Generation { get; }
        internal bool IsCurrent => UPilotGitHubConfiguration.IsCurrent(Generation);
    }

    internal static class UPilotGitHubConfiguration
    {
        private static readonly object Gate = new object();
        private const string CaptureReadOperation = "capture-github-token";
        private const string ApplyReadOperation = "apply-github-token";
        private static Func<string> _readToken = ReadToken;
        private static string _readerPath;
        private static string _token = "";
        private static bool _initialized;
        private static bool _readFailed;
        private static long _generation;
        internal static event Action OnChanged;

        internal static UPilotGitHubOperationContext Capture()
        {
            lock (Gate) return new UPilotGitHubOperationContext(_token, _generation);
        }

        internal static void ApplyRuntimeToken(string token, bool readFailed) => Commit(token, readFailed);

        // Explicit configuration refresh; ordinary operation admission reads memory only.
        internal static UPilotGitHubOperationContext Refresh()
        {
            string token;
            var path = _readerPath ?? UPilotUserSettings.ConfigPath;
            try
            {
                // Used by explicit refresh and isolated reader fixtures.
                token = ReadValidatedToken();
            }
            catch (Exception ex)
            {
                // New operations use anonymous requests while existing downloads retain
                // the immutable credentials captured when they were admitted.
                UPilotUserSettings.ReportReadFallback(CaptureReadOperation, path,
                    "githubApiToken", "空字符串（匿名请求）", ex, out _);
                return Commit("", readFailed: true);
            }
            UPilotUserSettings.ReadFallbackRecovered(CaptureReadOperation, path);
            return Commit(token, readFailed: false);
        }

        // Saving/applying settings remains strict: a failed read is not proof that the
        // saved credentials were applied. The settings window owns the manual retry.
        internal static void TokenSaved()
        {
            string token;
            var path = _readerPath ?? UPilotUserSettings.ConfigPath;
            try { token = ReadValidatedToken(); }
            catch (Exception ex)
            {
                UPilotUserSettings.ReportReadFallback(ApplyReadOperation, path,
                    "githubApiToken", "保留当前认证状态，等待用户重试刷新", ex, out _);
                throw new UPilotGitHubConfigurationException(ex);
            }
            UPilotUserSettings.ReadFallbackRecovered(ApplyReadOperation, path);
            UPilotUserSettings.ReadFallbackRecovered(CaptureReadOperation, path);
            Commit(token, readFailed: false);
            UPilotUserPreferences.InvalidatePendingRefresh();
        }

        private static string ReadValidatedToken()
        {
            var token = (_readToken() ?? "").Trim();
            foreach (var value in token)
                if (value <= ' ' || value >= 127)
                    throw new InvalidOperationException("GitHub API Token 配置包含无效字符。");
            return token;
        }

        private static UPilotGitHubOperationContext Commit(string token, bool readFailed)
        {
            bool changed;
            UPilotGitHubOperationContext context;
            lock (Gate)
            {
                // Entering fallback and recovering each invalidate observations once,
                // even when both the healthy and fallback tokens are empty.
                changed = _readFailed != readFailed ||
                    (_initialized && !string.Equals(_token, token, StringComparison.Ordinal));
                if (!_initialized || changed) ++_generation;
                _initialized = true;
                _readFailed = readFailed;
                _token = token;
                context = new UPilotGitHubOperationContext(token, _generation);
            }
            if (changed) NotifyChanged();
            return context;
        }

        internal static bool IsCurrent(long generation)
        {
            lock (Gate) return _initialized && generation == _generation;
        }

        private static string ReadToken() =>
            UPilotUserSettings.ReadGithubApiTokenStrict(UPilotUserSettings.ConfigPath);

        private static void NotifyChanged()
        {
            var listeners = OnChanged;
            if (listeners == null) return;
            foreach (Action listener in listeners.GetInvocationList())
            {
                try { listener(); }
                catch (Exception ex)
                {
                    // A subscriber must not block invalidation in the remaining windows.
                    Logger.ReportFailure("SETTINGS", "[UPilot] GitHub API Token 配置变更通知失败。", new UPilotGitHubConfigurationException(ex));
                }
            }
        }

        // Tests replace only the reader, never the real user settings file. Monotonic
        // generation still invalidates every previously captured context on scope changes.
        internal static IDisposable OverrideTokenReaderForTests(Func<string> reader, string path = null)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            Func<string> savedReader;
            string savedPath;
            string savedToken;
            bool savedInitialized;
            bool savedReadFailed;
            lock (Gate)
            {
                savedReader = _readToken;
                savedPath = _readerPath;
                savedToken = _token;
                savedInitialized = _initialized;
                savedReadFailed = _readFailed;
                _readToken = reader;
                _readerPath = path;
                _initialized = false;
                _readFailed = false;
                ++_generation;
            }
            NotifyChanged();
            return new ReaderScope(() =>
            {
                lock (Gate)
                {
                    _readToken = savedReader;
                    _readerPath = savedPath;
                    _token = savedToken;
                    _initialized = savedInitialized;
                    _readFailed = savedReadFailed;
                    ++_generation;
                }
                NotifyChanged();
            });
        }

        private sealed class ReaderScope : IDisposable
        {
            private Action _restore;
            internal ReaderScope(Action restore) { _restore = restore; }
            public void Dispose() { var restore = _restore; _restore = null; restore?.Invoke(); }
        }
    }

    // Never retain an exception whose message, Data or inner exception might contain
    // parser input or request headers. Preserve the diagnostic type and original stack.
    internal sealed class UPilotGitHubConfigurationException : InvalidOperationException
    {
        private readonly string _originalStack;
        internal UPilotGitHubConfigurationException(Exception exception)
            : base("GitHub API Token 配置不可用，请检查用户配置文件。（" +
                   exception.GetType().Name + "）")
        {
            _originalStack = exception.StackTrace;
        }
        public override string StackTrace => _originalStack ?? base.StackTrace;
    }
}
