// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace CodingRiver.UPilot.Lifecycle
{
    public sealed partial class ServiceLifecycleMachine
    {
        private static bool ValidUpdateSpec(LifecycleUpdateSpec update) => update != null &&
            !string.IsNullOrWhiteSpace(update.OwnerId) && !string.IsNullOrWhiteSpace(update.SourceDomainId) &&
            Enum.IsDefined(typeof(LifecycleUpdateTrigger), update.Trigger) && Enum.IsDefined(typeof(LifecycleUpdateTarget), update.Target) &&
            !string.IsNullOrWhiteSpace(update.PackageVersion) && !string.IsNullOrWhiteSpace(update.ServerVersion);

        internal static bool EmptyUpdateSpec(LifecycleUpdateSpec update) => update == null ||
            (string.IsNullOrEmpty(update.OwnerId) && string.IsNullOrEmpty(update.PackageVersion) &&
             string.IsNullOrEmpty(update.ServerVersion) && string.IsNullOrEmpty(update.SourceDomainId) &&
             update.Trigger == 0 && update.Target == 0 && !update.RestartAfterUpdate);

        private bool HasCompletedEffectCore(LifecycleAction action) => _effects.Any(effect =>
            effect.OperationId == _operation?.Id && effect.Action == action && effect.Completed);

        private bool UpdateSignalAllowedCore(LifecycleSignal signal)
        {
            if (_operation.Kind != LifecycleOperationKind.Update)
                return (int)signal < (int)LifecycleSignal.UpdateReloadRequired || (int)signal > (int)LifecycleSignal.UpdateVerified;
            switch (signal)
            {
                case LifecycleSignal.PreparedForStop: return !_operation.UpdateApplicationVerified && !_operation.StopDispatched;
                case LifecycleSignal.PreparedForLaunch: return _operation.UpdateApplicationVerified && _operation.Update.RestartAfterUpdate &&
                    HasCompletedEffectCore(LifecycleAction.Stop) && HasCompletedEffectCore(LifecycleAction.ResetActivity);
                case LifecycleSignal.UpdateReloadRequired:
                    return _operation.Update.RequiresReload && _effects.Any(effect => effect.OperationId == _operation.Id &&
                        effect.Action == LifecycleAction.InstallPackage && !effect.Completed);
                case LifecycleSignal.UpdateReloadRecovered:
                    return HasCompletedEffectCore(LifecycleAction.InstallPackage) && !string.IsNullOrEmpty(_operation.UpdateReloadDomainId);
                case LifecycleSignal.UpdateApplied: return _operation.UpdateApplicationVerified && _operation.Update.RestartAfterUpdate;
                case LifecycleSignal.UpdateInstalled: return _operation.UpdateApplicationVerified && !_operation.Update.RestartAfterUpdate;
                case LifecycleSignal.UpdateVerified: return _operation.UpdateVersionVerified && HasBootstrapEvidenceCore() &&
                    !_effects.Any(effect => !effect.Completed);
                default: return true;
            }
        }

        public bool ObserveUpdateReload(LifecycleLease lease, string ownerId, string packageVersion, string domainId)
        {
            bool result = false;
            lock (_sync)
            {
                var now = Now();
                if (CanRecordUpdateCore(lease, ownerId, now) && _state == LifecycleState.WaitingForReload &&
                    packageVersion == _operation.Update.PackageVersion && !string.IsNullOrWhiteSpace(domainId) &&
                    domainId != _operation.Update.SourceDomainId &&
                    CompleteEffectCore(_operation.Id, LifecycleAction.InstallPackage, now))
                {
                    _operation.UpdateReloadDomainId = domainId;
                    result = SignalCore(lease, LifecycleSignal.UpdateReloadRecovered, "update_package_loaded", now);
                }
                else if (OwnsCore(lease) && _operation?.Kind == LifecycleOperationKind.Update && !_operation.Active &&
                    _operation.Update.OwnerId == ownerId && _operation.Update.RequiresReload &&
                    packageVersion == _operation.Update.PackageVersion && !string.IsNullOrWhiteSpace(domainId) &&
                    domainId != _operation.Update.SourceDomainId && HasEventCapacityCore() &&
                    CompleteEffectCore(_operation.Id, LifecycleAction.InstallPackage, now))
                {
                    // A late, matching installation is evidence only. Its failed/canceled owner stays terminal.
                    _operation.UpdateReloadDomainId = domainId;
                    QueueEventCore(_state, "terminal_update_package_observed", now);
                    result = true;
                }
            }
            Publish(); return result;
        }

        public bool ObserveUpdatePackageFailure(LifecycleLease lease, string ownerId, string reason)
        {
            bool result = false;
            lock (_sync)
            {
                var now = Now();
                if (OwnsCore(lease) && _operation?.Kind == LifecycleOperationKind.Update &&
                    _operation.Update.OwnerId == ownerId && HasEventCapacityCore() &&
                    CompleteEffectCore(_operation.Id, LifecycleAction.InstallPackage, now))
                {
                    if (_operation.Active) SignalCore(lease, LifecycleSignal.Failed, reason ?? "update_package_failed", now);
                    else QueueEventCore(_state, "terminal_update_package_failure_observed", now);
                    result = true;
                }
            }
            Publish(); return result;
        }

        public bool CompleteUpdateApplication(LifecycleLease lease, string ownerId, string packageVersion,
            string serverVersion, string domainId, string startRequestId)
        {
            bool result = false;
            lock (_sync)
            {
                var now = Now();
                if (CanRecordUpdateCore(lease, ownerId, now) && _state == LifecycleState.ApplyingUpdate &&
                    packageVersion == _operation.Update.PackageVersion && serverVersion == _operation.Update.ServerVersion &&
                    HasCompletedEffectCore(LifecycleAction.Stop) && HasCompletedEffectCore(LifecycleAction.ResetActivity) &&
                    !_effects.Any(effect => !effect.Completed) &&
                    (_operation.Update.Target == LifecycleUpdateTarget.Package || HasCompletedEffectCore(LifecycleAction.ActivateRuntime)) &&
                    (!_operation.Update.RequiresReload || (_operation.UpdateReloadDomainId == domainId &&
                        domainId != _operation.Update.SourceDomainId && HasCompletedEffectCore(LifecycleAction.InstallPackage))) &&
                    (!_operation.Update.RestartAfterUpdate || !string.IsNullOrWhiteSpace(startRequestId)))
                {
                    _operation.UpdateApplicationVerified = true;
                    _operation.UpdateStartRequestId = startRequestId ?? "";
                    result = SignalCore(lease, _operation.Update.RestartAfterUpdate ? LifecycleSignal.UpdateApplied :
                        LifecycleSignal.UpdateInstalled, "update_application_verified", now);
                }
            }
            Publish(); return result;
        }

        public bool VerifyUpdate(LifecycleLease lease, string packageVersion, string serverVersion)
        {
            bool result = false;
            lock (_sync)
            {
                var now = Now();
                if (CanRecordUpdateCore(lease, _operation?.Update?.OwnerId, now) && _state == LifecycleState.VerifyingUpdate &&
                    _operation.UpdateApplicationVerified && HasBootstrapEvidenceCore() && !_effects.Any(effect => !effect.Completed) &&
                    packageVersion == _operation.Update.PackageVersion && serverVersion == _operation.Update.ServerVersion &&
                    _operation.Process.ServerVersion == serverVersion)
                {
                    _operation.UpdateVersionVerified = true;
                    result = SignalCore(lease, LifecycleSignal.UpdateVerified, "update_target_verified", now);
                }
            }
            Publish(); return result;
        }

        private bool CanRecordUpdateCore(LifecycleLease lease, string ownerId, long now) =>
            OwnsCore(lease) && _operation?.Kind == LifecycleOperationKind.Update && _operation.Active &&
            _operation.Update?.OwnerId == ownerId && !string.IsNullOrEmpty(ownerId) && HasEventCapacityCore() && !ExpireCore(now);

        private static bool SavedUpdateIsValid(LifecycleSnapshot snapshot, LifecycleActionEvidence[] effects, LifecycleRequest request)
        {
            var operation = snapshot.Operation;
            var updateState = snapshot.State == LifecycleState.ApplyingUpdate || snapshot.State == LifecycleState.WaitingForReload ||
                snapshot.State == LifecycleState.VerifyingUpdate;
            if (operation.Kind != LifecycleOperationKind.Update) return !updateState && EmptyUpdateSpec(operation.Update) &&
                !operation.UpdateApplicationVerified && !operation.UpdateVersionVerified &&
                string.IsNullOrEmpty(operation.UpdateReloadDomainId) && string.IsNullOrEmpty(operation.UpdateStartRequestId);
            if (snapshot.SchemaVersion < 2 || !ValidUpdateSpec(operation.Update) ||
                !operation.Update.SameParameters(request.Update)) return false;
            bool Completed(LifecycleAction action) => effects.Any(effect => effect.OperationId == operation.Id && effect.Action == action && effect.Completed);
            if (updateState && !Completed(LifecycleAction.Stop)) return false;
            if (snapshot.State == LifecycleState.WaitingForReload && (!operation.Update.RequiresReload ||
                !effects.Any(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.InstallPackage))) return false;
            if (operation.UpdateApplicationVerified && (!Completed(LifecycleAction.Stop) || !Completed(LifecycleAction.ResetActivity) ||
                (operation.Update.Target != LifecycleUpdateTarget.Package && !Completed(LifecycleAction.ActivateRuntime)) ||
                (operation.Update.RequiresReload && (!Completed(LifecycleAction.InstallPackage) ||
                 string.IsNullOrEmpty(operation.UpdateReloadDomainId) || operation.UpdateReloadDomainId == operation.Update.SourceDomainId)))) return false;
            if ((operation.LaunchDispatched || snapshot.State == LifecycleState.VerifyingUpdate) &&
                (!operation.UpdateApplicationVerified || !operation.Update.RestartAfterUpdate || string.IsNullOrEmpty(operation.UpdateStartRequestId))) return false;
            if (snapshot.State == LifecycleState.Ready && !operation.UpdateVersionVerified) return false;
            if ((snapshot.State == LifecycleState.Launching || snapshot.State == LifecycleState.Connecting ||
                 snapshot.State == LifecycleState.Authenticating || snapshot.State == LifecycleState.Synchronizing ||
                 operation.UpdateVersionVerified) && !operation.UpdateApplicationVerified) return false;
            if (operation.UpdateVersionVerified && (!operation.Update.RestartAfterUpdate ||
                (snapshot.State == LifecycleState.Ready && (operation.Process?.BootstrapVerified != true ||
                 string.IsNullOrWhiteSpace(operation.Process.ConnectionId) ||
                 operation.Process.ServerVersion != operation.Update.ServerVersion)))) return false;
            if (operation.Outcome == LifecycleOutcome.Succeeded && (!operation.UpdateApplicationVerified ||
                (operation.Update.RestartAfterUpdate && !operation.UpdateVersionVerified))) return false;
            return true;
        }
    }
}
