// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal enum UPilotServerProcessCleanupStatus { Terminated, AlreadyExited, Skipped, Failed, Unknown }

    internal sealed class UPilotServerProcessCleanupResult
    {
        internal int ProcessId { get; }
        internal long CreatedAtTicks { get; }
        internal UPilotServerProcessCleanupStatus Status { get; }
        internal string Message { get; }
        internal UPilotServerProcessCleanupResult(int processId, long createdAtTicks,
            UPilotServerProcessCleanupStatus status, string message)
        { ProcessId = processId; CreatedAtTicks = createdAtTicks; Status = status; Message = message ?? ""; }
    }

    public sealed partial class UPilotMcpServerManager
    {
        // Frozen command arguments, owned and persisted by the ordinary Stop operation.
        [Serializable]
        private sealed class SelectedProcessIdentity
        {
            public int processId;
            public long createdAtTicks;
            public string executablePath, entryPath;
            internal bool IsValid => processId > 4 && createdAtTicks > 0 &&
                !string.IsNullOrWhiteSpace(executablePath) && System.IO.Path.IsPathRooted(executablePath) &&
                !string.IsNullOrWhiteSpace(entryPath);
            internal static SelectedProcessIdentity From(UPilotServerProcessInfo value) => new SelectedProcessIdentity {
                processId = value.ProcessId, createdAtTicks = value.CreatedAtTicks,
                executablePath = value.ExecutablePath, entryPath = value.EntryPath
            };
            internal SelectedProcessIdentity Copy() => (SelectedProcessIdentity)MemberwiseClone();
            internal UPilotServerProcessInfo ToInfo() => new UPilotServerProcessInfo(processId, "", createdAtTicks,
                executablePath, entryPath, "", Array.Empty<int>(), false, true);
        }

        // Per-call OS seams. They carry no service state and are never retained across calls or reloads.
        internal abstract class InspectedProcessTarget : IDisposable
        {
            internal abstract UPilotServerProcessInfo ReadIdentity(MonotonicProbeBudget budget, CancellationToken token);
            internal abstract bool HasExited { get; }
            internal abstract void Terminate();
            public abstract void Dispose();
        }
        internal sealed class ProcessCleanupProbes
        {
            internal Func<UPilotServerProcessInfo, MonotonicProbeBudget, CancellationToken, InspectedProcessTarget> OpenTarget;
            internal Func<UPilotServerProcessInfo, bool> IsCurrentEndpoint;
            internal Func<IReadOnlyList<UPilotServerProcessInfo>, CancellationToken, Task<LifecycleOutcome>> StopCurrentTargets;
        }
        private sealed class HeldCleanupTarget : InspectedProcessTarget
        {
            private readonly ServerStopTarget _target;
            internal HeldCleanupTarget(ServerStopTarget target) { _target = target; }
            internal override UPilotServerProcessInfo ReadIdentity(MonotonicProbeBudget budget, CancellationToken token) =>
                UPilotServerProcessInspection.InspectHeldTarget(_target, budget, token);
            internal override bool HasExited => _target.HasExited;
            internal override void Terminate() => _target.Terminate();
            public override void Dispose() => _target.Dispose();
        }

        internal Task<UPilotServerProcessCleanupResult[]> EndInspectedProcessesAsync(
            IReadOnlyList<UPilotServerProcessInfo> frozenTargets, CancellationToken token = default) =>
            EndInspectedProcessesAsync(frozenTargets, null, token);

        private sealed class CleanupCandidate
        {
            internal UPilotServerProcessInfo Expected;
            internal InspectedProcessTarget Target;
            internal bool Current, Dispatched;
            internal UPilotServerProcessCleanupResult Result;
            internal void Finish(UPilotServerProcessCleanupStatus status, string message) => Result =
                new UPilotServerProcessCleanupResult(Expected?.ProcessId ?? 0, Expected?.CreatedAtTicks ?? 0, status, message);
        }

        internal async Task<UPilotServerProcessCleanupResult[]> EndInspectedProcessesAsync(
            IReadOnlyList<UPilotServerProcessInfo> frozenTargets, ProcessCleanupProbes probes, CancellationToken token = default)
        {
            // Membership is copied before the first await. No scan or recursive process discovery follows it.
            var targets = frozenTargets?.ToArray() ?? Array.Empty<UPilotServerProcessInfo>();
            var candidates = targets.Select(target => new CleanupCandidate { Expected = target }).ToArray();
            var seen = new HashSet<int>();
            try
            {
                foreach (var candidate in candidates)
                {
                    var expected = candidate.Expected;
                    if (expected == null || !expected.IdentityVerified || !SelectedProcessIdentity.From(expected).IsValid || !seen.Add(expected.ProcessId))
                    {
                        candidate.Finish(UPilotServerProcessCleanupStatus.Skipped, "进程身份未核实或本批次已处理该 PID；未终止。");
                        continue;
                    }
                    await PrepareCleanupCandidateAsync(candidate, probes, token);
                }
                // One exact Stop covers the selected current-endpoint subset. A first partial Stop must
                // not strand a second selected endpoint owner behind its pending port-release effect.
                await EndCurrentCleanupCandidatesAsync(candidates.Where(candidate => candidate.Result == null && candidate.Current).ToArray(), probes, token);
                foreach (var candidate in candidates.Where(candidate => candidate.Result == null))
                    await EndForeignCleanupCandidateAsync(candidate, probes, token);
            }
            finally
            {
                foreach (var candidate in candidates)
                {
                    try { candidate.Target?.Dispose(); }
                    catch (Exception error) { FailCleanupCandidate(candidate, "release_handle", error); }
                }
            }
            return candidates.Select(candidate => candidate.Result).ToArray();
        }

        private async Task PrepareCleanupCandidateAsync(CleanupCandidate candidate, ProcessCleanupProbes probes, CancellationToken token)
        {
            var stage = "open_handle";
            try
            {
                token.ThrowIfCancellationRequested();
                var budget = MonotonicProbeBudget.FromUtcDeadline(0, 8000);
                candidate.Target = await Task.Run(() => probes?.OpenTarget != null
                    ? probes.OpenTarget(candidate.Expected, budget, token) : OpenCleanupTarget(candidate.Expected), token);
                stage = "verify_identity";
                if (!await VerifyCleanupCandidateAsync(candidate, budget, token)) return;
                stage = "classify_endpoint";
                candidate.Current = await IsCurrentCleanupEndpointAsync(candidate, probes, budget, token);
            }
            catch (OperationCanceledException) { CancelCleanupCandidate(candidate); }
            catch (Exception error) { FailCleanupCandidate(candidate, stage, error); }
        }

        private static async Task<bool> VerifyCleanupCandidateAsync(CleanupCandidate candidate, MonotonicProbeBudget budget, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Target == null || candidate.Target.HasExited)
            {
                candidate.Finish(UPilotServerProcessCleanupStatus.AlreadyExited, "原进程已退出。");
                return false;
            }
            var actual = await Task.Run(() => candidate.Target.ReadIdentity(budget, token), token);
            if (candidate.Target.HasExited)
            {
                candidate.Finish(UPilotServerProcessCleanupStatus.AlreadyExited, "原进程已退出。");
                return false;
            }
            if (actual?.IdentityVerified != true || !UPilotServerProcessInspection.SameIdentity(candidate.Expected, actual))
            {
                candidate.Finish(UPilotServerProcessCleanupStatus.Skipped, "PID、创建时间、镜像或实际执行入口已变化；未终止。");
                return false;
            }
            return true;
        }

        private Task<bool> IsCurrentCleanupEndpointAsync(CleanupCandidate candidate, ProcessCleanupProbes probes,
            MonotonicProbeBudget budget, CancellationToken token) => probes?.IsCurrentEndpoint != null
            ? Task.FromResult(probes.IsCurrentEndpoint(candidate.Expected))
            : Task.Run(() => IsCurrentCleanupEndpoint(candidate.Expected, budget), token);

        private async Task EndCurrentCleanupCandidatesAsync(CleanupCandidate[] frozenCurrent,
            ProcessCleanupProbes probes, CancellationToken token)
        {
            var ready = new List<CleanupCandidate>();
            foreach (var candidate in frozenCurrent)
            {
                try
                {
                    var budget = MonotonicProbeBudget.FromUtcDeadline(0, 8000);
                    if (!await VerifyCleanupCandidateAsync(candidate, budget, token)) continue;
                    candidate.Current = await IsCurrentCleanupEndpointAsync(candidate, probes, budget, token);
                    if (candidate.Current) ready.Add(candidate); // A changed owner is removed, never replaced or added.
                }
                catch (OperationCanceledException) { CancelCleanupCandidate(candidate); }
                catch (Exception error) { FailCleanupCandidate(candidate, "verify_before_fsm_stop", error); }
            }
            if (ready.Count == 0) return;
            try
            {
                token.ThrowIfCancellationRequested();
                var selected = ready.Select(candidate => candidate.Expected).ToArray();
                foreach (var candidate in ready) candidate.Dispatched = true;
                var outcome = await (probes?.StopCurrentTargets != null
                    ? probes.StopCurrentTargets(selected, token) : StopInspectedCurrentProcessesAsync(selected, token));
                foreach (var candidate in ready)
                {
                    try
                    {
                        var observation = MonotonicProbeBudget.FromUtcDeadline(0, 8000);
                        while (!candidate.Target.HasExited && observation.RemainingMilliseconds() > 0)
                            await Task.Delay(50, token);
                        if (candidate.Target.HasExited)
                            candidate.Finish(UPilotServerProcessCleanupStatus.Terminated, "选中进程已退出；当前端点 Stop 结果=" + outcome + "。");
                        else
                        {
                            Logger.LogError("PROCESS", "[UPilot] 选中进程退出未确认；PID=" + candidate.Expected.ProcessId + "; stage=fsm_stop; outcome=" + outcome);
                            candidate.Finish(outcome == LifecycleOutcome.Running || outcome == LifecycleOutcome.TimedOut
                                ? UPilotServerProcessCleanupStatus.Unknown : UPilotServerProcessCleanupStatus.Failed,
                                "选中进程退出未确认；当前端点 Stop 结果=" + outcome + "。");
                        }
                    }
                    catch (OperationCanceledException) { CancelCleanupCandidate(candidate); }
                    catch (Exception error) { FailCleanupCandidate(candidate, "observe_fsm_stop", error); }
                }
            }
            catch (OperationCanceledException) { foreach (var candidate in ready.Where(candidate => candidate.Result == null)) CancelCleanupCandidate(candidate); }
            catch (Exception error) { foreach (var candidate in ready.Where(candidate => candidate.Result == null)) FailCleanupCandidate(candidate, "fsm_stop", error); }
        }

        private async Task EndForeignCleanupCandidateAsync(CleanupCandidate candidate, ProcessCleanupProbes probes, CancellationToken token)
        {
            var stage = "verify_before_terminate";
            try
            {
                var budget = MonotonicProbeBudget.FromUtcDeadline(0, 8000);
                if (!await VerifyCleanupCandidateAsync(candidate, budget, token)) return;
                stage = "classify_before_terminate";
                if (await IsCurrentCleanupEndpointAsync(candidate, probes, budget, token))
                {
                    candidate.Finish(UPilotServerProcessCleanupStatus.Skipped, "当前端点归属已变化；未追加到已冻结的 Stop 集合。");
                    return;
                }
                token.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("选中进程清理的原探测期限已到。");
                stage = "terminate";
                candidate.Dispatched = true; // An uncertain reply never authorizes a second call.
                await Task.Run(() => candidate.Target.Terminate(), token);
                stage = "observe_exit";
                while (!candidate.Target.HasExited)
                {
                    budget.ThrowIfExpired("选中进程退出尚未确认；未重复终止。");
                    await Task.Delay(50, token);
                }
                candidate.Finish(UPilotServerProcessCleanupStatus.Terminated, "选中进程已退出。");
            }
            catch (OperationCanceledException) { CancelCleanupCandidate(candidate); }
            catch (Exception error) { FailCleanupCandidate(candidate, stage, error); }
        }

        private static void CancelCleanupCandidate(CleanupCandidate candidate) => candidate.Finish(
            candidate.Dispatched ? UPilotServerProcessCleanupStatus.Unknown : UPilotServerProcessCleanupStatus.Skipped,
            candidate.Dispatched ? "已取消等待；原终止结果未知，未重放。" : "已取消；未派发终止。");

        private static void FailCleanupCandidate(CleanupCandidate candidate, string stage, Exception error)
        {
            Logger.WriteDiagnostic(Logger.LogLevel.Exception, "PROCESS", "[UPilot] 选中进程清理失败；PID=" + (candidate.Expected?.ProcessId ?? 0) + "; stage=" + stage + "\n" +
                UPilotServerProcessInspection.RedactCommandLine(error.ToString()), Logger.MinLevel);
            candidate.Finish(candidate.Dispatched && error is TimeoutException ? UPilotServerProcessCleanupStatus.Unknown
                : UPilotServerProcessCleanupStatus.Failed, "清理失败；阶段=" + stage + "；异常=" + error.GetType().Name + "；请查看 Console。");
        }

        private static InspectedProcessTarget OpenCleanupTarget(UPilotServerProcessInfo expected)
        {
            var target = ServerStopTarget.Open(expected.ProcessId);
            return target == null ? null : new HeldCleanupTarget(target);
        }

        private bool IsCurrentCleanupEndpoint(UPilotServerProcessInfo target, MonotonicProbeBudget budget)
        {
            var process = _machine?.Snapshot().Operation?.Process;
            if (process?.ProcessId == target.ProcessId && process.ProcessCreatedAtTicks == target.CreatedAtTicks ||
                _trackedProcessId == target.ProcessId && _trackedProcessCreatedAtTicks == target.CreatedAtTicks ||
                _launchState?.launcherPid == target.ProcessId && _launchState.launcherCreatedAt == target.CreatedAtTicks)
                return true;
            var ports = ReadListeningPortOwnership(budget);
            if (!ports.Success) throw new InvalidOperationException("无法核实选中进程是否属于当前端点；" + ports.SafeDetail, ports.Exception);
            return ports.PortsByPid.TryGetValue(target.ProcessId, out var owned) && (owned.Contains(HttpPort) || owned.Contains(WsPort));
        }

        internal LifecycleAdmission BeginInspectedProcessStop(UPilotServerProcessInfo target)
            => BeginInspectedProcessesStop(new[] { target });

        internal LifecycleAdmission BeginInspectedProcessesStop(IReadOnlyList<UPilotServerProcessInfo> targets)
        {
            var selected = targets?.ToArray();
            if (selected == null || selected.Length == 0 || selected.Any(target => target?.IdentityVerified != true || !SelectedProcessIdentity.From(target).IsValid) ||
                selected.Select(target => target.ProcessId).Distinct().Count() != selected.Length)
                throw new InvalidOperationException("选中进程缺少核实后的精确身份。");
            return RequestLifecycle(LifecycleOperationKind.Stop, LifecycleOrigin.User,
                "inspected-process-stop-" + Guid.NewGuid().ToString("N"), selectedStopTargets: selected.Select(SelectedProcessIdentity.From).ToArray());
        }

        private async Task<LifecycleOutcome> StopInspectedCurrentProcessesAsync(IReadOnlyList<UPilotServerProcessInfo> targets, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var admission = BeginInspectedProcessesStop(targets);
            if (!admission.Accepted) throw new InvalidOperationException("当前端点精确停止未接纳：" + admission.Reason);
            while (true)
            {
                var receipt = GetOperationResult(admission.OperationId);
                if (receipt == null) throw new InvalidOperationException("原精确停止回执缺失；未重放停止。");
                if (receipt.Outcome != LifecycleOutcome.Running) return receipt.Outcome;
                await Task.Delay(50, token);
            }
        }

        private static PreparedProcessStop PrepareInspectedStopTargets(ServerStopScope scope,
            SelectedProcessIdentity[] selected, MonotonicProbeBudget budget, List<string> failures)
        {
            var prepared = new PreparedProcessStop { Scope = scope, HttpPort = scope.HttpPort, WsPort = scope.WsPort };
            try
            {
                foreach (var identity in selected)
                {
                    ServerStopTarget target = null;
                    try
                    {
                        budget.ThrowIfExpired("精确停止原定探测期限已到。");
                        target = ServerStopTarget.Open(identity.processId);
                        if (target == null) continue;
                        var actual = UPilotServerProcessInspection.InspectHeldTarget(target, budget);
                        if (target.HasExited) { target.Dispose(); continue; }
                        if (actual?.IdentityVerified != true || !UPilotServerProcessInspection.SameIdentity(identity.ToInfo(), actual))
                            throw new InvalidOperationException("选中停止目标身份已变化，未终止替代进程；PID=" + identity.processId);
                        target.EntryPath = actual.EntryPath;
                        target.Evidence = "policy=InspectedSelection pid=" + identity.processId;
                        prepared.Processes.Add(target);
                    }
                    catch (Exception error)
                    {
                        try { target?.Dispose(); }
                        catch (Exception releaseError) { LogSelectedStopFailure(identity.processId, "release_handle", releaseError); }
                        LogSelectedStopFailure(identity.processId, "prepare_identity", error);
                        failures.Add("PID=" + identity.processId + "; stage=prepare_identity; error=" + error.GetType().Name);
                    }
                }
                return prepared;
            }
            catch { prepared.Dispose(); throw; }
        }

        private static void LogSelectedStopFailure(int pid, string stage, Exception error) =>
            Logger.WriteDiagnostic(Logger.LogLevel.Exception, "PROCESS", "[UPilot] 精确停止目标失败；PID=" + pid + "; stage=" + stage + "\n" +
                UPilotServerProcessInspection.RedactCommandLine(error.ToString()), Logger.MinLevel);
    }
}
