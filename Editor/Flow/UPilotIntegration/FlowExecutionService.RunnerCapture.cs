using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        // Only frozen Runner items reach here. In particular, a shared fixture can retain definitions
        // that are NOT selected. A matching string in arguments, metadata or another Case is not a lease.
        internal static string SelectedCaptureCase(string json, CancellationToken token, out bool hasGroup)
        {
            var view = DescribeFlowSourcePreview(json, false, token);
            var selected = new HashSet<string>(view.document.selection.Select(row => row.caseId), StringComparer.Ordinal);
            var normal = view.steps.Where(step => step.phase == "normal" && selected.Contains(step.caseId));
            hasGroup = normal.Any(step => step.kind == "StepGroup");
            return normal.FirstOrDefault(step => step.stepId == "upilot.console_capture_start")?.caseId;
        }

        internal static async Task<string> FindRunnerCaptureConflictAsync(FlowSourceBatchCheckpoint batch,
            Func<ConsoleCaptureManifest> observe, CancellationToken token)
        {
            // Do not force deferred source generation on an ordinary conflict-free run. When there IS
            // contention, prepare ambiguous/candidate units once and hand that same compiled plan to Core.
            var deferred = new List<FlowSourceBatchItem>();
            foreach (var item in batch.items)
            {
                token.ThrowIfCancellationRequested();
                string compiled = item.preparedPlan?.canonicalJson;
                if (string.IsNullOrEmpty(compiled))
                {
                    var payload = JsonUtility.FromJson<FlowRunnerSourcePayload>(item.payloadJson);
                    if (!payload.isCSharp && payload.sourceFormat == "json"
                        && !await Task.Run(() => SelectedCaptureCase(payload.sourceText, token, out bool group) != null || group, token)) continue;
                    deferred.Add(item); continue;
                }
                string id = await Task.Run(() => SelectedCaptureCase(compiled, token, out _), token);
                if (id != null) return item.displayName + " / Case=" + id;
            }
            // Observe after asynchronous classification, not before: a new occupant during the
            // scan still receives a dialog. No inventory read for known capture-free selections.
            if (deferred.Count == 0 || observe() == null) return null;
            foreach (var item in deferred)
            {
                long start = ClockNow;
                long deadline = Math.Min(batch.deadlineUtcMs - batch.reportTimeoutMs,
                    checked(start + batch.preparationTimeoutMs - item.preparationUsedMs));
                item.preparedPlan = await ObserveSourcePreparationAsync(ct => PrepareRunnerSourceItemAsync(item.payloadJson, null, ct),
                    deadline, token, RetainPendingSourcePreparation);
                item.preparationUsedMs += Math.Max(0, ClockNow - start);
                string id = await Task.Run(() => SelectedCaptureCase(item.preparedPlan.canonicalJson, token, out _), token);
                if (id != null) return item.displayName + " / Case=" + id;
            }
            return null;
        }
    }
}
