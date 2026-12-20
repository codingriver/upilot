using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace CodingRiver.UPilot.Flow
{
    // Explicit history navigation only. Never use a file discovered here as the current submission's report.
    internal static class FlowRunnerRecentReports
    {
        [DataContract]
        private sealed class Header
        {
            [DataMember] public string recordType, batchId, suiteRunId, runId, executionCommit;
            [DataMember] public int recordVersion;
            [DataMember] public long finishedAtUtcMs;
        }

        internal static (string path, bool file) Locate(string project, string runs, string currentDirectory, string currentFile)
        {
            var comparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var candidates = new HashSet<string>(comparer);
            if (File.Exists(currentFile)) candidates.Add(currentFile); // Includes an explicitly declared custom output.
            void Collect(string root, string pattern)
            {
                if (!Directory.Exists(root)) return;
                UPilotOutputRetention.RequireSafePath(root);
                foreach (var dir in new DirectoryInfo(root).EnumerateDirectories(pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        // Never rediscover a child or a partially written stream in place of the current owner's declaration.
                        if (comparer.Equals(dir.FullName, currentDirectory) || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        // Older batch layouts publish summary.json after their individual Suite files.
                        if (File.Exists(Path.Combine(dir.FullName, ".summary-publishing.json"))) continue;
                        var files = dir.EnumerateFiles().Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0).ToArray();
                        var summary = files.FirstOrDefault(f => comparer.Equals(f.Name, UPilotOutputPaths.Files.SuiteSummary))
                            ?? files.FirstOrDefault(f => comparer.Equals(f.Name, UPilotOutputPaths.Files.Summary));
                        if (summary != null) candidates.Add(summary.FullName);
                        else foreach (var file in files)
                            if (file.Name.StartsWith("report-", StringComparison.OrdinalIgnoreCase) && file.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
                                candidates.Add(file.FullName);
                    }
                    catch (DirectoryNotFoundException) { } // Retention may remove a run during an explicit lookup.
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportNavigation", "枚举运行报告：" + dir.FullName, error); }
                }
            }
            Collect(runs, "*");
            Collect(UPilotOutputPaths.Resolve(UPilotOutputPaths.LegacyFlowReports, project), "*");
            Collect(UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project), "Flow-*");
            foreach (string path in candidates.OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(p => p, StringComparer.Ordinal))
            {
                try
                {
                    UPilotOutputRetention.RequireSafePath(path);
                    if (File.Exists(path) && (comparer.Equals(path, currentFile) || IsFinishedReport(path))) return (path, true);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception error) when (error is SerializationException || error is IOException || error is UnauthorizedAccessException)
                { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportNavigation", "读取最近报告：" + path, error); }
            }
            if (Directory.Exists(currentDirectory)) return (currentDirectory, false);
            // A first-ever explicit click should open a real directory; painting never creates output.
            UPilotOutputRetention.RequireSafePath(runs);
            return (Directory.CreateDirectory(runs).FullName, false);
        }

        private static bool IsFinishedReport(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = stream.Length;
            bool jsonl = Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase);
            if (!PositionAtLastRecord(stream, end, jsonl)) return false;
            var header = (Header)new DataContractJsonSerializer(typeof(Header)).ReadObject(stream);
            if (header == null || end != stream.Length) return false;
            if (!jsonl) return header.finishedAtUtcMs > 0 && !(string.IsNullOrEmpty(header.batchId) && string.IsNullOrEmpty(header.suiteRunId) && string.IsNullOrEmpty(header.runId));
            return header.recordVersion == 1 && (string.IsNullOrEmpty(header.batchId)
                ? header.recordType == "suiteResult" && !string.IsNullOrEmpty(header.suiteRunId)
                : header.recordType == "batchResult" && header.executionCommit == header.batchId && string.IsNullOrEmpty(header.suiteRunId));
        }

        internal static bool PositionAtLastRecord(FileStream stream, long end, bool jsonl)
        {
            const long maxRecord = 64L * 1024 * 1024;
            if (end == 0) return false;
            if (jsonl)
            {
                // JSONL exists from the first Step. Only inspect its last committed line, not all earlier Case evidence.
                long cursor = end - 1;
                stream.Position = cursor;
                if (stream.ReadByte() != '\n') return false;
                byte[] buffer = new byte[8192];
                while (cursor > 0)
                {
                    int count = (int)Math.Min(buffer.Length, cursor);
                    cursor -= count;
                    stream.Position = cursor;
                    if (stream.Read(buffer, 0, count) != count) return false;
                    int boundary = Array.LastIndexOf(buffer, (byte)'\n', count - 1, count);
                    if (boundary >= 0) { cursor += boundary + 1; break; }
                    if (end - cursor > maxRecord) return false;
                }
                stream.Position = cursor;
            }
            return end - stream.Position <= maxRecord;
        }
    }
}
