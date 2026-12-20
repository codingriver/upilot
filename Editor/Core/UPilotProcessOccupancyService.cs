// -----------------------------------------------------------------------
// UPilot Editor - process/file-use diagnostics for update failures.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotOccupyingProcess
    {
        public int ProcessId;
        public string ProcessName = "";
        public string CommandLine = "";
        public long CreatedAtTicks;
        public string ExecutablePath = "";
        public readonly List<string> Resources = new();

        public string DisplayName => string.IsNullOrWhiteSpace(ProcessName)
            ? "未知进程"
            : ProcessName;
    }

    internal sealed class UPilotOccupancyScanResult
    {
        public readonly List<UPilotOccupyingProcess> Processes = new();
        public readonly List<string> Diagnostics = new();
        public readonly List<string> Resources = new();
        public bool IsComplete = true;
    }

    /// <summary>
    /// Reports Restart Manager file-use evidence for the exact supplied files.
    /// File use alone does not establish that a write or replacement is blocked.
    /// This reporter does not discover unrelated processes or terminate processes.
    /// </summary>
    internal static class UPilotProcessOccupancyService
    {
        private const int ErrorMoreData = 234;
        private const int CchRmSessionKey = 32;
        private const int CchRmMaxAppName = 255;
        private const int CchRmMaxSvcName = 63;

        internal static UPilotOccupancyScanResult Scan(IEnumerable<string> resourcePaths)
        {
            var result = new UPilotOccupancyScanResult();
            var existingResources = new List<string>();
            foreach (var path in resourcePaths ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                string resource;
                try
                {
                    resource = Path.GetFullPath(path);
                }
                catch (Exception error)
                {
                    RecordFailure(result, "规范化更新文件路径失败", path, error);
                    continue;
                }
                if (result.Resources.Contains(resource, StringComparer.OrdinalIgnoreCase))
                    continue;
                result.Resources.Add(resource);
                try
                {
                    if ((File.GetAttributes(resource) & FileAttributes.Directory) != 0)
                        throw new InvalidOperationException("文件使用扫描只接受具体文件，不接受目录。");
                    existingResources.Add(resource);
                }
                catch (FileNotFoundException)
                {
                    result.Diagnostics.Add("目标文件已不存在：" + resource);
                }
                catch (DirectoryNotFoundException)
                {
                    result.Diagnostics.Add("目标文件已不存在：" + resource);
                }
                catch (Exception error)
                {
                    RecordFailure(result, "读取更新文件信息失败", resource, error);
                }
            }
            if (existingResources.Count == 0)
                return result;

#if UNITY_EDITOR_WIN
            var byIdentity = new Dictionary<(int ProcessId, long CreatedAtTicks), UPilotOccupyingProcess>();
            foreach (var resource in existingResources)
            {
                try { ScanWindowsFileUse(resource, byIdentity, result); }
                catch (Exception error) { RecordFailure(result, "Restart Manager 文件使用扫描异常", resource, error); }
            }
            result.Processes.AddRange(byIdentity.Values
                .OrderBy(process => process.ProcessId)
                .ThenBy(process => process.CreatedAtTicks));
#else
            result.IsComplete = false;
            result.Diagnostics.Add("当前平台未实现 Restart Manager 文件使用扫描；文件使用情况未知。");
#endif
            return result;
        }

        internal static string BuildReport(UPilotOccupancyScanResult scan)
        {
            if (scan == null)
                return "文件使用扫描尚无结果。";
            var builder = new StringBuilder();
            builder.AppendLine("文件使用扫描：" + (scan.IsComplete ? "已完成" : "未完成，结果未知"));
            builder.AppendLine("Restart Manager 记录仅证明文件被使用，未验证写入或替换是否被阻止。");
            foreach (var resource in scan.Resources)
                builder.AppendLine("检查文件：" + resource);
            foreach (var process in scan.Processes)
            {
                builder.Append(process.DisplayName).Append(" (PID ").Append(process.ProcessId).AppendLine(")");
                builder.AppendLine("  入口：" + (string.IsNullOrWhiteSpace(process.ExecutablePath)
                    ? "未知" : process.ExecutablePath));
                foreach (var resource in process.Resources)
                    builder.AppendLine("  文件使用证据：Restart Manager → " + resource);
            }
            foreach (var diagnostic in scan.Diagnostics)
                builder.AppendLine("诊断：" + diagnostic);
            return builder.ToString().TrimEnd();
        }

        private static void RecordFailure(UPilotOccupancyScanResult result,
            string operation, string resource, Exception error)
        {
            result.IsComplete = false;
            var detail = operation + "，文件=" + resource;
            result.Diagnostics.Add(detail + "：" + error.Message);
            Logger.ReportFailure("UPDATE", detail, error, scope: "file-use|" + resource);
        }

#if UNITY_EDITOR_WIN
        private static void ScanWindowsFileUse(string resource,
            IDictionary<(int ProcessId, long CreatedAtTicks), UPilotOccupyingProcess> byIdentity,
            UPilotOccupancyScanResult result)
        {
            // Each session contains one file, so every returned process has
            // evidence for this file only. A union query cannot prove that mapping.
            var key = new StringBuilder(CchRmSessionKey + 1);
            var start = RmStartSession(out var session, 0, key);
            if (start != 0)
            {
                RecordFailure(result, "Restart Manager 初始化失败", resource, new Win32Exception(start));
                return;
            }
            try
            {
                var register = RmRegisterResources(session, 1, new[] { resource }, 0, null, 0, null);
                if (register != 0)
                {
                    RecordFailure(result, "Restart Manager 注册文件失败", resource, new Win32Exception(register));
                    return;
                }
                uint needed = 0;
                uint count = 0;
                uint rebootReasons = 0;
                var status = RmGetList(session, out needed, ref count, null, ref rebootReasons);
                RmProcessInfo[] entries = null;
                for (var attempt = 0; status == ErrorMoreData && attempt < 3; attempt++)
                {
                    entries = new RmProcessInfo[checked((int)needed)];
                    count = needed;
                    status = RmGetList(session, out needed, ref count, entries, ref rebootReasons);
                }
                if (status != 0)
                {
                    RecordFailure(result, "Restart Manager 查询文件使用失败", resource, new Win32Exception(status));
                    return;
                }
                for (var index = 0; index < count; index++)
                {
                    var entry = entries[index];
                    if (entry.Process.dwProcessId <= 0)
                        continue;
                    var createdAtTicks = DateTime.FromFileTimeUtc(
                        ((long)(uint)entry.Process.ProcessStartTime.dwHighDateTime << 32) |
                        (uint)entry.Process.ProcessStartTime.dwLowDateTime).Ticks;
                    var identity = (entry.Process.dwProcessId, createdAtTicks);
                    if (!byIdentity.TryGetValue(identity, out var process))
                    {
                        process = new UPilotOccupyingProcess
                        {
                            ProcessId = identity.Item1,
                            CreatedAtTicks = createdAtTicks,
                            ProcessName = entry.AppName ?? "",
                        };
                        ReadProcessDetails(process, result.Diagnostics);
                        byIdentity.Add(identity, process);
                    }
                    if (!process.Resources.Contains(resource, StringComparer.OrdinalIgnoreCase))
                        process.Resources.Add(resource);
                }
            }
            catch (Exception error)
            {
                RecordFailure(result, "Restart Manager 文件使用扫描异常", resource, error);
            }
            finally
            {
                var end = RmEndSession(session);
                if (end != 0)
                    RecordFailure(result, "Restart Manager 释放扫描会话失败", resource, new Win32Exception(end));
            }
        }

        private static void ReadProcessDetails(UPilotOccupyingProcess occupant, ICollection<string> diagnostics)
        {
            try
            {
                using var process = Process.GetProcessById(occupant.ProcessId);
                _ = process.Handle;
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != occupant.CreatedAtTicks)
                {
                    diagnostics.Add("PID " + occupant.ProcessId + " 的进程实例已变化，入口信息未知。");
                    return;
                }
                var executablePath = process.MainModule?.FileName ?? "";
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != occupant.CreatedAtTicks)
                {
                    diagnostics.Add("PID " + occupant.ProcessId + " 已退出，保留文件使用观测，入口信息未知。");
                    return;
                }
                if (string.IsNullOrWhiteSpace(occupant.ProcessName))
                    occupant.ProcessName = process.ProcessName ?? "";
                occupant.ExecutablePath = executablePath;
            }
            catch (ArgumentException)
            {
                diagnostics.Add("PID " + occupant.ProcessId + " 已退出，保留文件使用观测，入口信息未知。");
            }
            catch (Exception error)
            {
                var detail = "读取文件使用进程信息失败，PID=" + occupant.ProcessId;
                diagnostics.Add(detail + "：" + error.Message);
                Logger.ReportFailure("UPDATE", detail, error, scope: "file-use-process|" + occupant.ProcessId);
            }
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, StringBuilder sessionKey);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint sessionHandle,
            uint fileCount,
            string[] fileNames,
            uint applicationCount,
            RmUniqueProcess[] applications,
            uint serviceCount,
            string[] serviceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(
            uint sessionHandle,
            out uint processInfoNeeded,
            ref uint processInfo,
            [In, Out] RmProcessInfo[] affectedApplications,
            ref uint rebootReasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint sessionHandle);

        [StructLayout(LayoutKind.Sequential)]
        private struct RmUniqueProcess
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RmProcessInfo
        {
            public RmUniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
            public string AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
            public string ServiceShortName;
            public uint ApplicationType;
            public uint AppStatus;
            public uint TssessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool Restartable;
        }
#endif
    }
}
