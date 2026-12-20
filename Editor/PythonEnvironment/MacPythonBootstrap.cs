// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    public class PythonPreparationUnconfirmedException : InvalidOperationException
    {
        public PythonPreparationUnconfirmedException(string message, Exception innerException)
            : base(message, innerException) { }
    }

    public static class MacPythonBootstrap
    {
        public const string UvVersion = ManagedPythonBootstrap.UvVersion;
        public const string PythonVersion = ManagedPythonBootstrap.PythonVersion;
        public const string PythonBuild = ManagedPythonBootstrap.PythonBuild;
        public static bool IsSupported => ManagedPythonBootstrap.IsMacSupported;

        public static Task<string> EnsureInterpreterAsync(string managedRoot,
            Func<string, string, long, string, CancellationToken, Task> download,
            Func<string, CancellationToken, Task<IDisposable>> acquireLock,
            Func<ProcessStartInfo, int, CancellationToken, string> runChecked, Action<string> progress,
            CancellationToken token)
        {
            if (!IsSupported) throw new PlatformNotSupportedException("需要 Intel 或 Apple Silicon macOS Editor。");
            return ManagedPythonBootstrap.EnsureInterpreterAsync(managedRoot, download, acquireLock, runChecked, progress, token);
        }
    }
}
