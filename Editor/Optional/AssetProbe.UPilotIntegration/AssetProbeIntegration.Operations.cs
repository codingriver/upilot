// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;

namespace CodingRiver.UPilot.AssetProbe
{
    public sealed partial class AssetProbeIntegration
    {
        // Current-domain ownership only: never serialized and never used to dispatch/replay work.
        private readonly HashSet<string> _bridgeOperationTaskIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _bridgeGenericTaskIds = new HashSet<string>(StringComparer.Ordinal);

        private void BindOperationIntegration()
        {
            SpriteReplaceService.FailureLogger = LogOperationFailure;
            AssetOperationNavigation.RevealLogFile = RevealOperationLog;
            AssetEditorTransitionEvidenceAccess.Read = ReadEditorTransitionEvidence;
        }
        private void UnbindOperationIntegration()
        {
            if (SpriteReplaceService.FailureLogger == LogOperationFailure) SpriteReplaceService.FailureLogger = null;
            if (AssetOperationNavigation.RevealLogFile == RevealOperationLog) AssetOperationNavigation.RevealLogFile = null;
            if (AssetEditorTransitionEvidenceAccess.Read == ReadEditorTransitionEvidence) AssetEditorTransitionEvidenceAccess.Read = null;
        }
        private void LogOperationFailure(string message, Exception exception) =>
            Logger.LogException(new InvalidOperationException(message, exception), "AssetProbe");
        private void RevealOperationLog() => Logger.RevealLogFile();

        private AssetEditorTransitionEvidence ReadEditorTransitionEvidence()
        {
            var snapshot = UStatusService.Snapshot;
            var detail = UStatusService.DetailedStatus;
            bool fresh = detail.UnityObservationFresh && detail.UnitySequence == snapshot.sequence && snapshot.factsObserved;
            // Existing owners only: this query does not instantiate a Bridge/compile service or initiate verification.
            return MapEditorTransitionEvidence(snapshot, fresh, _bridge?.CompileService?.ReadCommittedObservation());
        }

        private static AssetEditorTransitionEvidence MapEditorTransitionEvidence(UStatusSnapshot snapshot, bool fresh, UPilotCompileCommittedObservation compile)
        {
            if (snapshot == null) return new AssetEditorTransitionEvidence(false, 0, 0, null, false, false, false, false, false,
                null, null, null, false, false, false, -1, null);
            bool matched = compile != null && snapshot.processId > 0 && snapshot.processCreatedAt > 0 &&
                compile.ProcessId == snapshot.processId && compile.ProcessCreatedAt == snapshot.processCreatedAt &&
                !string.IsNullOrEmpty(snapshot.projectPath) && string.Equals(compile.ProjectPath, snapshot.projectPath, StringComparison.OrdinalIgnoreCase);
            string failure = matched ? compile.VerificationFailure : null;
            if (matched && string.IsNullOrEmpty(failure) && compile.Status == "failed") failure = "compile_failed";
            return new AssetEditorTransitionEvidence(fresh && snapshot.factsObserved, snapshot.sequence, snapshot.domainGeneration, snapshot.producerEpoch,
                snapshot.status == UStatus.EditModeIdle || snapshot.status == UStatus.EditModePausedIdle,
                snapshot.isUpdating, snapshot.compilerRunning || snapshot.unityIsCompiling || !snapshot.compileDeferred && snapshot.compilationRequested,
                snapshot.reloadPending || snapshot.compileReloadPending, snapshot.scriptCompilationFailed, snapshot.compileCycleId,
                matched ? compile.UnityCompileCycleId : null, matched ? compile.CompileOperationId : null,
                matched && compile.Terminal, matched && compile.ErrorsVerified, matched && compile.EvidencePersisted,
                matched ? compile.ErrorCount : -1, failure);
        }

        private void InterruptBridgeOperation()
        {
            foreach (string taskId in _bridgeOperationTaskIds)
                SpriteReplaceService.Interrupt(taskId, "service_lifetime_changed");
            _bridgeOperationTaskIds.Clear();
            foreach (string taskId in _bridgeGenericTaskIds)
                AssetOperationService.Interrupt(taskId, "service_lifetime_changed");
            _bridgeGenericTaskIds.Clear();
        }

        private void RememberBridgeOperation(string taskId)
        {
            // Runs removed by the owner can no longer hold executable plans. No timer or archive lookup.
            _bridgeOperationTaskIds.RemoveWhere(id => !SpriteReplaceService.TryStatus(id, out _));
            _bridgeOperationTaskIds.Add(taskId);
        }

        private void RememberGenericOperation(string taskId)
        {
            _bridgeGenericTaskIds.RemoveWhere(id => !AssetOperationService.TryStatus(id, out _));
            _bridgeGenericTaskIds.Add(taskId);
        }

        private static void RequireUnusedRequest(string id)
        {
            AssetProbeOperationWire.RequireTaskId(id);
            if (SpriteReplaceService.TryStatus(id, out _) || AssetOperationService.TryStatus(id, out _))
                throw new InvalidOperationException("request_already_used: query the original task; no replay was dispatched.");
        }

        private static bool UsesGenericOwner(string id)
        {
            AssetProbeOperationWire.RequireTaskId(id);
            bool generic = AssetOperationService.TryStatus(id, out _);
            bool sprite = SpriteReplaceService.TryStatus(id, out _);
            if (generic && sprite) throw new ArgumentException("operation_identity_ambiguous: use the exact operationTaskId.");
            if (!generic && !sprite) throw new ArgumentException("operation_not_found: inspect logs and assets manually; no task was reconstructed.");
            return generic;
        }

        private static AssetOperationCatalog OperationsCatalog()
        {
            var result = SpriteReplaceService.Catalog();
            var generic = AssetOperationService.Catalog();
            result.operations.AddRange(generic.operations);
            result.creationTemplates = generic.creationTemplates;
            result.projectActions = generic.projectActions;
            return result;
        }

        private static AssetOperationObservation ObserveActiveOperation()
        {
            var generic = AssetOperationService.Observe();
            return generic.hasActiveWork || generic.cleanupPending || generic.holdsUnityResources
                ? generic : SpriteReplaceService.Observe();
        }

        private static AssetOperationStatus CurrentOperationStatus(string id) =>
            UsesGenericOwner(id) ? AssetOperationService.Status(id) : SpriteReplaceService.Status(id);

        private void RegisterOperationCommands(UPilotBridge bridge)
        {
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.catalog", "assetprobe", feature: "assetprobe"), HandleOperationCatalog);
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.status", "assetprobe", feature: "assetprobe"), HandleOperationStatus);
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.results", "assetprobe", feature: "assetprobe"), HandleOperationResults);
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.cancel", "assetprobe", false, false, feature: "assetprobe"), HandleOperationCancel);
            bridge.Router.Register(new CommandDescriptor("assetprobe.sprite_replace.preview", "assetprobe", false, false, "edit_mode", "assetprobe"), HandleSpritePreview);
            bridge.Router.Register(new CommandDescriptor("assetprobe.sprite_replace.apply", "assetprobe", false, true, "edit_mode", "assetprobe"), HandleSpriteApply);
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.preview", "assetprobe", false, false, "edit_mode", "assetprobe"), HandleTypedPreview);
            bridge.Router.Register(new CommandDescriptor("assetprobe.operations.apply", "assetprobe", false, true, "edit_mode", "assetprobe"), HandleTypedApply);
        }

        private Task HandleOperationCatalog(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.operations.catalog", () => OnMain(id, OperationsCatalog, token), token);

        private Task HandleOperationStatus(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.operations.status", () => OnMain(id, () => {
                var query = AssetProbeOperationWire.ReadPayload<AssetProbeOperationQuery>(json);
                return UsesGenericOwner(query.taskIdOrRequestId) ? AssetOperationService.Status(query.taskIdOrRequestId)
                    : SpriteReplaceService.Status(query.taskIdOrRequestId);
            }, token), token);

        private async Task HandleOperationResults(string id, string json, CancellationToken token)
        {
            const string command = "assetprobe.operations.results";
            try
            {
                var page = await OnMain<object>(id, () => {
                    var query = AssetProbeOperationWire.ReadPayload<AssetProbeOperationQuery>(json);
                    return UsesGenericOwner(query.taskIdOrRequestId) ? (object)AssetOperationService.Results(query.taskIdOrRequestId, query.offset, query.limit)
                        : SpriteReplaceService.Results(query.taskIdOrRequestId, query.offset, query.limit);
                }, token);
                await SendOperationResults(page,
                    generic => _bridge.SendResultAsync(id, command, generic, token),
                    sprite => _bridge.SendResultAsync(id, command, sprite, token));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "ASSETPROBE_FAILED", ex.Message, token, command, errorDetail: null, exception: ex);
            }
        }

        // JsonUtility serializes ResultMessage<T>.payload by its declared type. Keep the
        // two concrete page types at the send boundary; ResultMessage<object> loses fields.
        private static Task SendOperationResults(object page, Func<AssetOperationResultPage, Task> sendGeneric,
            Func<SpriteReplaceResultPage, Task> sendSprite)
        {
            if (page is AssetOperationResultPage generic) return sendGeneric(generic);
            if (page is SpriteReplaceResultPage sprite) return sendSprite(sprite);
            throw new InvalidOperationException("operation_result_type_unsupported");
        }

        private Task HandleOperationCancel(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.operations.cancel", () => OnMain(id, () => {
                var query = AssetProbeOperationWire.ReadPayload<AssetProbeOperationQuery>(json);
                return UsesGenericOwner(query.taskIdOrRequestId) ? AssetOperationService.Cancel(query.taskIdOrRequestId)
                    : SpriteReplaceService.Cancel(query.taskIdOrRequestId);
            }, token), token);

        private Task HandleSpritePreview(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.sprite_replace.preview", () => OnMain(id, () => {
                var payload = AssetProbeOperationWire.ReadPayload<AssetProbeSpritePreviewPayload>(json);
                RequireUnusedRequest(payload.requestId);
                AssetProbeOperationWire.RequireServerLifetime(payload.expectedServerLifecycleId, payload.serverLifecycleId,
                    _bridge.AuthenticatedServerLifecycleId);
                var status = SpriteReplaceService.Preview(payload.ToRequest());
                RememberBridgeOperation(status.operationTaskId);
                return status;
            }, token), token);

        private Task HandleSpriteApply(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.sprite_replace.apply", () => OnMain(id, () => {
                var payload = AssetProbeOperationWire.ReadPayload<AssetProbeSpriteApplyPayload>(json);
                RequireUnusedRequest(payload.requestId);
                AssetProbeOperationWire.RequireServerLifetime(payload.expectedServerLifecycleId, payload.serverLifecycleId,
                    _bridge.AuthenticatedServerLifecycleId);
                var status = SpriteReplaceService.Apply(payload.ToRequest());
                RememberBridgeOperation(status.operationTaskId);
                return status;
            }, token), token);

        private Task HandleTypedPreview(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.operations.preview", () => OnMain(id, () => {
                var payload = AssetProbeOperationWire.ReadPayload<AssetProbeTypedPreviewPayload>(json);
                RequireUnusedRequest(payload.requestId);
                AssetProbeOperationWire.RequireServerLifetime(payload.expectedServerLifecycleId, payload.serverLifecycleId,
                    _bridge.AuthenticatedServerLifecycleId);
                var status = AssetOperationService.Preview(payload.ToRequest());
                RememberGenericOperation(status.operationTaskId);
                return status;
            }, token), token);

        private Task HandleTypedApply(string id, string json, CancellationToken token) =>
            Respond(id, "assetprobe.operations.apply", () => OnMain(id, () => {
                var payload = AssetProbeOperationWire.ReadPayload<AssetProbeSpriteApplyPayload>(json);
                RequireUnusedRequest(payload.requestId);
                AssetProbeOperationWire.RequireServerLifetime(payload.expectedServerLifecycleId, payload.serverLifecycleId,
                    _bridge.AuthenticatedServerLifecycleId);
                var status = AssetOperationService.Apply(new AssetOperationApplyRequest {
                    requestId = payload.requestId, planId = payload.planId, token = payload.token });
                RememberGenericOperation(status.operationTaskId);
                return status;
            }, token), token);
    }
}
