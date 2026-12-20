// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using UnityEditor.PackageManager;

namespace CodingRiver.UPilot
{
    // Cached loaded-package facts. Explicit Start/Restart refreshes them; diagnostics only read.
    // This adapter never observes service readiness, chooses an upgrade, or changes runtime settings.
    internal static class UPilotPackageIdentity
    {
        private static string _version;
        private static string _root;
        private static string _channel;
        private static string _source;
        private static bool _main;
        private static bool _mainKnown;

        internal static string Version { get { Initialize(); return _version; } }
        internal static string PackageRoot { get { Initialize(); return _root; } }
        internal static string Channel { get { Initialize(); return _channel; } }
        internal static string InstallSource { get { Initialize(); return _source; } }
        internal static bool IsMain
        {
            get
            {
                Initialize();
                if (!_mainKnown) { _main = IsLocalMain(_root); _mainKnown = true; }
                return _main;
            }
        }

        // Explicit lifecycle preparation only; observations never refresh package/runtime facts.
        internal static void Refresh()
        {
            _version = null;
            Initialize();
        }
        internal static string PythonEntry => Path.Combine(PackageRoot, "upilotserver~", "run_upilot_mcp.py");

        internal static void Initialize()
        {
            if (_version != null) return;
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            if (package == null || string.IsNullOrWhiteSpace(package.resolvedPath) || string.IsNullOrWhiteSpace(package.version))
                throw new InvalidOperationException("无法确认已加载 UPilot 程序集的 PackageInfo；未使用缓存或项目根作为包路径。");
            var root = UPilotIdentityPaths.RealPath(package.resolvedPath);
            var channel = UPilotServerRuntimeService.IsSourcePackage(package.source, root) ? "source" : "release";
            _root = root;
            _source = package.source.ToString();
            var id = package?.packageId ?? "";
            var hash = id.LastIndexOf('#');
            _main = package?.source == PackageSource.Git && hash >= 0 &&
                    string.Equals(id.Substring(hash + 1), "main", StringComparison.Ordinal);
            _mainKnown = package?.source != PackageSource.Local && package?.source != PackageSource.Embedded;
            _channel = channel;
            _version = package.version;
        }

        private static bool IsLocalMain(string root)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "git", Arguments = "symbolic-ref --quiet --short HEAD",
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                });
                if (process == null) return false;
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(1500)) { try { process.Kill(); } catch { } return false; }
                return output.Wait(100) && process.ExitCode == 0 &&
                       string.Equals(output.Result.Trim(), "main", StringComparison.Ordinal);
            }
            catch { return false; }
        }

    }
}
