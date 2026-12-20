// SPDX-License-Identifier: MIT
using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace CodingRiver.UPilot
{
    // Per-call boundary injection for package preparation tests. Production constructs this
    // from the existing services; it never supplies another lifecycle owner or public URL.
    internal sealed class McpUpdatePreparationDependencies
    {
        internal Func<long> UtcClock, MonotonicClock;
        internal Func<UPilotMcpUpdateRecord, McpUpdatePreparationContext> ObserveContext;
        internal Func<string, bool> IsRunning;
        internal Func<string, string, Task> BeforeSideEffectAsync;
        internal Func<string, CancellationToken, Task<UPilotReleaseManifest>> FetchManifestAsync;
        internal Func<UPilotMcpUpdateRecord, UPilotReleaseManifest, Task> FreezeTargetAsync;
        internal Func<UPilotReleaseManifest, CancellationToken, Task<UPilotPreparedServerDownload>> PrepareServerAsync;
        internal Action<UPilotMcpUpdateRecord> RequireAdmission, CompleteAlreadyCurrent;
        internal Func<UPilotReleaseManifest, UPilotPreparedServerDownload, Task> SubmitPackageAsync;
        internal Action<string, string, Exception, string> Fail;
        internal Action<string, string, string> Cancel;
    }

    internal sealed class McpUpdatePreparationContext
    {
        internal UPilotMcpUpdateRecord Current;
        internal bool IsRunning, ExplicitlyStopped, Enabled, SetupCompleted;
        internal string PackageContext, RuntimeJson, CurrentVersion;
    }

    public sealed partial class UPilotUpdateService
    {
        internal static string McpDomainId => RuntimeId;

        internal static string BeginMcpUpdateOperation()
        {
            SetOperationPhaseCore(UPilotUpdateOperationPhase.DownloadingService,
                "已接纳 UPilot 更新，准备读取目标发布清单…", null, null, applyReloadGuard: false);
            return CurrentOperationId;
        }

        internal static bool IsMcpUpdateOperation(string operationId) =>
            UPilotMcpUpdateService.CurrentForOperation(operationId) != null;

        internal static long McpUpdateDeadline(string operationId) =>
            UPilotMcpUpdateService.DeadlineForOperation(operationId);

        private static bool CanObserveMcpUpdateAfterReload()
        {
            var record = UPilotMcpUpdateService.CurrentForOperation(CurrentOperationId);
            return record?.upmDispatchAttempted == true &&
                (ReadOperationPhase() == UPilotUpdateOperationPhase.UpdatingPackage ||
                 ReadOperationPhase() == UPilotUpdateOperationPhase.WaitingForReload ||
                 ReadOperationPhase() == UPilotUpdateOperationPhase.RestartingService);
        }

        private static void PersistMcpOperationSnapshot(string errorCode = "", string error = "")
        {
            if (!IsMcpUpdateOperation(CurrentOperationId)) return;
            _ = PersistMcpOperationSnapshotAsync(errorCode, error);
        }

        private static async Task PersistMcpOperationSnapshotAsync(string errorCode, string error)
        {
            try
            {
                await UPilotMcpUpdateService.OnOperationCommitted(Instance.ReadOperationSnapshot(), errorCode, error);
            }
            catch (Exception ex)
            {
                // Failure to persist evidence cannot authorize replay or change a Manager result.
                ReportUpdateFailure("保存 MCP 更新记录失败；请核对原操作，未重新派发", ex, stage: "保存更新记录");
            }
        }

        internal Task BeginMcpUpdateAsync(UPilotMcpUpdateRecord record) =>
            BeginMcpUpdateAsync(record, CreateMcpPreparationDependencies());

        private McpUpdatePreparationDependencies CreateMcpPreparationDependencies() => new McpUpdatePreparationDependencies
        {
            ObserveContext = ReadMcpPreparationContext,
            IsRunning = IsCurrentRunningOperation,
            BeforeSideEffectAsync = (id, phase) => UPilotMcpUpdateService.BeforeSideEffectAsync(id, phase),
            FetchManifestAsync = (url, token) => UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync(url, token),
            FreezeTargetAsync = async (record, manifest) =>
            {
                await UPilotMcpUpdateService.SetResolvedTargetAsync(record.operationId,
                    manifest.UpmVersion, manifest.ServerVersion, manifest.CommitSha, manifest.PythonRequirementsSha256);
                SetOperationTargets(manifest.UpmVersion, manifest.ServerVersion);
            },
            PrepareServerAsync = (manifest, token) => InstallManagedServerBeforePackageUpdateAsync(manifest, null,
                release => UPilotServerRuntimeService.Instance.PrepareReleaseRuntimeAsync(release, token)),
            RequireAdmission = record => UPilotMcpUpdateService.RequireAdmission(
                UPilotMcpUpdateService.CurrentForOperation(record.operationId), beforeStop: true),
            CompleteAlreadyCurrent = record =>
            {
                ValidateMcpLoadedPackage(record.operationId, requireNewDomain: false);
                var manager = UPilotMcpServerManager.Instance;
                var status = manager.GetStatus();
                var expected = UPilotMcpUpdateService.CurrentForOperation(record.operationId)?.targetServerVersion;
                if (manager.LifecycleSnapshot.State != Lifecycle.LifecycleState.Ready || status.ServerVersion != expected)
                    throw new InvalidOperationException("当前包无需升级，但配套服务未就绪；请使用“修复运行环境”。");
                SetOperationCompleted("当前包和配套服务已是目标版本，无需更新", operationId: record.operationId);
            },
            SubmitPackageAsync = (manifest, prepared) => StartPackageUpdateAsync(manifest, true, null, prepared.TargetPath),
            Fail = (id, message, exception, stage) => FailUpdateOperation(id, message, exception, stage),
            Cancel = (id, message, stage) => SetOperationCancelled(message, stage, id),
        };

        internal async Task BeginMcpUpdateAsync(UPilotMcpUpdateRecord record, McpUpdatePreparationDependencies dependencies)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (dependencies == null) throw new ArgumentNullException(nameof(dependencies));
            var operationId = record.operationId;
            var phase = "读取目标发布清单";
            using var deadline = new CancellationTokenSource();
            var budget = record.Budget(600000,
                dependencies.UtcClock, dependencies.MonotonicClock);
            deadline.CancelAfter(budget.RemainingMilliseconds());
            void ValidatePreparation()
            {
                deadline.Token.ThrowIfCancellationRequested();
                record.Budget(600000, dependencies.UtcClock, dependencies.MonotonicClock).ThrowIfExpired("UPilot 更新的原期限已到。");
                ValidateMcpPreparationContext(record, dependencies.ObserveContext(record), allowTargetPackage: false);
            }
            try
            {
                await dependencies.BeforeSideEffectAsync(operationId, phase);
                ValidatePreparation();
                var url = string.IsNullOrEmpty(record.requestedVersion)
                    ? UPilotServerRuntimeService.ResolveManifestUrl()
                    : UPilotServerRuntimeService.MatchingReleaseManifestUrl(record.requestedVersion);
                var manifest = await dependencies.FetchManifestAsync(url, deadline.Token);
                ValidatePreparation();
                var currentVersion = dependencies.ObserveContext(record).CurrentVersion;
                ValidateMcpReleaseTarget(manifest, record.requestedVersion, currentVersion);
                await dependencies.FreezeTargetAsync(record, manifest);
                ValidatePreparation();

                if (manifest.UpmVersion == currentVersion)
                {
                    dependencies.CompleteAlreadyCurrent(record);
                    return;
                }

                phase = "准备配套 Server";
                await dependencies.BeforeSideEffectAsync(operationId, phase);
                ValidatePreparation();
                var prepared = await dependencies.PrepareServerAsync(manifest, deadline.Token);
                if (prepared == null || !dependencies.IsRunning(operationId)) return;
                ValidatePreparation();
                phase = "停止前复核";
                dependencies.RequireAdmission(record);
                await dependencies.BeforeSideEffectAsync(operationId, phase);
                ValidatePreparation();
                dependencies.RequireAdmission(record);
                await dependencies.SubmitPackageAsync(manifest, prepared);
            }
            catch (OperationCanceledException ex)
            {
                if (!dependencies.IsRunning(operationId)) return;
                if (budget.RemainingMilliseconds() == 0)
                    dependencies.Fail(operationId, "UPilot 更新的原期限已到。", new TimeoutException("原更新期限已到。", ex), phase);
                else
                    dependencies.Cancel(operationId, "已取消 UPilot 更新", phase);
            }
            catch (Exception ex)
            {
                dependencies.Fail(operationId, "UPilot 更新失败：" + ex.Message, ex, phase);
            }
        }

        internal static void ValidateMcpCurrentPackage(PackageSource source, string version, string packageId)
        {
            const string prefix = "io.github.codingriver.upilot@";
            var identifier = packageId != null && packageId.StartsWith(prefix, StringComparison.Ordinal)
                ? packageId.Substring(prefix.Length) : "";
            if (source != PackageSource.Git || !IsMcpStableVersion(version) ||
                !Uri.TryCreate(identifier, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
                !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.AbsolutePath != "/codingriver/upilot.git" ||
                uri.Fragment != "#v" + version)
                throw new InvalidOperationException("MCP 更新仅支持从官方 Git 正式 tag 安装的 UPilot；请使用面板处理其他包来源。");
        }

        private static bool IsMcpStableVersion(string version) =>
            Regex.IsMatch(version ?? "", @"\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z");

        internal static void ValidateMcpReleaseTarget(UPilotReleaseManifest manifest, string requestedVersion, string currentVersion)
        {
            if (manifest == null || manifest.UpilotUpdateProtocolVersion != UPilotMcpUpdateService.ProtocolVersion)
                throw new InvalidOperationException("目标发布不支持当前 MCP 更新交接协议；请通过面板升级。");
            if (!Regex.IsMatch(manifest.PythonRequirementsSha256 ?? "", @"\A[0-9a-fA-F]{64}\z") ||
                manifest.PythonRequirementsBytes <= 0 || manifest.PythonRequirementsBytes > 2_000_000)
                throw new InvalidOperationException("目标发布缺少 Python 依赖锁身份。");
            if (!IsMcpStableVersion(manifest.UpmVersion) ||
                manifest.UpmVersion != manifest.ServerVersion || manifest.Channel != "release" || manifest.ProtocolVersion != "1" ||
                !Regex.IsMatch(manifest.CommitSha ?? "", @"\A[0-9a-fA-F]{40}\z"))
                throw new InvalidOperationException("目标发布版本、通道、协议或 Git 提交身份不完整。");
            if (!string.IsNullOrEmpty(requestedVersion) && requestedVersion != manifest.UpmVersion)
                throw new InvalidOperationException("目标发布清单与指定版本不一致。");
            if (!Version.TryParse(currentVersion, out var current) ||
                !Version.TryParse(manifest.UpmVersion, out var target) || target < current)
                throw new InvalidOperationException("MCP 更新仅支持正式版本升级；降级请使用现有面板入口。");
        }

        internal static void ValidateMcpPreparationContext(UPilotMcpUpdateRecord original, bool allowTargetPackage)
        {
            var context = ReadMcpPreparationContext(original);
            ValidateMcpPreparationContext(original, context, allowTargetPackage);
            if (allowTargetPackage) ValidateMcpLoadedPackage(original.operationId);
        }

        private static McpUpdatePreparationContext ReadMcpPreparationContext(UPilotMcpUpdateRecord original) =>
            new McpUpdatePreparationContext
            {
                Current = UPilotMcpUpdateService.CurrentForOperation(original.operationId),
                IsRunning = IsCurrentRunningOperation(original.operationId), ExplicitlyStopped = UPilotQuickStart.IsExplicitlyStopped,
                Enabled = UPilotBootstrap.IsEnabled, SetupCompleted = UPilotSetupState.IsCompleted,
                PackageContext = UPilotServerRuntimeService.ReadBridgePackageContext(),
                RuntimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime), CurrentVersion = UPilotPackageIdentity.Version,
            };

        internal static void ValidateMcpPreparationContext(UPilotMcpUpdateRecord original, McpUpdatePreparationContext context,
            bool allowTargetPackage)
        {
            var record = context?.Current;
            if (record == null || !record.Active || record.operationId != original.operationId || !context.IsRunning || context.ExplicitlyStopped ||
                !context.Enabled || !context.SetupCompleted)
                throw new OperationCanceledException("原更新已结束或用户已停止 UPilot，未继续更新。");
            if (!allowTargetPackage && record.sourcePackageContext != context.PackageContext)
                throw new InvalidOperationException("UPilot 包来源或版本已变化，未使用旧更新结果。");
            if (record.expectedRuntimeJson != context.RuntimeJson)
                throw new InvalidOperationException("Server 运行配置已变化，未使用旧更新结果。");
        }

        internal static void ValidateMcpLoadedPackage(string operationId, bool requireNewDomain = true)
        {
            var record = UPilotMcpUpdateService.CurrentForOperation(operationId);
            if (record == null) return;
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            if (requireNewDomain && record.sourceDomainId == RuntimeId)
                throw new InvalidOperationException("目标包程序集尚未重载，未启动配套服务。");
            if (package?.source != PackageSource.Git || package.version != record.targetUpmVersion ||
                UPilotPackageIdentity.Version != record.targetUpmVersion ||
                !string.Equals(package.git?.hash, record.targetGitCommit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("实际加载的包来源、版本或 Git 提交与冻结目标不匹配，未启动配套服务。");
        }
    }
}
