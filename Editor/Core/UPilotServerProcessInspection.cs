// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Xml;
using System.Runtime.ExceptionServices;
using System.Net.Http;

namespace CodingRiver.UPilot
{
    // Published inspection results contain no raw command line or writable process identity.
    internal sealed class UPilotServerProcessInfo
    {
        private readonly int[] _listeningPorts;
        private readonly int[] _associatedListeningProcessIds;
        internal int ProcessId { get; }
        internal string Name { get; }
        internal long CreatedAtTicks { get; }
        internal string ExecutablePath { get; }
        internal string EntryPath { get; }
        internal string CommandLine { get; }
        internal int[] ListeningPorts => (int[])_listeningPorts.Clone();
        internal bool PortsKnown { get; }
        internal bool IdentityVerified { get; }
        internal string Recognition { get; }
        internal string Diagnostic { get; }
        internal string ServerVersion { get; }
        internal string ProjectPath { get; }
        internal int ParentProcessId { get; }
        internal bool ParentProcessKnown { get; }
        internal int NativeHttpPort { get; }
        internal int[] AssociatedListeningProcessIds => (int[])_associatedListeningProcessIds.Clone();

        internal UPilotServerProcessInfo(int processId, string name, long createdAtTicks,
            string executablePath, string entryPath, string commandLine, int[] listeningPorts,
            bool portsKnown, bool identityVerified, string recognition = "", string diagnostic = "",
            int parentProcessId = 0, IEnumerable<int> associatedListeningProcessIds = null, bool parentProcessKnown = false,
            string serverVersion = "", string projectPath = "", int nativeHttpPort = -1)
        {
            NativeHttpPort = nativeHttpPort;
            ProcessId = processId;
            Name = name ?? "";
            CreatedAtTicks = createdAtTicks;
            ExecutablePath = executablePath ?? "";
            EntryPath = entryPath ?? "";
            CommandLine = UPilotServerProcessInspection.RedactCommandLine(commandLine);
            _listeningPorts = (listeningPorts ?? Array.Empty<int>()).Distinct().OrderBy(port => port).ToArray();
            PortsKnown = portsKnown;
            IdentityVerified = identityVerified;
            Recognition = recognition ?? "";
            Diagnostic = UPilotServerProcessInspection.RedactCommandLine(diagnostic);
            ServerVersion = serverVersion?.Trim() ?? "";
            ProjectPath = projectPath?.Trim() ?? "";
            ParentProcessId = parentProcessId;
            ParentProcessKnown = parentProcessKnown;
            _associatedListeningProcessIds = (associatedListeningProcessIds ?? Array.Empty<int>()).Distinct().OrderBy(pid => pid).ToArray();
        }
    }

    internal sealed class UPilotServerProcessScan
    {
        private readonly UPilotServerProcessInfo[] _processes;
        internal UPilotServerProcessInfo[] Processes => (UPilotServerProcessInfo[])_processes.Clone();
        internal bool Complete { get; }
        internal bool Supported { get; }
        internal bool CanEndSelected { get; }
        internal string Diagnostic { get; }
        internal string ScanId { get; }

        internal UPilotServerProcessScan(string scanId, IEnumerable<UPilotServerProcessInfo> processes,
            bool complete, bool supported, string diagnostic, bool canEndSelected = true)
        {
            CanEndSelected = canEndSelected;
            ScanId = scanId ?? "";
            _processes = (processes ?? Array.Empty<UPilotServerProcessInfo>()).ToArray();
            Complete = complete;
            Supported = supported;
            Diagnostic = UPilotServerProcessInspection.RedactCommandLine(diagnostic);
        }
    }

    // Transient process-query evidence, never published or retained by a window.
    internal sealed class UPilotServerProcessObservation
    {
        internal int ProcessId;
        internal int ParentProcessId;
        internal bool ParentProcessKnown;
        internal string Name = "";
        internal long CreatedAtTicks;
        internal string ExecutablePath = "";
        internal string CommandLine = "";
        internal bool HasExited;
        internal bool IdentityStable = true;
        internal Exception Exception;
        internal string Diagnostic = "";
    }

    // Read-only OS evidence. Admission, process termination and service state remain with the Manager.
    internal static class UPilotServerProcessInspection
    {
        internal const int ScanBudgetMs = 8000;
        internal const int MetadataBudgetMs = 2000;
        internal const int BatchSize = 256, BatchTimeoutMs = 2000;
        private const int MaximumBatchOutputChars = 32 * 1024 * 1024;
        private static readonly Regex SecretArgument = new Regex(
            @"(?<key>""?(?:--?|/)?[\w.-]*(?:token|secret|password|passwd|pwd|api[-_]?key|authorization|credential|access[-_]?key)[\w.-]*""?)(?<sep>\s*(?:=|:)\s*|\s+)(?:""(?:\\.|[^""\\])*(?:""|$)|'[^']*(?:'|$)|[^\s]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        private static readonly Regex AuthorizationValue = new Regex(
            @"(?<prefix>\b(?:proxy[-_])?authorization\b[""']?\s*[:=]?\s*[""']?(?:bearer|basic)\s+)[^\s""']+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal sealed class BatchRow
        {
            internal int ProcessId, ParentProcessId;
            internal string CommandLine = "";
        }

        internal sealed class BatchReadResult
        {
            internal Dictionary<int, BatchRow> Processes = new();
            internal Exception Exception;
            internal string Stage = "batch_query";
            internal long ElapsedMs;
            internal string SafeDetail = "";
            internal Exception CleanupException;
        }

        // Per-call observations only; no process control or public query API.
        internal sealed class Probes
        {
            internal Func<MonotonicProbeBudget, CancellationToken, IEnumerable<UPilotServerProcessObservation>> ReadProcesses;
            internal Func<MonotonicProbeBudget, CancellationToken, PortOwnershipReadResult> ReadPorts;
            internal Action<string, Exception> ReportFailure;
            internal Func<int[], MonotonicProbeBudget, CancellationToken, BatchReadResult> ReadBatch;
            internal Func<long> MonotonicClock;
            // A null test client deliberately disables network metadata probes.
            internal HttpClient MetadataClient;
        }

        internal static Task<UPilotServerProcessScan> ScanAsync(CancellationToken token = default, Probes probes = null)
        {
            if (probes != null && (probes.ReadProcesses == null || probes.ReadPorts == null))
                throw new ArgumentException("检查探针必须同时提供进程和监听端口读取。", nameof(probes));
            // Queueing and OS queries share this original budget; metadata gets a separate two seconds afterward.
            var budget = MonotonicProbeBudget.FromUtcDeadline(0, ScanBudgetMs, monotonicClock: probes?.MonotonicClock);
            var scanId = Guid.NewGuid().ToString("N");
            return Task.Run(async () => {
                var scan = Scan(scanId, budget, token, probes);
                return await ReadMetadataAsync(scan, token, probes).ConfigureAwait(false);
            }, token);
        }

        private static async Task<UPilotServerProcessScan> ReadMetadataAsync(UPilotServerProcessScan scan,
            CancellationToken token, Probes probes)
        {
            token.ThrowIfCancellationRequested();
            if (!scan.Supported || (probes != null && probes.MetadataClient == null)) return scan;
            var budget = MonotonicProbeBudget.FromUtcDeadline(0, MetadataBudgetMs,
                monotonicClock: probes?.MonotonicClock);
            var deadlineUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + budget.RemainingMilliseconds();
            HttpClient ownedClient = null;
            HttpClient client = null;
            try
            {
                ownedClient = probes == null
                    ? new HttpClient(UPilotMcpServerManager.CreateLoopbackStatusHandler()) { Timeout = Timeout.InfiniteTimeSpan }
                    : null;
                client = probes?.MetadataClient ?? ownedClient;
                var rows = await Task.WhenAll(scan.Processes.Select(ReadRowAsync)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new UPilotServerProcessScan(scan.ScanId, rows, scan.Complete, scan.Supported, scan.Diagnostic, scan.CanEndSelected);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                ReportMetadataFailure(0, 0, error);
                return scan;
            }
            finally
            {
                ownedClient?.Dispose();
                Logger.CloseDiagnostics("process-metadata|" + scan.ScanId);
            }

            async Task<UPilotServerProcessInfo> ReadRowAsync(UPilotServerProcessInfo row)
            {
                var port = ReadHttpListeningPort(row);
                if (port == 0) return row;
                try
                {
                    CheckBudget(budget, token);
                    using var response = await UPilotMcpServerManager.SendBoundedStatusAsync(client,
                        "http://127.0.0.1:" + port + "/health", deadlineUtcMs, token,
                        budget.RemainingMilliseconds()).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    // SendBoundedStatusAsync already buffered the entire body within the same deadline.
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    CheckBudget(budget, token);
                    var health = UnityEngine.JsonUtility.FromJson<UPilotServerHealth>(json);
                    if (health == null || health.server_pid != row.ProcessId) return row;
                    CheckBudget(budget, token);
                    return new UPilotServerProcessInfo(row.ProcessId, row.Name, row.CreatedAtTicks,
                        row.ExecutablePath, row.EntryPath, row.CommandLine, row.ListeningPorts, row.PortsKnown,
                        row.IdentityVerified, row.Recognition, row.Diagnostic, row.ParentProcessId,
                        row.AssociatedListeningProcessIds, row.ParentProcessKnown,
                        health.server_version, health.configured_project_path, row.NativeHttpPort);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    ReportMetadataFailure(row.ProcessId, port, error);
                    return row;
                }
            }

            void ReportMetadataFailure(int pid, int port, Exception error)
            {
                var context = "Server 进程元数据读取失败；scanId=" + scan.ScanId + "; PID=" + pid +
                    "; HTTP=" + port + "; remainingBudgetMs=" + budget.RemainingMilliseconds();
                var safe = SafeFailure(context, error);
                if (probes?.ReportFailure != null) probes.ReportFailure(context, safe);
                else Logger.ReportFailure("PROCESS", context, safe, "process-metadata|" + scan.ScanId);
            }
        }

        private static int ReadHttpListeningPort(UPilotServerProcessInfo row)
        {
            if (!row.IdentityVerified || !row.PortsKnown || row.ListeningPorts.Length == 0) return 0;
            if (row.NativeHttpPort >= 0)
                return row.ListeningPorts.Contains(row.NativeHttpPort) ? row.NativeHttpPort : 0;
            if (!UPilotMcpServerManager.TryMatchPortOwnerProcess(row.CommandLine, row.ExecutablePath,
                    out var entry, out var start) || entry == "upilot_mcp.main" ||
                !UPilotMcpServerManager.TryStopTokens(row.CommandLine, out var tokens) ||
                tokens.Skip(start).Any(value => value == "--")) return 0;
            var http = ReadDisplayPort(tokens, start, "--http-port");
            var ws = ReadDisplayPort(tokens, start, "--port");
            return http != ws && row.ListeningPorts.Contains(http) ? http : 0;
        }

        internal static int ReadDisplayPort(IReadOnlyList<string> tokens, int start, string name)
        {
            var found = 0;
            for (var i = start; i < tokens.Count; ++i)
            {
                // The Server accepts separate values. Ambiguous or unsupported forms stay unlabelled.
                if (tokens[i].StartsWith(name + "=", StringComparison.Ordinal)) return 0;
                if (tokens[i] != name) continue;
                if (found != 0 || ++i >= tokens.Count ||
                    !int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                    port < 1 || port > 65535) return 0;
                found = port;
            }
            return found;
        }

        internal static string RedactCommandLine(string commandLine)
        {
            if (string.IsNullOrEmpty(commandLine)) return "";
            try
            {
                var redacted = AuthorizationValue.Replace(commandLine, "${prefix}<redacted>");
                return SecretArgument.Replace(redacted, "${key}${sep}<redacted>");
            }
            catch (RegexMatchTimeoutException) { return "[内容已隐藏：无法安全脱敏]"; }
        }

        internal static bool SameIdentity(UPilotServerProcessInfo expected, UPilotServerProcessInfo actual) =>
            expected != null && actual != null && expected.IdentityVerified && actual.IdentityVerified &&
            expected.ProcessId > 4 && expected.ProcessId == actual.ProcessId && expected.CreatedAtTicks > 0 &&
            expected.CreatedAtTicks == actual.CreatedAtTicks && SamePath(expected.ExecutablePath, actual.ExecutablePath) &&
            SameEntry(expected.EntryPath, actual.EntryPath);

        // The caller retains the OS handle. No listening-port query or process effect is performed here.
        internal static UPilotServerProcessInfo InspectHeldTarget(UPilotMcpServerManager.ServerStopTarget target,
            MonotonicProbeBudget budget, CancellationToken token = default)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            var observation = ReadHeldTarget(target, budget, token, includeCommandLine: false);
            var info = BuildInfo(observation, null);
            if (observation.Exception != null && !info.IdentityVerified)
                throw SafeFailure("复核已持有的进程身份失败；PID=" + target.ProcessId, observation.Exception);
            return info;
        }

        private static UPilotServerProcessScan Scan(string scanId, MonotonicProbeBudget budget,
            CancellationToken token, Probes probes)
        {
            token.ThrowIfCancellationRequested();
#if UNITY_EDITOR_OSX
            if (probes == null) return ScanMac(scanId, budget, token);
#elif !UNITY_EDITOR_WIN
            if (probes == null)
                return new UPilotServerProcessScan(scanId, null, false, false, "当前平台未实现安全的 Server 进程检查。");
#endif
            var rows = new List<UPilotServerProcessInfo>();
            var diagnostics = new List<string>();
            var complete = true;
            var started = Stopwatch.GetTimestamp();
            void Fail(string stage, int pid, Exception error, string detail = "")
            {
                complete = false;
                var context = "Server 进程检查失败；scanId=" + scanId + "; stage=" + stage +
                    "; elapsedMs=" + Logger.LifecycleElapsedMs(started) + "; remainingBudgetMs=" + budget.RemainingMilliseconds() +
                    (pid > 0 ? "; PID=" + pid : "") +
                    (string.IsNullOrWhiteSpace(detail) ? "" : "; " + RedactCommandLine(detail));
                var safe = SafeFailure(context, error);
                diagnostics.Add(context + "; exceptionType=" + error.GetType().FullName);
                if (probes?.ReportFailure != null) probes.ReportFailure(context, safe);
                else Logger.ReportFailure("PROCESS", context, safe, "process-inspection|" + scanId);
            }

            var observations = new List<UPilotServerProcessObservation>();
            var held = new Dictionary<int, UPilotMcpServerManager.ServerStopTarget>();
            try
            {
                CheckBudget(budget, token);
                var processes = probes != null ? probes.ReadProcesses(budget, token) : ReadProcesses(budget, token, held);
                if (processes == null) throw new InvalidOperationException("进程枚举未返回结果。");
                foreach (var observation in processes)
                {
                    if (observation == null) { Fail("process", 0, new InvalidOperationException("进程观测缺失。")); continue; }
                    if (observations.Any(item => item.ProcessId == observation.ProcessId))
                    { Fail("duplicate_pid", observation.ProcessId, new InvalidOperationException("一次扫描出现重复 PID，保留首个快照。")); continue; }
                    observations.Add(observation);
                    CheckBudget(budget, token);
                }
                CheckBudget(budget, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                foreach (var target in held.Values)
                {
                    try { target.Dispose(); }
                    catch (Exception error) { Fail("release_identity_handle", target.ProcessId, error); }
                }
                Logger.CloseDiagnostics("process-inspection|" + scanId);
                throw;
            }
            catch (Exception error) { Fail("collect_processes", 0, error); }
            try
            {
                if (probes == null || probes.ReadBatch != null)
                    ReadBatches(observations, budget, token, probes?.ReadBatch, Fail);

            PortOwnershipReadResult ports = null;
            try
            {
                CheckBudget(budget, token);
                ports = probes != null ? probes.ReadPorts(budget, token) : UPilotPortOwnershipQuery.Read(budget, token);
                CheckBudget(budget, token);
                if (ports == null || !ports.Success)
                    Fail("listeners", 0, ports?.Exception ?? new InvalidOperationException("监听端口查询没有成功结果。"),
                        ports?.SafeDetail);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { ports = null; Fail("listeners", 0, error); }

            foreach (var observation in observations)
            {
                token.ThrowIfCancellationRequested();
                if (held.TryGetValue(observation.ProcessId, out var target))
                {
                    try
                    {
                        observation.HasExited = target.HasExited;
                        observation.IdentityStable = !observation.HasExited && target.CreatedAtTicks == observation.CreatedAtTicks;
                    }
                    catch (Exception error) { observation.IdentityStable = false; observation.Exception = error; }
                }
                if (observation.Exception != null) Fail("process", observation.ProcessId, observation.Exception);
                if (observation.HasExited) continue;
                var row = BuildInfo(observation, ports);
                // Publish collected EXE identities even after the query budget expires. No new query occurs here.
                if (row.EntryPath.Length == 0) continue;
                if (!row.IdentityVerified)
                    Fail("identity", row.ProcessId, new InvalidOperationException("进程创建身份已变化或尚未核实。"));
                rows.Add(row);
            }
            }
            finally
            {
                foreach (var target in held.Values)
                {
                    try { target.Dispose(); }
                    catch (Exception error) { Fail("release_identity_handle", target.ProcessId, error); }
                }
                Logger.CloseDiagnostics("process-inspection|" + scanId);
            }
            return new UPilotServerProcessScan(scanId, Associate(rows, observations), complete, true,
                string.Join("\n", diagnostics));
        }

#if UNITY_EDITOR_OSX
        private static UPilotServerProcessScan ScanMac(string scanId, MonotonicProbeBudget budget, CancellationToken token)
        {
            var rows = new List<UPilotServerProcessInfo>();
            var failures = new List<string>();
            var scope = "process-inspection|" + scanId;
            void Fail(int pid, Exception error)
            {
                var detail = $"Darwin 用户进程检查未完成 PID={pid} scanId={scanId}";
                failures.Add(detail);
                Logger.ReportFailure("PROCESS", detail, SafeFailure(detail, error), scope);
            }
            try
            {
                foreach (var pid in DarwinProcessEvidence.ListUserProcesses(budget))
                {
                    CheckBudget(budget, token);
                    try
                    {
                        var name = DarwinProcessEvidence.ReadName(pid);
                        if (!UPilotMcpServerManager.IsServerProcessCandidateImage(name)) continue;
                        var before = DarwinProcessEvidence.ReadIdentity(pid);
                        if (!before.alive || !UPilotMcpServerManager.IsServerProcessCandidateImage(before.executable)) continue;
                        var args = DarwinProcessEvidence.ReadArguments(pid);
                        if (args.Length == 0) continue;
                        var executableMatches = Path.IsPathRooted(args[0])
                            ? DarwinProcessEvidence.RealPath(args[0]) == DarwinProcessEvidence.RealPath(before.executable)
                            : args[0] == Path.GetFileName(before.executable);
                        if (!executableMatches) continue;
                        string entry = before.executable;
                        int argumentsStart = 1;
                        var isWorker = Path.GetFileName(entry) == "upilot-mcp-server";
                        if (!isWorker && (!UPilotMcpServerManager.IsStopPythonImage(before.executable) ||
                            !UPilotMcpServerManager.TryMatchPythonInvocation(args, out entry, out argumentsStart))) continue;
                        int http = ReadDisplayPort(args, argumentsStart, "--http-port");
                        int ws = ReadDisplayPort(args, argumentsStart, "--port");
                        var ports = DarwinProcessEvidence.ReadListeningPorts(pid, budget, token);
                        var after = DarwinProcessEvidence.ReadIdentity(pid);
                        if (!after.alive) continue;
                        if (before.createdAt != after.createdAt || before.executable != after.executable)
                            throw new InvalidOperationException("Darwin 进程身份在检查期间变化。");
                        CheckBudget(budget, token);
                        rows.Add(new UPilotServerProcessInfo(pid, name, before.createdAt, before.executable, entry,
                            DarwinProcessEvidence.DisplayArguments(args), ports.ToArray(), true, true,
                            isWorker ? "macOS 独立服务" : "Python 实际执行入口", parentProcessId: before.parentPid,
                            parentProcessKnown: true, nativeHttpPort: http == ws ? 0 : http));
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (TimeoutException) { throw; }
                    catch (Exception error) { Fail(pid, error); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { Fail(0, error); }
            finally { Logger.CloseDiagnostics(scope); }
            return new UPilotServerProcessScan(scanId, rows, failures.Count == 0, true,
                string.Join("\n", failures), canEndSelected: false);
        }
#endif

        private static UPilotServerProcessInfo BuildInfo(UPilotServerProcessObservation observation, PortOwnershipReadResult ports)
        {
            var recognized = UPilotMcpServerManager.TryMatchPortOwnerProcess(observation.CommandLine,
                observation.ExecutablePath, out var entry);
            var verified = recognized && !observation.HasExited && observation.IdentityStable &&
                           observation.ProcessId > 4 && observation.CreatedAtTicks > 0;
            var known = ports?.Success == true;
            var listening = known && ports.PortsByPid.TryGetValue(observation.ProcessId, out var found)
                ? found.ToArray() : Array.Empty<int>();
            var basis = !recognized ? "未识别" : string.Equals(entry, observation.ExecutablePath, PathComparison)
                ? "真实 Server EXE 映像" : entry == "upilot_mcp.mcp_main" || entry == "upilot_mcp.main"
                    ? "Python 实际执行模块" : "Python 实际执行脚本";
            var diagnostic = observation.HasExited ? "原进程已退出。" : !observation.IdentityStable
                ? "进程身份已变化，未授权结束。" : observation.Diagnostic;
            return new UPilotServerProcessInfo(observation.ProcessId, observation.Name, observation.CreatedAtTicks,
                observation.ExecutablePath, recognized ? entry : "", observation.CommandLine, listening, known,
                verified, basis, diagnostic, verified && observation.ParentProcessKnown ? observation.ParentProcessId : 0,
                parentProcessKnown: verified && observation.ParentProcessKnown);
        }

        private static IEnumerable<UPilotServerProcessObservation> ReadProcesses(MonotonicProbeBudget budget,
            CancellationToken token, Dictionary<int, UPilotMcpServerManager.ServerStopTarget> held)
        {
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    CheckBudget(budget, token);
                    UPilotServerProcessObservation observation = null;
                    try
                    {
                        var pid = process.Id;
                        var name = process.ProcessName;
                        if (!UPilotMcpServerManager.IsServerProcessCandidateImage(name)) continue;
                        var target = UPilotMcpServerManager.ServerStopTarget.OpenForInspection(pid);
                        if (target == null) continue;
                        held.Add(pid, target);
                        observation = new UPilotServerProcessObservation { ProcessId = pid,
                            ExecutablePath = target.ExecutablePath, Name = Path.GetFileNameWithoutExtension(target.ExecutablePath),
                            CreatedAtTicks = target.CreatedAtTicks, HasExited = target.HasExited };
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        observation = new UPilotServerProcessObservation { ProcessId = process.Id,
                            IdentityStable = false, Exception = error };
                    }
                    if (observation != null) yield return observation;
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        private static void ReadBatches(List<UPilotServerProcessObservation> observations,
            MonotonicProbeBudget budget,
            CancellationToken token, Func<int[], MonotonicProbeBudget, CancellationToken, BatchReadResult> query,
            Action<string, int, Exception, string> fail)
        {
            var candidates = observations.Where(item => !item.HasExited && item.Exception == null &&
                UPilotMcpServerManager.IsServerProcessCandidateImage(item.ExecutablePath)).ToArray();
            // Never retain old parameter evidence when a fresh batch was requested.
            foreach (var item in candidates) { item.CommandLine = ""; item.ParentProcessId = 0; item.ParentProcessKnown = false; }
            for (var offset = 0; offset < candidates.Length; offset += BatchSize)
            {
                token.ThrowIfCancellationRequested();
                var group = candidates.Skip(offset).Take(BatchSize).ToArray();
                var groupBudget = budget.Cap(BatchTimeoutMs);
                var started = Stopwatch.GetTimestamp();
                var result = new BatchReadResult();
                try
                {
                    CheckBudget(groupBudget, token);
                    result = query != null ? query(group.Select(item => item.ProcessId).ToArray(), groupBudget, token) :
                        QueryBatch(group.Select(item => item.ProcessId).ToArray(), groupBudget, token);
                    if (result == null) throw new InvalidOperationException("批量进程查询未返回结果。");
                    if (result.CleanupException != null && token.IsCancellationRequested)
                        fail("batch_cleanup", 0, result.CleanupException, result.SafeDetail);
                    token.ThrowIfCancellationRequested();
                    if (result.Exception != null) ExceptionDispatchInfo.Capture(result.Exception).Throw();
                    CheckBudget(groupBudget, token);
                    if (result.Processes == null || result.Processes.Any(pair => pair.Value == null || pair.Value.ParentProcessId < 0 ||
                        pair.Key != pair.Value.ProcessId || !group.Any(item => item.ProcessId == pair.Key)))
                        throw new InvalidDataException("批量进程查询返回不匹配的 PID。");
                    // Commit evidence only after the complete batch has passed validation.
                    if (group.Any(item => !result.Processes.ContainsKey(item.ProcessId)))
                        throw new InvalidDataException("批量查询缺少候选进程参数；本组条目保持未知。");
                    foreach (var item in group)
                    {
                        if (result.Processes.TryGetValue(item.ProcessId, out var row))
                        { item.CommandLine = row.CommandLine ?? ""; item.ParentProcessId = row.ParentProcessId; item.ParentProcessKnown = true; }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    foreach (var item in group)
                    { item.CommandLine = ""; item.ParentProcessId = 0; item.ParentProcessKnown = false; }
                    fail(result?.Stage ?? "batch_query", 0, error, "batch=" + (offset / BatchSize + 1) +
                        "; candidates=" + group.Length + "; batchElapsedMs=" + Logger.LifecycleElapsedMs(started) +
                        "; remainingMs=" + budget.RemainingMilliseconds() + "; " + result?.SafeDetail);
                }
                finally
                {
                    foreach (var item in group)
                    {
                        if (!item.ParentProcessKnown) item.Diagnostic = "启动参数与父进程未知；批量查询未取得有效结果。";
                    }
                }
                if (budget.RemainingMilliseconds() != 0) continue;
                foreach (var item in candidates.Skip(offset + group.Length))
                { item.Diagnostic = "启动参数与父进程未知；原定扫描期限已到。"; }
                break;
            }
        }

        private static BatchReadResult QueryBatch(int[] processIds, MonotonicProbeBudget budget, CancellationToken token)
        {
            var result = new BatchReadResult { Stage = "batch_start" };
            var started = Stopwatch.GetTimestamp();
            Process helper = null;
            try
            {
                CheckBudget(budget, token);
                // Numeric IDs only. This scan-specific helper never changes any inspected process.
                helper = Process.Start(new ProcessStartInfo {
                    FileName = "wmic", Arguments = "process where \"(" +
                        string.Join(" or ", processIds.Select(pid => "ProcessId=" + pid.ToString(CultureInfo.InvariantCulture))) +
                        ")\" get ProcessId,ParentProcessId,CommandLine /format:rawxml",
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                });
                if (helper == null) throw new InvalidOperationException("批量进程查询没有返回辅助进程。");
                result.SafeDetail = "helperPid=" + helper.Id;
                var stdout = ReadBatchStream(helper.StandardOutput);
                var stderr = ReadBatchStream(helper.StandardError);
                _ = stdout.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                _ = stderr.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                result.Stage = "batch_exit";
                if (!UPilotMcpServerManager.WaitForProcessQuery(() => helper.WaitForExit(0), budget, token))
                    throw new TimeoutException("批量进程查询超过本组期限。");
                result.SafeDetail += "; exitCode=" + helper.ExitCode;
                if (helper.ExitCode != 0) throw new InvalidOperationException("批量进程查询退出失败；exitCode=" + helper.ExitCode);
                result.Stage = "batch_output";
                if (!UPilotMcpServerManager.WaitForProcessQuery(() => stdout.IsCompleted && stderr.IsCompleted, budget, token))
                    throw new TimeoutException("批量进程查询输出超过本组期限。");
                var output = stdout.GetAwaiter().GetResult();
                // Observe stderr without logging raw output (which may contain credentials).
                result.SafeDetail += "; stdoutChars=" + output.Length + "; stderrChars=" + stderr.GetAwaiter().GetResult().Length;
                result.Stage = "batch_parse";
                CheckBudget(budget, token);
                result.Processes = ParseBatchOutput(output, processIds);
                CheckBudget(budget, token);
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested) { result.Exception = error; }
            catch (Exception error) { result.Exception = error; result.Processes.Clear(); }
            finally
            {
                if (helper != null)
                {
                    try
                    {
                        if (!helper.HasExited)
                        {
                            helper.Kill(); // Only the query helper owned by this invocation.
                            var remaining = budget.RemainingMilliseconds(250);
                            if (remaining > 0 ? !helper.WaitForExit(remaining) : !helper.HasExited)
                                throw new TimeoutException("批量查询辅助进程清理超时。");
                        }
                    }
                    catch (Exception error)
                    {
                        result.CleanupException = error;
                        result.Exception = result.Exception == null ? error : new AggregateException(result.Exception, error);
                    }
                    try { helper.Dispose(); }
                    catch (Exception error)
                    {
                        result.CleanupException = result.CleanupException == null ? error : new AggregateException(result.CleanupException, error);
                        result.Exception = result.Exception == null ? error : new AggregateException(result.Exception, error);
                    }
                }
                if (result.Exception != null) result.Processes.Clear();
                result.ElapsedMs = Logger.LifecycleElapsedMs(started);
            }
            return result;
        }

        private static async Task<string> ReadBatchStream(StreamReader stream)
        {
            var output = new StringBuilder();
            var buffer = new char[2048];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read == 0) return output.ToString();
                if (output.Length > MaximumBatchOutputChars - read)
                    throw new InvalidDataException("批量进程查询输出超过长度上限。");
                output.Append(buffer, 0, read);
            }
        }

        internal static Dictionary<int, BatchRow> ParseBatchOutput(string output, IEnumerable<int> requestedIds)
        {
            if (string.IsNullOrWhiteSpace(output) || output.Length > MaximumBatchOutputChars)
                throw new InvalidDataException("批量进程查询输出为空或超出长度上限。");
            var requested = new HashSet<int>(requestedIds);
            var document = new XmlDocument { XmlResolver = null };
            using var text = new StringReader(output.Trim().TrimStart('\uFEFF').TrimStart());
            using var reader = XmlReader.Create(text, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumBatchOutputChars,
            });
            document.Load(reader);
            if (document.DocumentElement?.Name != "COMMAND" || document.SelectNodes("/COMMAND/RESULTS/CIM").Count != 1 ||
                document.SelectNodes("//ERROR").Count != 0)
                throw new InvalidDataException("批量进程查询 XML 结构无效。");
            var result = new Dictionary<int, BatchRow>();
            var instances = document.SelectNodes("/COMMAND/RESULTS/CIM/INSTANCE");
            if (document.SelectNodes("//INSTANCE").Count != instances.Count)
                throw new InvalidDataException("批量进程查询包含非预期嵌套实例。");
            foreach (XmlElement instance in instances)
            {
                if (instance.GetAttribute("CLASSNAME") != "Win32_Process")
                    throw new InvalidDataException("批量进程查询返回非进程实例。");
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (XmlNode node in instance.ChildNodes)
                {
                    if (node is not XmlElement property) continue;
                    var name = property.GetAttribute("NAME");
                    if (property.Name != "PROPERTY" || (name != "ProcessId" && name != "ParentProcessId" && name != "CommandLine") ||
                        values.ContainsKey(name) || property.ChildNodes.OfType<XmlElement>().Any(element => element.Name != "VALUE") ||
                        property.SelectNodes("VALUE").Count > 1)
                        throw new InvalidDataException("批量进程查询属性结构无效。");
                    var value = property.SelectSingleNode("VALUE");
                    if (value?.ChildNodes.OfType<XmlElement>().Any() == true)
                        throw new InvalidDataException("批量进程查询属性值结构无效。");
                    values.Add(name, value?.InnerText ?? "");
                }
                if (values.Count != 3 || !int.TryParse(values["ProcessId"], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                    !int.TryParse(values["ParentProcessId"], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) ||
                    pid <= 4 || parent < 0 || !requested.Contains(pid) || result.ContainsKey(pid))
                    throw new InvalidDataException("批量进程查询身份字段无效或重复。");
                result.Add(pid, new BatchRow { ProcessId = pid, ParentProcessId = parent, CommandLine = values["CommandLine"] });
            }
            return result;
        }

        private static IEnumerable<UPilotServerProcessInfo> Associate(List<UPilotServerProcessInfo> rows,
            List<UPilotServerProcessObservation> observations)
        {
            var byPid = rows.ToDictionary(item => item.ProcessId);
            var children = new Dictionary<int, List<int>>();
            foreach (var observation in observations)
            {
                if (!byPid.TryGetValue(observation.ProcessId, out var child) ||
                    !observation.ParentProcessKnown ||
                    !byPid.TryGetValue(observation.ParentProcessId, out var parent) || child.ProcessId == parent.ProcessId ||
                    !child.IdentityVerified || !parent.IdentityVerified || !child.PortsKnown || !parent.PortsKnown ||
                    child.ListeningPorts.Length == 0 || parent.ListeningPorts.Length != 0 ||
                    parent.CreatedAtTicks > child.CreatedAtTicks || !SameEntry(parent.EntryPath, child.EntryPath) ||
                    ((!IsFullyQualifiedAssociationPath(parent.EntryPath) || !IsFullyQualifiedAssociationPath(child.EntryPath)) &&
                        child.EntryPath != "upilot_mcp.mcp_main" && child.EntryPath != "upilot_mcp.main") ||
                    (!IsFullyQualifiedAssociationPath(child.EntryPath) && !SamePath(parent.ExecutablePath, child.ExecutablePath))) continue;
                if (!children.TryGetValue(parent.ProcessId, out var list)) children.Add(parent.ProcessId, list = new List<int>());
                list.Add(child.ProcessId);
            }
            return rows.OrderBy(item => item.ProcessId).Select(item =>
                !children.ContainsKey(item.ProcessId) ? item :
                new UPilotServerProcessInfo(item.ProcessId, item.Name, item.CreatedAtTicks, item.ExecutablePath,
                    item.EntryPath, item.CommandLine, item.ListeningPorts, item.PortsKnown, item.IdentityVerified,
                    item.Recognition, item.Diagnostic, item.ParentProcessId,
                    children.TryGetValue(item.ProcessId, out var list) ? list : null, item.ParentProcessKnown,
                    item.ServerVersion, item.ProjectPath));
        }

        private static bool IsFullyQualifiedAssociationPath(string entry) =>
            Path.IsPathRooted(entry) &&
            // Windows roots C: and \ still depend on the inspected process's current directory or drive.
            (Path.DirectorySeparatorChar != '\\' || Path.GetPathRoot(entry).Length > 2);

        private static UPilotServerProcessObservation ReadHeldTarget(UPilotMcpServerManager.ServerStopTarget target,
            MonotonicProbeBudget budget, CancellationToken token, bool includeCommandLine = true)
        {
            CheckBudget(budget, token);
            var observation = new UPilotServerProcessObservation { ProcessId = target.ProcessId,
                ExecutablePath = target.ExecutablePath, Name = Path.GetFileNameWithoutExtension(target.ExecutablePath) };
            if (target.HasExited) { observation.HasExited = true; return observation; }
            observation.CreatedAtTicks = target.CreatedAtTicks;
            if (!UPilotMcpServerManager.IsServerProcessCandidateImage(target.ExecutablePath)) return observation;
            // EXE identity is the held image itself. Parameters are display evidence only; Python still
            // requires its actual executed script/module during every identity verification.
            if (includeCommandLine || !UPilotMcpServerManager.TryMatchPortOwnerProcess("", target.ExecutablePath, out _))
            {
                var command = UPilotMcpServerManager.ProbeProcessCommandLine(target.ProcessId, budget,
                    diagnosticScope: "process-inspection-command|" + target.ProcessId, token: token, helperTimeoutMs: 1000);
                if (command.Succeeded) observation.CommandLine = command.CommandLine;
                else
                {
                    observation.Exception = command.Exception ?? new InvalidOperationException("启动参数查询失败；" + command.SafeDetail);
                    observation.Diagnostic = "启动参数未知；" + command.SafeDetail;
                }
            }
            CheckBudget(budget, token);
            observation.HasExited = target.HasExited;
            observation.IdentityStable = !observation.HasExited && target.CreatedAtTicks == observation.CreatedAtTicks;
            return observation;
        }

        private static Exception SafeFailure(string context, Exception error)
        {
            // Original messages can contain raw arguments. Retain every causal type/code/stack without messages.
            var evidence = new StringBuilder(context);
            AppendSafeException(evidence, error, 0);
            return new InvalidOperationException(evidence.ToString());
        }

        private static void AppendSafeException(StringBuilder evidence, Exception error, int depth)
        {
            if (error == null) return;
            evidence.Append("\n").Append(' ', depth * 2).Append("exceptionType=")
                .Append(error.GetType().FullName).Append(" hResult=0x").Append(error.HResult.ToString("X8"));
            if (error is System.ComponentModel.Win32Exception native)
                evidence.Append(" nativeErrorCode=").Append(native.NativeErrorCode);
            if (error is XmlException xml)
                evidence.Append(" line=").Append(xml.LineNumber).Append(" position=").Append(xml.LinePosition);
            if (!string.IsNullOrWhiteSpace(error.StackTrace))
                evidence.Append("\nOriginal stack:\n").Append(RedactCommandLine(error.StackTrace));
            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions) AppendSafeException(evidence, inner, depth + 1);
            }
            else if (error.InnerException != null) AppendSafeException(evidence, error.InnerException, depth + 1);
        }

        private static void CheckBudget(MonotonicProbeBudget budget, CancellationToken token)
        { token.ThrowIfCancellationRequested(); budget.ThrowIfExpired("进程检查已达到原定总期限。"); }

        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try { return Path.IsPathRooted(left) && Path.IsPathRooted(right) &&
                string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison); }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }
        private static bool SameEntry(string left, string right) =>
            !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
            (Path.IsPathRooted(left) || Path.IsPathRooted(right) ? SamePath(left, right) :
                string.Equals(left, right, StringComparison.Ordinal));
    }
}
