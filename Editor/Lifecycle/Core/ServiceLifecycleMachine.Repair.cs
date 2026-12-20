// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace CodingRiver.UPilot.Lifecycle
{
    public sealed partial class ServiceLifecycleMachine
    {
        private static bool ValidRepairSpec(LifecycleRepairSpec repair) => repair != null &&
            !string.IsNullOrWhiteSpace(repair.PackageContext) && !string.IsNullOrWhiteSpace(repair.PackageVersion) &&
            !string.IsNullOrWhiteSpace(repair.RuntimeContext) && repair.HttpPort > 0 && repair.HttpPort <= 65535 &&
            repair.WsPort > 0 && repair.WsPort <= 65535 && repair.HttpPort != repair.WsPort &&
            (string.IsNullOrEmpty(repair.SelectedMode) ? string.IsNullOrEmpty(repair.SelectedPath) :
                repair.SelectedMode == "python" || repair.SelectedMode == "exe" && !string.IsNullOrWhiteSpace(repair.SelectedPath));

        internal static bool EmptyRepairSpec(LifecycleRepairSpec repair) => repair == null ||
            (string.IsNullOrEmpty(repair.PackageContext) && string.IsNullOrEmpty(repair.PackageVersion) &&
             string.IsNullOrEmpty(repair.RuntimeContext) && string.IsNullOrEmpty(repair.SelectedMode) &&
             string.IsNullOrEmpty(repair.SelectedPath) && repair.HttpPort == 0 && repair.WsPort == 0);

        private bool RepairSignalAllowedCore(LifecycleSignal signal)
        {
            if (_operation.Kind != LifecycleOperationKind.Repair) return signal != LifecycleSignal.RepairApplied;
            if (signal == LifecycleSignal.PreparedForStop) return !_operation.StopDispatched && !_operation.RepairVerified;
            if (signal == LifecycleSignal.StopCompleted) return HasCompletedEffectCore(LifecycleAction.ResetActivity);
            if (signal == LifecycleSignal.RepairApplied) return _operation.RepairVerified &&
                HasCompletedEffectCore(LifecycleAction.Stop) && HasCompletedEffectCore(LifecycleAction.ResetActivity) &&
                HasCompletedEffectCore(LifecycleAction.RepairRuntime) && !_effects.Any(effect => !effect.Completed);
            return true;
        }

        // The adapter persists the verified launch specification before submitting this evidence.
        // Applying files finishes one action; Ready still requires authentication and bootstrap.
        public bool CompleteRepairApplication(LifecycleLease lease, string runtimeContext)
        {
            var result = false;
            lock (_sync)
            {
                var now = Now();
                if (HasEventCapacityCore() && OwnsCore(lease) && _operation?.Kind == LifecycleOperationKind.Repair &&
                    _operation.Active && !ExpireCore(now) && _state == LifecycleState.Repairing &&
                    !_operation.RepairVerified && !string.IsNullOrWhiteSpace(runtimeContext) &&
                    HasCompletedEffectCore(LifecycleAction.Stop) && HasCompletedEffectCore(LifecycleAction.ResetActivity) &&
                    !_effects.Any(effect => !effect.Completed &&
                        (effect.OperationId != _operation.Id || effect.Action != LifecycleAction.RepairRuntime)) &&
                    CompleteEffectCore(_operation.Id, LifecycleAction.RepairRuntime, now))
                {
                    _operation.RepairVerified = true;
                    _operation.RepairedRuntimeContext = runtimeContext;
                    result = SignalCore(lease, LifecycleSignal.RepairApplied, "repair_application_verified", now);
                }
            }
            Publish();
            return result;
        }

        // A canceled/failed executor may finish after its owner ends or is superseded. Record
        // only actual task termination; this neither certifies the repair nor reopens admission.
        public bool ObserveRepairExecutionEnded(LifecycleLease current, string operationId)
        {
            var result = false;
            lock (_sync)
            {
                var now = Now();
                if (HasEventCapacityCore(critical: true) && OwnsCore(current) &&
                    _requests.Values.Any(record => record.OperationId == operationId && record.Request.Kind == LifecycleOperationKind.Repair) &&
                    CompleteEffectCore(operationId, LifecycleAction.RepairRuntime, now))
                {
                    QueueEventCore(_state, "repair_execution_ended", now);
                    result = true;
                }
            }
            Publish();
            return result;
        }

        private static bool SavedRepairIsValid(LifecycleSnapshot snapshot, LifecycleActionEvidence[] effects, LifecycleRequest request)
        {
            var operation = snapshot.Operation;
            var repairEffect = effects.FirstOrDefault(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.RepairRuntime);
            if (operation.Kind != LifecycleOperationKind.Repair) return snapshot.State != LifecycleState.Repairing &&
                EmptyRepairSpec(operation.Repair) && !operation.RepairVerified &&
                string.IsNullOrEmpty(operation.RepairedRuntimeContext) && repairEffect == null;
            if (snapshot.SchemaVersion < 3 || !ValidRepairSpec(operation.Repair) ||
                !operation.Repair.SameParameters(request.Repair)) return false;
            bool Completed(LifecycleAction action) => effects.Any(effect => effect.OperationId == operation.Id && effect.Action == action && effect.Completed);
            if ((snapshot.State == LifecycleState.Repairing || repairEffect != null || operation.RepairVerified) &&
                (!Completed(LifecycleAction.Stop) || !Completed(LifecycleAction.ResetActivity))) return false;
            if (operation.RepairVerified != !string.IsNullOrWhiteSpace(operation.RepairedRuntimeContext) ||
                (operation.RepairVerified && repairEffect?.Completed != true)) return false;
            if ((operation.LaunchDispatched || snapshot.State == LifecycleState.Launching || snapshot.State == LifecycleState.Connecting ||
                 snapshot.State == LifecycleState.Authenticating || snapshot.State == LifecycleState.Synchronizing ||
                 snapshot.State == LifecycleState.Ready || operation.Outcome == LifecycleOutcome.Succeeded) && !operation.RepairVerified) return false;
            if (snapshot.State == LifecycleState.Preparing && (operation.StopDispatched || repairEffect != null)) return false;
            if (snapshot.State == LifecycleState.Ready && (operation.Outcome != LifecycleOutcome.Succeeded ||
                operation.Process?.BootstrapVerified != true || string.IsNullOrWhiteSpace(operation.Process.ConnectionId))) return false;
            return true;
        }
    }
}
