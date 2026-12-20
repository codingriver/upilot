using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    // Disposable presentation pointers only. No checkpoint, execution or recovery authority.
    [Serializable]
    internal sealed class FlowLastRunRecord
    {
        internal int version = 1;
        internal string selectionKey, sourcePath, caseId, selectionId;
        internal FlowStepSuiteRun suite;
        [System.Runtime.Serialization.OptionalField] internal FlowReportArtifact suiteReport;
        internal FlowManagementWindow.HistoryRequest request;
        internal string unavailableReason;
        internal FlowStepSuiteCaseResult Result => suite.caseRuns[0];
    }

    internal sealed class FlowLastRunCache
    {
        private readonly string _root, _resultsDirectory;
        private readonly object _queueLock = new();
        private Task _writes = Task.CompletedTask;
        private const int MaximumBytes = 4 * 1024 * 1024;

        internal FlowLastRunCache(string projectRoot)
        {
            _root = Path.GetFullPath(projectRoot);
            _resultsDirectory = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowRunnerCache + "/last-results", _root);
        }

        internal static string SelectionKey(string projectRoot, string source, string caseId, string selectionId)
        {
            if (!source.StartsWith("csharp:", StringComparison.Ordinal))
            {
                source = Path.GetFullPath(Path.IsPathRooted(source) ? source : Path.Combine(projectRoot, source));
                if (Path.DirectorySeparatorChar == '\\') source = source.ToUpperInvariant();
            }
            return source + "\n" + caseId + "\n" + selectionId;
        }

        private string CachePath(string key)
        {
            using var hash = SHA256.Create();
            string name = string.Concat(hash.ComputeHash(Encoding.UTF8.GetBytes(key)).Select(value => value.ToString("x2")));
            return Path.Combine(_resultsDirectory, name + ".json");
        }

        internal Task<FlowLastRunRecord> LoadAsync(string key, CancellationToken token) => Task.Run(() => {
            token.ThrowIfCancellationRequested();
            var result = Read(key);
            token.ThrowIfCancellationRequested();
            return result;
        }, token);

        internal Task SaveAsync(FlowLastRunRecord record)
        {
            lock (_queueLock)
                return _writes = _writes.ContinueWith(previous => {
                    _ = previous.Exception;
                    FlowLastRunRecord existing = null;
                    try { existing = Read(record.selectionKey); }
                    catch (Exception error)
                    { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "读取旧的最近结果摘要失败，将以本次结果重建，runId=" + record.Result.runId, error); }
                    if (existing?.Result.finishedAtUtcMs > record.Result.finishedAtUtcMs) return;
                    if (existing?.Result.runId == record.Result.runId && existing.Result.summarySha256 == record.Result.summarySha256
                        && existing.Result.status == record.Result.status && existing.suite.terminal == record.suite.terminal
                        && existing.unavailableReason == record.unavailableReason) return;
                    string path = CachePath(record.selectionKey);
                    CheckPath(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            new DataContractJsonSerializer(typeof(FlowLastRunRecord)).WriteObject(stream, record);
                            if (stream.Length > MaximumBytes) throw new InvalidDataException("最近运行摘要超过大小限制。");
                            stream.Flush(true);
                        }
                        CheckPath(path);
                        if (File.Exists(path)) File.Replace(temporary, path, null);
                        else File.Move(temporary, path);
                    }
                    catch (Exception error)
                    {
                        try { if (File.Exists(temporary)) File.Delete(temporary); }
                        catch (Exception cleanup) { throw new AggregateException("保存最近结果摘要及清理临时文件失败：" + path, error, cleanup); }
                        throw;
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private FlowLastRunRecord Read(string key)
        {
            string path = CachePath(key);
            CheckPath(path);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > MaximumBytes) throw new InvalidDataException("最近运行摘要大小无效：" + path);
            var record = (FlowLastRunRecord)new DataContractJsonSerializer(typeof(FlowLastRunRecord)).ReadObject(stream);
            if (record == null || record.version != 1 || record.selectionKey != key || record.suite?.caseRuns?.Length != 1
                || string.IsNullOrEmpty(record.sourcePath) || string.IsNullOrEmpty(record.caseId) || string.IsNullOrEmpty(record.selectionId)
                || record.Result == null || record.Result.finishedAtUtcMs <= 0 || string.IsNullOrEmpty(record.Result.runId)
                || SelectionKey(_root, record.sourcePath, record.caseId, record.selectionId) != key
                || record.request != null && (string.IsNullOrEmpty(record.request.projectRoot)
                    || !string.Equals(Path.GetFullPath(record.request.projectRoot), _root,
                        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new InvalidDataException("最近运行摘要的来源、用例或项目身份无效：" + path);
            return record;
        }

        private void CheckPath(string path)
        {
            for (string current = path; current != _root; current = Path.GetDirectoryName(current))
            {
                if (string.IsNullOrEmpty(current)) throw new IOException("最近运行摘要路径超出项目。");
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("最近运行摘要不能通过符号链接读取或写入：" + current);
            }
        }
    }
}
