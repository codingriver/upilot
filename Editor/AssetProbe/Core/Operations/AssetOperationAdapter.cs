using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    public sealed class AssetOperationRequest
    {
        public string requestId;
        public string operationId;
        public string parametersJson;
    }

    [Serializable]
    public sealed class AssetOperationApplyRequest
    {
        public string requestId;
        public string planId;
        public string token;
    }

    [Serializable]
    public sealed class AssetOperationItem
    {
        public string itemId, assetPath, objectId, componentType, propertyPath;
        public string kind = "direct";
        public bool selected = true;
        public string status = "planned";
        public string reason, beforeJson, afterJson, sourceAssetPath;
    }

    [Serializable]
    public sealed class AssetOperationResultPage
    {
        public string operationTaskId, requestId, status, coverage;
        public int offset, total;
        public bool hasMore;
        public List<AssetOperationItem> items = new List<AssetOperationItem>();
    }

    // This is a live capability, never JSON input, a task history record or part of a frozen plan.
    public sealed class AssetOperationAuthorization
    {
        public Action admissionGuard, businessGuard, releaseGuard;
        public CodingRiver.UPilot.PackageOperationFailures failures;
        public Func<double> remainingSeconds;
        public string ownerId, parentScope;
    }

    public interface IAssetOperationAdapter
    {
        AssetOperationDescriptor Describe();
        IEnumerator Preview(AssetOperationContext context, string parametersJson);
        IEnumerator Execute(AssetOperationContext context, object frozenPlan);
    }

    public sealed partial class AssetOperationContext
    {
        internal readonly AssetOperationStatus StatusValue;
        internal readonly List<AssetOperationItem> Rows;
        internal readonly Action BusinessBoundary;
        internal readonly Action<Exception> CleanupFailure;
        internal Action ReleaseGuard;
        internal object FrozenPlan;
        internal Task PendingTask;
        internal Func<bool> ResourcesHeld;
        internal bool CleanupFailed;
        internal bool OwnedEditorTransition;
        internal Action<double> RestrictBudget;

        internal AssetOperationContext(AssetOperationStatus status, List<AssetOperationItem> rows, Action boundary,
            Action<Exception> cleanupFailure, Action releaseGuard)
        { StatusValue = status; Rows = rows; BusinessBoundary = boundary; CleanupFailure = cleanupFailure; ReleaseGuard = releaseGuard; }

        public string TaskId => StatusValue.operationTaskId;
        public string RequestId => StatusValue.requestId;
        public string CurrentPath { get => StatusValue.currentPath; set => StatusValue.currentPath = value; }
        public IReadOnlyList<AssetOperationItem> Items => Rows;
        public void AddItem(AssetOperationItem item)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (Rows.Count >= 20000) throw new InvalidOperationException("scope_incomplete: 超过 20000 个结果项。");
            Rows.Add(item);
        }
        public void SetProgress(int inspected, int candidates) { StatusValue.inspectedCount = inspected; StatusValue.candidateCount = candidates; }
        public void CompletePreview(object frozenPlan) { FrozenPlan = frozenPlan ?? throw new ArgumentNullException(nameof(frozenPlan)); StatusValue.coverage = "complete_within_declared_scope"; }
        public void Boundary() => BusinessBoundary();
        public void RestrictExecutionBudget(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 1 || seconds > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
            RestrictBudget(seconds);
        }
        public void WaitFor(Task task)
        {
            if (PendingTask != null && !PendingTask.IsCompleted) throw new InvalidOperationException("A worker is already pending.");
            PendingTask = task ?? throw new ArgumentNullException(nameof(task));
        }
        public void ObserveResources(Func<bool> isHeld) => ResourcesHeld = isHeld ?? throw new ArgumentNullException(nameof(isHeld));
        public void ReleaseOwned(Action release)
        {
            try { ReleaseGuard?.Invoke(); release(); }
            catch (Exception error) { CleanupFailed = true; CleanupFailure(error); }
        }
        public void MarkEffectDispatched() => StatusValue.fileMayHaveChanged = true;
        public void MarkSaved() => StatusValue.savedCount++;
        public void MarkVerified() => StatusValue.verifiedCount++;
        public void MarkEffectsVerified() => StatusValue.fileMayHaveChanged = false;
    }
}
