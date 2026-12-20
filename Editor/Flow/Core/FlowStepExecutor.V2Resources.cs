using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Exception> _v2NativeDiagnostics = new();
        private void V2DrainNativeDiagnostics()
        {
            RequireOwnerThread();
            while (_v2NativeDiagnostics.TryDequeue(out var error)) _host.ReportDiagnosticFailure(error);
        }
        private static XElement V2String(string value) => new("root", new XAttribute("type", "string"), value ?? "");
        private static string V2Object(params (string key, string value)[] values)
        {
            var root = FlowJsonCodec.ParseObject("{}");
            foreach (var item in values) FlowJsonCodec.SetProperty(root, item.key, V2String(item.value));
            return FlowCanonicalJson.Write(root);
        }
        private static string V2Fact(string facts, string key)
        {
            var value = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(facts), key);
            return value == null || (string)value.Attribute("type") == "null" ? "" : value.Value;
        }
        private static bool V2FactBool(string facts, string key) => V2Fact(facts, key) == "true";
        private const string MethodProfilerInstall = "upilot.method_profiler_install";
        private const string MethodProfilerUninstall = "upilot.method_profiler_uninstall";
        private static bool V2MethodTimingNeedsRelease(FlowResourceCheckpoint resource) => (resource.kind == "MethodTiming" || resource.kind == "MethodTrace")
            && !V2FactBool(resource.ownedFactsJson, "released") && (resource.operation == "Release" || resource.state == "Unknown"
                || V2FactBool(resource.ownedFactsJson, "acquireDispatched") || V2FactBool(resource.ownedFactsJson, "acquired"));
        private static bool V2HasOwnedResourceFacts(FlowResourceCheckpoint resource) => (resource.kind == "MethodTiming" || resource.kind == "MethodTrace")
            ? V2MethodTimingNeedsRelease(resource) : resource.kind == "Capture"
            ? V2FactBool(resource.ownedFactsJson, "acquired") || !string.IsNullOrEmpty(V2Fact(resource.ownedFactsJson, "sessionId"))
                || !resource.terminal && V2FactBool(resource.ownedFactsJson, "acquireDispatched")
            : (resource.kind == "Snapshot" || resource.kind == "Gizmos")
                && (V2FactBool(resource.ownedFactsJson, "acquired") || V2FactBool(resource.ownedFactsJson, "acquireDispatched"));
        public FlowResourceRequestReceipt RequestResource(string runId, string instanceId, FlowNativeResourceKind kind, string key, string payloadJson)
        {
            if (kind == FlowNativeResourceKind.Host || kind == FlowNativeResourceKind.UiSession)
                throw new InvalidOperationException("FLOW_FIXTURE_FRAMEWORK_RESOURCE_RESERVED");
            var scope = V2RequireWritable(runId, instanceId);
            if (!Enum.IsDefined(typeof(FlowNativeResourceKind), kind) || string.IsNullOrWhiteSpace(key) || key.Length > 128)
                throw new ArgumentException("FLOW_V2_RESOURCE_REQUEST_INVALID");
            // A Case owns one Capture. Its first framework Step is the sole creator.
            if (kind == FlowNativeResourceKind.Capture)
                throw new InvalidOperationException("STEP_CAPTURE_OWNERSHIP_CONFLICT");
            bool methodTiming = kind == FlowNativeResourceKind.MethodTiming;
            bool trace = kind == FlowNativeResourceKind.MethodTrace;
            if (trace && (!(_v2Step is IFlowTraceInstallStep) || scope.Purpose != "CommittedPhase" || scope.Parent.activeChild.header.stage != "Normal"))
                throw new InvalidOperationException("FLOW_TRACER_INSTALL_SCOPE");
            if (methodTiming)
            {
                if (V2Action.StepId != MethodProfilerInstall || scope.Purpose != "CommittedPhase"
                    || scope.Parent.activeChild.header.stage != "Normal")
                    throw new InvalidOperationException("FLOW_METHOD_TIMING_INSTALL_SCOPE");
                string id = runId + "/resource/MethodTiming/" + key;
                if (scope.Parent.activeChild.resourceReceipts.Any(item => item.kind == "MethodTiming" && item.resourceId != id
                    && (!item.terminal || V2MethodTimingNeedsRelease(item))))
                    throw new InvalidOperationException("FLOW_METHOD_TIMING_CASE_BUSY");
            }
            var resource = V2ProposeResource(scope, kind, key, payloadJson, trace || methodTiming || kind == FlowNativeResourceKind.Workspace);
            return new FlowResourceRequestReceipt(resource.resourceId,
                !_acceptedV2.activeChild.resourceReceipts.Any(item => item.resourceId == resource.resourceId));
        }
        public FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId,
            FlowNativeResourceOperation operation)
        {
            var scope = V2RequireWritable(runId, instanceId);
            bool traceRelease = V2Action.StepId == "upilot.tracer_uninstall";
            if ((V2Action.StepId == MethodProfilerUninstall || traceRelease) && operation == FlowNativeResourceOperation.Release)
            {
                if (scope.Purpose != "CommittedPhase" || scope.Parent.activeChild.header.stage != "Normal")
                    throw new InvalidOperationException("FLOW_METHOD_TIMING_RELEASE_SCOPE");
                var timing = scope.Parent.activeChild.resourceReceipts.SingleOrDefault(item => item.resourceId == resourceId
                    && item.kind == (traceRelease ? "MethodTrace" : "MethodTiming") && item.recordIndex == -1);
                if (timing == null || !resourceId.StartsWith(runId + (traceRelease ? "/resource/MethodTrace/" : "/resource/MethodTiming/"), StringComparison.Ordinal))
                    throw new FlowStepException(traceRelease ? "TRACER_OWNER_REQUIRED" : "FLOW_METHOD_TIMING_OWNER_REQUIRED", "该会话不属于当前 Case。");
                if (V2FactBool(timing.ownedFactsJson, "released") || timing.operation == "Release" && timing.state == "IntentCommitted")
                    return new FlowResourceRequestReceipt(timing.resourceId, false);
                if (timing.operation != "Acquire" || timing.state != "Observed" || !timing.verified || !V2FactBool(timing.ownedFactsJson, "acquired"))
                    throw new FlowStepException("FLOW_METHOD_TIMING_ACQUIRE_UNVERIFIED", "安装未核验，不允许业务 Step 接管清理。");
                V2SetResourceIntent(timing, "Release", V2CurrentDeadline);
                timing.terminal = timing.verified = false; scope.Changed = true;
                return new FlowResourceRequestReceipt(timing.resourceId, true);
            }
            if (V2Action.StepId == "upilot.workspace_release" && operation == FlowNativeResourceOperation.Release)
            {
                if (scope.Parent.activeChild.header.finallyFailureAtUtcMs > 0 || _v2SafetyStop || scope.Purpose != "Execute")
                    throw new InvalidOperationException("FLOW_WORKSPACE_RELEASE_SCOPE_FORBIDDEN");
                if (resourceId != scope.Parent.activeChild.header.runId + "/resource/Workspace/case")
                    throw new InvalidOperationException("FLOW_WORKSPACE_ORIGINAL_OWNER_REQUIRED");
                var workspace = scope.Parent.activeChild.resourceReceipts.SingleOrDefault(item => item.resourceId == resourceId && item.kind == "Workspace" && item.recordIndex == -1);
                if (workspace == null) return new FlowResourceRequestReceipt(resourceId, false);
                if (workspace.state != "Observed")
                    throw new InvalidOperationException("FLOW_V2_RESOURCE_EFFECT_UNKNOWN");
                // Observed is adopted only after the original worker has ended. Creation/readback
                // failure does not revoke ownership; the disk release still checks marker/inventory.
                if (V2Fact(workspace.ownedFactsJson, "runId") != scope.Parent.activeChild.header.runId
                    || V2Fact(workspace.ownedFactsJson, "resourceId") != resourceId
                    || string.IsNullOrEmpty(V2Fact(workspace.ownedFactsJson, "manifestJson")))
                    throw new InvalidOperationException("FLOW_WORKSPACE_ORIGINAL_OWNER_REQUIRED");
                if (!V2FactBool(workspace.ownedFactsJson, "released"))
                {
                    V2SetResourceIntent(workspace, "Release", V2CurrentDeadline);
                    // The create/verify fault is retained by its original Step. This is a new explicit release observation.
                    workspace.errorCode = "";
                    workspace.terminal = workspace.verified = false; scope.Changed = true;
                }
                return new FlowResourceRequestReceipt(workspace.resourceId, true);
            }
            if (scope.Parent.activeChild.header.finallyFailureAtUtcMs > 0 || _v2SafetyStop
                || operation != FlowNativeResourceOperation.TestCancel && operation != FlowNativeResourceOperation.Release
                || scope.Purpose != "Cancel" && scope.Purpose != "Cleanup" && scope.Purpose != "CommittedPhase")
                throw new InvalidOperationException("FLOW_UTF_RESOURCE_OPERATION_SCOPE_FORBIDDEN");
            var target = scope.Parent.activeChild.resourceReceipts.SingleOrDefault(item => item.resourceId == resourceId
                && item.instanceId == instanceId && item.recordIndex == scope.RecordIndex && item.kind == "UnityTestRun");
            if (target == null) throw new InvalidOperationException("FLOW_UTF_ORIGINAL_RESOURCE_REQUIRED");
            if (target.state == "Unknown" || V2FactBool(target.ownedFactsJson, "testOwnershipUnknown"))
                throw new InvalidOperationException("FLOW_UTF_RESOURCE_EFFECT_UNKNOWN");
            if (target.terminal && target.verified) return new FlowResourceRequestReceipt(target.resourceId, false);
            string name = operation.ToString();
            if (target.state == "IntentCommitted")
            {
                if (target.operation != name) throw new InvalidOperationException("FLOW_UTF_RESOURCE_OPERATION_PENDING");
                return new FlowResourceRequestReceipt(target.resourceId, true);
            }
            // The persisted native cancellation receipt survives later Observe/Release tickets.
            if (operation == FlowNativeResourceOperation.TestCancel && V2FactBool(target.ownedFactsJson, "testCancelRequested"))
                return new FlowResourceRequestReceipt(target.resourceId, false);
            if (operation == FlowNativeResourceOperation.Release && (V2Fact(target.ownedFactsJson, "testRunnerState") != "inactive"
                || !V2FactBool(target.ownedFactsJson, "testResultAuthoritative") && !V2FactBool(target.ownedFactsJson, "testCancelAccepted")
                || V2FactBool(target.ownedFactsJson, "testEvidencePending")))
                throw new InvalidOperationException("FLOW_UTF_NORMAL_RELEASE_NOT_PROVEN");
            V2SetResourceIntent(target, name, V2CurrentDeadline); scope.Changed = true;
            return new FlowResourceRequestReceipt(target.resourceId, true);
        }
        public FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId)
        {
            RequireOwnerThread();
            if (!_callbackActive || V2Child?.header.runId != runId || V2Record?.instanceId != instanceId)
                throw new InvalidOperationException("FLOW_V2_RESOURCE_QUERY_SCOPE");
            var resource = V2Child.resourceReceipts.SingleOrDefault(item => item.resourceId == resourceId && (item.instanceId == instanceId || item.recordIndex == -1
                && (item.kind == "Workspace" || item.kind == "MethodTrace" && V2Action.StepId == "upilot.tracer_uninstall" || item.kind == "MethodTiming" && V2Action.StepId == MethodProfilerUninstall)));
            if (resource == null)
            {
                // A business callback may read only the current Ready parent's adopted facts.
                // It cannot propose Host/UiSession effects or copy their authority into the child.
                int index = V2CurrentFixtureIndex(_acceptedV2);
                var group = index < 0 ? null : _acceptedV2.fixtureGroups[index];
                if (group?.state == "Ready") resource = group.runtime.resources.SingleOrDefault(item => item.resourceId == resourceId
                    && item.instanceId == group.runtime.activationId && item.recordIndex == -2);
            }
            if (resource == null) throw new InvalidOperationException("FLOW_V2_RESOURCE_NOT_ACCEPTED");
            return new FlowNativeResourceObservation(resource.resourceId, resource.ownedFactsJson, resource.terminal, resource.verified, resource.errorCode);
        }
        private FlowNativeResourceRequest V2ResourceRequest(FlowResourceCheckpoint resource) => new(V2Child.header.runId,
            _acceptedV2.suite.operationId, resource.instanceId, resource.resourceId,
            (FlowNativeResourceKind)Enum.Parse(typeof(FlowNativeResourceKind), resource.kind), resource.payloadJson, resource.deadlineUtcMs);
        private FlowCommittedResourcePhase V2ResourcePhase(FlowResourceCheckpoint resource) => new(V2ResourceRequest(resource),
            (FlowNativeResourceOperation)Enum.Parse(typeof(FlowNativeResourceOperation), resource.operation), resource.ticketId, resource.ownedFactsJson);

        private FlowResourceCheckpoint V2ProposeResource(V2CallbackDraft scope, FlowNativeResourceKind kind, string key, string payload, bool caseOwned = false)
        {
            string id = (caseOwned ? scope.Parent.activeChild.header.runId : scope.Record.instanceId) + "/resource/" + kind + "/" + key;
            var prior = scope.Parent.activeChild.resourceReceipts.SingleOrDefault(item => item.resourceId == id);
            if (prior != null)
            {
                if (prior.payloadJson != payload || prior.kind != kind.ToString()) throw new InvalidOperationException("FLOW_V2_RESOURCE_KEY_CONFLICT");
                return prior;
            }
            if (scope.Parent.activeChild.resourceReceipts.Length >= 4096) throw new InvalidOperationException("FLOW_V2_RESOURCE_LIMIT");
            var request = new FlowNativeResourceRequest(scope.Parent.activeChild.header.runId, scope.Parent.suite.operationId,
                scope.Record.instanceId, id, kind, payload, V2CurrentDeadline);
            var prepared = V2Host.NativeResources.Prepare(request); // Exact native identity/baseline only, zero effects/IO writes.
            if (prepared == null || prepared.ResourceId != id) throw new InvalidDataException("FLOW_V2_RESOURCE_PREPARATION_INVALID");
            var receipt = new FlowResourceCheckpoint { recordIndex = caseOwned ? -1 : scope.RecordIndex,
                resourceId = id, instanceId = scope.Record.instanceId, kind = kind.ToString(), payloadJson = payload,
                ownedFactsJson = prepared.FactsJson, state = "IntentCommitted", ticketId = Guid.NewGuid().ToString("N"),
                operation = kind == FlowNativeResourceKind.Capture || kind == FlowNativeResourceKind.AssetTransfer ? "Prepare"
                    : kind == FlowNativeResourceKind.UnityTestRun ? "TestExecute" : "Acquire", deadlineUtcMs = V2CurrentDeadline,
                errorCode = "",
                terminal = false, verified = false };
            receipt.deadlineUtcMs = V2ResourceDeadline(receipt, receipt.operation, receipt.deadlineUtcMs);
            scope.Parent.activeChild.resourceReceipts = scope.Parent.activeChild.resourceReceipts.Concat(new[] { receipt }).ToArray();
            scope.Changed = true;
            return receipt;
        }

        private void V2StartCapture(string runId, string instanceId)
        {
            var scope = V2RequireWritable(runId, instanceId);
            // The compiled, visible preparation action may precede the first business action.
            bool afterPreparation = scope.RecordIndex == 1
                && scope.Parent.activeChild.occurrences[0].nodeId == scope.Parent.activeChild.control.caseId + "/__prepare_mode"
                && V2FindNode(scope.Parent.activeChild.occurrences[0].nodeId) is FlowAction preparation
                && (preparation.StepId == "upilot.enter_edit_mode" || preparation.StepId == "upilot.enter_play_mode")
                && scope.Parent.activeChild.header.steps[0].outcome == FlowStepStatus.Succeeded;
            if ((scope.RecordIndex != 0 && !afterPreparation) || V2Action.StepId != "upilot.console_capture_start")
                throw new InvalidOperationException("STEP_CAPTURE_OWNERSHIP_CONFLICT");
            bool text = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(_acceptedV2.acceptedPlan.executionSettingsJson ?? "{}"), "flowConsoleText")?.Value == "true";
            var verification = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(V2Action.ArgumentsJson), "verification")?.Value ?? "auto";
            if (verification != "auto" && verification != "full") throw new InvalidDataException("FLOW_CAPTURE_VERIFICATION_MODE");
            var definition = _v2Plan.Cases.Single(c => c.CaseId == scope.Parent.activeChild.control.caseId);
            bool diagnostic = text && verification == "auto" && FlowCaseCaptureBookmarks.HeaderPolicy(FlowCompiledPlanReader.ReadCaseLogPolicy(definition), _v2Plan.LegacyConsolePolicy);
            var payload = V2Object(("sealPolicy", diagnostic ? "writerIfOwned" : text && verification == "auto" ? "casePolicy" : "full"), ("credentialPath", _captureStorePath + "." + runId + ".credential"), ("title", "Flow " + runId), ("segmentPolicy", text ? "runText" : FlowRunOutput.Slim(_acceptedV2) ? "onMessage" : "always"), ("outputDirectory", text ? _acceptedV2.suite.reportDirectory : _acceptedV2.storageFormatVersion >= 5 ? Path.Combine(_acceptedV2.suite.reportDirectory, "evidence", "console") : ""));
            V2ProposeResource(scope, FlowNativeResourceKind.Capture, "case", payload, true);
            scope.Parent.activeChild.header.captureOwned = true; scope.Parent.activeChild.header.captureStartIntent = true;
        }
        private void V2ObserveCapture(string runId, string instanceId)
        {
            RequireOwnerThread();
            if (!_callbackActive || V2Child?.header.runId != runId || V2Record?.instanceId != instanceId
                || string.IsNullOrEmpty(V2Child.header.captureSessionId)) throw new InvalidOperationException("STEP_CAPTURE_START_UNCONFIRMED");
            var capture = V2Child.resourceReceipts.SingleOrDefault(item => item.kind == "Capture");
            if (capture == null || !V2FactBool(capture.ownedFactsJson, "acquired") || capture.state == "Unknown")
                throw new InvalidOperationException("STEP_CAPTURE_START_UNCONFIRMED");
        }
        private string V2Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel)
        {
            RequireOwnerThread();
            if (!_callbackActive || V2Child?.header.runId != runId || V2Record?.instanceId != instanceId)
                throw new InvalidOperationException("STEP_SNAPSHOT_IDENTITY_INVALID");
            string id = instanceId + "/resource/Snapshot/" + evidenceKey;
            if (arguments != null)
            {
                var scope = V2RequireWritable(runId, instanceId);
                var snapshotOptions = FlowJsonCodec.ParseObject(string.IsNullOrEmpty(arguments) ? "{}" : arguments);
                void Default(string key, int milliseconds)
                {
                    if (FlowJsonSchema.Property(snapshotOptions, key) == null) FlowJsonCodec.SetProperty(snapshotOptions, key,
                        new XElement("root", new XAttribute("type", "number"), (milliseconds / 1000d).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                Default("timeoutSeconds", RuntimeTimeouts.snapshotWaitMs); Default("cancelGraceSeconds", RuntimeTimeouts.snapshotCancelMs);
                arguments = FlowCanonicalJson.Write(snapshotOptions);
                V2ProposeResource(scope, FlowNativeResourceKind.Snapshot, evidenceKey,
                    V2Object(("evidenceKey", evidenceKey), ("arguments", arguments), ("reportDirectory", V2Child.header.reportDirectory),
                        ("evidenceDirectory", _acceptedV2.storageFormatVersion >= 5 ? Path.Combine(V2Child.header.reportDirectory, "evidence", "snapshots") : "")));
                return "{\"status\":\"Running\"}";
            }
            var resource = V2Child.resourceReceipts.SingleOrDefault(item => item.resourceId == id)
                ?? throw new InvalidOperationException("STEP_SNAPSHOT_NOT_FOUND");
            if (cancel)
            {
                var scope = V2RequireWritable(runId, instanceId);
                var target = scope.Parent.activeChild.resourceReceipts.Single(item => item.resourceId == id);
                V2SetResourceIntent(target, "Release", V2CurrentDeadline); scope.Changed = true;
                return "{\"status\":\"Running\"}";
            }
            var jobJson = V2Fact(resource.ownedFactsJson, "jobJson");
            if (resource.state == "Unknown") return "{\"status\":\"Failed\",\"errorCode\":\"STEP_SNAPSHOT_UNCONFIRMED\"}";
            if (!resource.terminal || !resource.verified) return "{\"status\":\"Running\"}";
            var job = string.IsNullOrEmpty(jobJson) ? null : FlowJsonCodec.ParseObject(jobJson);
            string status = job == null ? "" : FlowJsonSchema.Property(job, "status")?.Value;
            bool Flag(XElement value, string key) => FlowJsonSchema.Property(value, key)?.Value == "true";
            var targets = job == null ? null : FlowJsonSchema.Property(job, "targets");
            var artifacts = job == null ? null : FlowJsonSchema.Property(job, "artifacts");
            bool canceled = resource.operation == "Release" || status == "cancelled";
            bool accepted = job != null && status == "completed" && Flag(job, "success")
                && targets != null && targets.Elements().Any() && artifacts != null && artifacts.Elements().Any()
                && artifacts.Elements().All(item => Flag(item, "acceptedAsEvidence"))
                && targets.Elements().All(item => {
                    var provenance = FlowJsonSchema.Property(item, "provenance");
                    return Flag(item, "success") && provenance != null && Flag(provenance, "pixelSourceVerified")
                        && !Flag(provenance, "occlusionSensitive");
                });
            if (accepted && !canceled && string.IsNullOrEmpty(resource.errorCode)) return "{\"status\":\"Succeeded\"}";
            var payload = FlowJsonCodec.ParseObject(resource.payloadJson);
            var options = FlowJsonCodec.ParseObject(FlowJsonSchema.Property(payload, "arguments").Value);
            bool required = FlowJsonSchema.Property(options, "required")?.Value != "false";
            if (!required && string.IsNullOrEmpty(resource.errorCode)) return "{\"status\":\"SucceededWithWarnings\"}";
            return V2Object(("status", "Failed"), ("errorCode", !string.IsNullOrEmpty(resource.errorCode) ? resource.errorCode
                : canceled ? "STEP_SNAPSHOT_CANCELED" : "STEP_SNAPSHOT_NOT_ACCEPTED"));
        }
        private string V2SnapshotError(string runId, string instanceId, string evidenceKey)
        {
            RequireOwnerThread();
            if (!_callbackActive || _v2Callback == null || V2Child?.header.runId != runId || V2Record?.instanceId != instanceId)
                throw new InvalidOperationException("STEP_SNAPSHOT_IDENTITY_INVALID");
            var resource = V2Child.resourceReceipts.Single(item => item.resourceId == instanceId + "/resource/Snapshot/" + evidenceKey);
            return V2Object(("message", "Snapshot evidence did not complete successfully."), ("diagnostic", V2Fact(resource.ownedFactsJson, "jobJson")));
        }
        private void V2SetResourceIntent(FlowResourceCheckpoint resource, string operation, long deadline, bool allowOwnedUnknown = false)
        {
            if (resource.state == "IntentCommitted") return;
            if (resource.state == "Unknown" && !(allowOwnedUnknown && operation == "Release"
                && (resource.kind == "Capture" || resource.kind == "Snapshot" || resource.kind == "Gizmos" || resource.kind == "MethodTiming" || resource.kind == "MethodTrace")
                && V2HasOwnedResourceFacts(resource)))
                throw new InvalidOperationException("FLOW_V2_RESOURCE_EFFECT_UNKNOWN");
            resource.deadlineUtcMs = V2ResourceDeadline(resource, operation, deadline);
            resource.operation = operation; resource.state = "IntentCommitted";
            resource.ticketId = Guid.NewGuid().ToString("N");
        }
        private long V2ResourceDeadline(FlowResourceCheckpoint resource, string operation, long deadline)
        {
            if (resource.kind == "Snapshot" && (operation == "Acquire" || operation == "Release"))
            {
                var payload = FlowJsonCodec.ParseObject(resource.payloadJson);
                string arguments = FlowJsonSchema.Property(payload, "arguments")?.Value;
                var options = FlowJsonCodec.ParseObject(string.IsNullOrEmpty(arguments) ? "{}" : arguments);
                string key = operation == "Acquire" ? "timeoutSeconds" : "cancelGraceSeconds";
                double seconds = FlowJsonSchema.Property(options, key) is XElement configured
                    ? double.Parse(configured.Value, System.Globalization.CultureInfo.InvariantCulture)
                    : (operation == "Acquire" ? RuntimeTimeouts.snapshotWaitMs : RuntimeTimeouts.snapshotCancelMs) / 1000d;
                if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0 || seconds > int.MaxValue / 1000d)
                    throw new FormatException("Invalid Snapshot timeout.");
                deadline = Math.Min(deadline, checked(_clock() + (long)Math.Ceiling(seconds * 1000)));
            }
            return deadline;
        }

        private bool V2TickResources()
        {
            if (V2Child == null) return false;
            var failed = V2Child.resourceReceipts.FirstOrDefault(item => !string.IsNullOrEmpty(item.errorCode)
                && (item.recordIndex == V2Child.header.cursor || item.recordIndex == -1 && item.instanceId == V2Record?.instanceId)
                && V2Record?.stage != "Completed"
                && V2Record?.error?.code != item.errorCode);
            if (failed != null && !_v2SafetyStop && V2Child.header.finallyFailureAtUtcMs == 0)
            {
                // The resource boundary already reported its native failure. This transition records the Step outcome.
                V2FailAction(failed.errorCode, FlowStepStatus.Failed, cleanup: V2Record.stage != "Executing", alreadyReported: true);
                return true;
            }
            var pending = V2Child.resourceReceipts.FirstOrDefault(item => item.state == "IntentCommitted"
                && !(item.kind == "UnityTestRun" && (_v2SafetyStop || V2Child.header.finallyFailureAtUtcMs > 0)));
            if (pending != null)
            {
                if (_clock() >= V2EffectiveResourceDeadline(pending))
                { V2FailResource(pending, new TimeoutException("FLOW_V2_RESOURCE_DEADLINE_EXPIRED"), synthetic: true); return true; }
                // Keep the original ticket/deadline while the owned Runner changes mode.
                if (pending.kind == "UnityTestRun" && pending.operation != "Observe" && V2UnityTestTransitionPending()) return true;
                V2DispatchResource(pending);
                return true;
            }
            // Native callbacks freeze pending facts only. Polling remains pure; every evidence
            // flush, cancellation and normal release gets its own accepted original-slot ticket.
            if (!_v2SafetyStop && V2Child.header.finallyFailureAtUtcMs == 0)
            foreach (var resource in V2Child.resourceReceipts.Where(item => item.kind == "UnityTestRun"
                && item.state == "Observed" && !item.verified && string.IsNullOrEmpty(item.errorCode)
                && item.recordIndex == V2Child.header.cursor && V2Record?.stage != "Completed"))
            {
                long phaseDeadline = V2CurrentDeadline;
                if (_clock() >= phaseDeadline) return false; // Original Action transitions into its own Cleanup first.
                FlowNativeResourceObservation observed;
                try { observed = V2Host.NativeResources.Observe(V2ResourceRequest(resource), resource.ownedFactsJson); }
                catch (Exception error) { V2FailResource(resource, error); return true; }
                if (observed == null || observed.ResourceId != resource.resourceId)
                { V2FailResource(resource, new InvalidDataException("FLOW_UTF_OBSERVATION_IDENTITY_INVALID"), synthetic: true); return true; }
                bool flush = V2FactBool(observed.FactsJson, "testEvidencePending");
                bool release = !flush && !V2FactBool(observed.FactsJson, "testOwnershipUnknown")
                    && V2FactBool(observed.FactsJson, "testEditorCleanupReady")
                    && V2Fact(observed.FactsJson, "testRunnerState") == "inactive"
                    && (V2FactBool(observed.FactsJson, "testResultAuthoritative") || V2FactBool(observed.FactsJson, "testCancelAccepted"))
                    && !observed.Terminal;
                V2ReportResourceObservation(resource, observed);
                if (observed.FactsJson == resource.ownedFactsJson && !flush && !release) continue;
                var candidate = FlowExecutionDraft.Create(_acceptedV2);
                var target = candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId);
                V2ApplyResourceObservation(candidate, target, observed);
                if (string.IsNullOrEmpty(observed.ErrorCode) && (flush || release))
                    V2SetResourceIntent(target, flush ? "Observe" : "Release", phaseDeadline);
                QueueV2Parent(candidate, flush ? "UnityTestEvidenceIntent" : release ? "UnityTestReleaseIntent" : "UnityTestObservation",
                    phaseDeadline, evidenceOnly: true);
                return true;
            }
            // Observe only original native identities; no Start/Cancel/Set hides in this branch.
            foreach (var resource in V2Child.resourceReceipts.Where(item => item.state == "Observed" && !item.verified
                && string.IsNullOrEmpty(item.errorCode)
                && (item.kind == "Snapshot" || item.kind == "Capture" && item.operation == "Release")))
            {
                if (_clock() >= V2ResourceCleanupDeadline(_acceptedV2, resource))
                { V2FailResource(resource, new TimeoutException("FLOW_V2_RESOURCE_OBSERVATION_EXPIRED"), synthetic: true); return true; }
                FlowNativeResourceObservation observation;
                try { observation = V2Host.NativeResources.Observe(V2ResourceRequest(resource), resource.ownedFactsJson); }
                catch (Exception error) { V2FailResource(resource, error); return true; }
                V2ReportResourceObservation(resource, observation);
                if (observation.Terminal)
                {
                    var candidate = FlowExecutionDraft.Create(_acceptedV2);
                    var target = candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId);
                    V2ApplyResourceObservation(candidate, target, observation);
                    if (string.IsNullOrEmpty(observation.ErrorCode))
                        V2SetResourceIntent(target, "Verify", V2ResourceCleanupDeadline(candidate, resource));
                    QueueV2Parent(candidate, "ResourceVerifyIntent", V2PersistenceDeadline(candidate), evidenceOnly: true);
                    return true;
                }
                if (resource.kind == "Snapshot" && observation.FactsJson != resource.ownedFactsJson)
                {
                    var candidate = FlowExecutionDraft.Create(_acceptedV2);
                    V2ApplyResourceObservation(candidate, candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId), observation);
                    QueueV2Parent(candidate, "ResourceObservation", V2PersistenceDeadline(candidate), evidenceOnly: true);
                    return true;
                }
            }
            if (V2Record?.stage == "ResourceCleaning")
            {
                var owned = V2Child.resourceReceipts.FirstOrDefault(item => item.recordIndex == V2Child.header.cursor
                    && !item.verified && (item.kind == "Snapshot" || item.kind == "Gizmos"));
                if (owned != null)
                {
                    var candidate = FlowExecutionDraft.Create(_acceptedV2);
                    V2SetResourceIntent(candidate.activeChild.resourceReceipts.Single(item => item.resourceId == owned.resourceId), "Release", V2CurrentDeadline);
                    QueueV2Parent(candidate, "ResourceReleaseIntent", V2CurrentDeadline, evidenceOnly: true);
                    return true;
                }
                var complete = FlowExecutionDraft.Create(_acceptedV2);
                var record = complete.activeChild.header.steps[complete.activeChild.header.cursor];
                record.stage = "Completed"; record.finishedAtUtcMs = _clock(); record.cleanupState = "Verified";
                V2CommitRecordOutputs(record);
                V2CloseLogInterval(complete, complete.activeChild.header.cursor);
                QueueV2Parent(complete, "ActionCompletion", V2CurrentDeadline, evidenceOnly: true);
                return true;
            }
            return false;
        }
        private bool V2UnityTestTransitionPending()
        {
            if (V2Child == null || V2Record == null || !V2Child.resourceReceipts.Any(item => item.kind == "UnityTestRun"
                && item.recordIndex == V2Child.header.cursor && !item.verified)) return false;
            // Waiting grants neither callback nor native-effect permission.
            return V2Host.CheckAcceptedActionAdmission(this, V2Action, FlowCompiledPlanReader.ReadActionMetadata(V2Action), false)
                == "STEP_MODE_TRANSITION_BUSY";
        }
        private long V2ResourceCleanupDeadline(FlowSuiteCheckpointV2 parent, FlowResourceCheckpoint resource)
        {
            if (parent.activeChild.header.finallyFailureAtUtcMs > 0) return parent.activeChild.header.finallyCleanupDeadlineUtcMs;
            if (_v2SafetyStop) return _v2SafetyDeadline;
            if (parent.activeChild.header.finalizationDeadlineUtcMs > 0) return parent.activeChild.header.finalizationDeadlineUtcMs;
            return resource.recordIndex >= 0 && resource.recordIndex < parent.activeChild.header.steps.Count
                && parent.activeChild.header.steps[resource.recordIndex].cleanupStartedAtUtcMs > 0
                ? V2Deadline(parent.activeChild.header.steps[resource.recordIndex].cleanupStartedAtUtcMs,
                    ((FlowAction)V2FindNode(parent.activeChild.occurrences.Single(item => item.recordIndex == resource.recordIndex).nodeId)).CleanupTimeoutMs,
                    V2CleanupDeadlineCap(parent.activeChild.header))
                : resource.deadlineUtcMs;
        }

        private void V2DispatchResource(FlowResourceCheckpoint resource)
        {
            bool ownedCleanup = (resource.operation == "Release" || resource.operation == "Verify" || resource.operation == "Observe")
                && (resource.kind == "Capture" || resource.kind == "Snapshot" || resource.kind == "Gizmos" || resource.kind == "MethodTiming" || resource.kind == "MethodTrace");
            bool frameworkRelease = V2Child.header.finallyFailureAtUtcMs > 0 || _v2SafetyStop
                || V2Child.header.stage == "Finalizing" && ownedCleanup;
            long effectiveDeadline = V2EffectiveResourceDeadline(resource);
            if (frameworkRelease && !ownedCleanup)
                throw new InvalidOperationException("FLOW_V2_TERMINAL_RESOURCE_SCOPE_FORBIDDEN");
            bool actionEffects = resource.kind == "UnityTestRun" && resource.operation != "Observe" || resource.operation == "Acquire" || resource.operation == "Import"
                || resource.kind == "AssetTransfer" && resource.operation == "Prepare"
                || resource.kind == "Artifact";
            if (frameworkRelease || resource.kind == "UnityTestRun" && resource.operation == "Observe")
            {
                string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
                if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            }
            else if (V2WaitForAdmission(actionEffects)) return;
            V2ClaimResource(resource, frameworkRelease, effectiveDeadline);
            var phase = V2ResourcePhase(resource);
            var performance = _v2Performance;
            string performanceRun = V2Child.header.runId, performanceInstance = resource.instanceId;
            string performanceName = "resource/" + resource.kind + "/" + resource.operation;
            bool workerOperation = resource.kind == "Artifact" || resource.kind == "Workspace" && resource.operation != "Import" || resource.operation == "Verify"
                || resource.kind == "AssetTransfer" && (resource.operation == "Prepare" || resource.operation == "Acquire")
                || resource.kind == "Capture" && (resource.operation == "Prepare" || resource.operation == "Observe");
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            bool nativeErrorQueued = false;
            if (resource.kind == "Snapshot" && resource.operation == "Acquire" || resource.kind == "UnityTestRun"
                || resource.kind == "Capture" && resource.operation == "Release" && V2FactBool(resource.ownedFactsJson, "runText"))
            {
                var asynchronous = V2Host.NativeResources as IFlowV2NativeResourceAsync
                    ?? throw new InvalidOperationException("FLOW_V2_NATIVE_ASYNC_REQUIRED");
                string id = resource.resourceId;
                QueueV2Parent(candidate, "ResourceNativeAsyncObservation", effectiveDeadline, evidenceOnly: true,
                    adopted: () => { if (!nativeErrorQueued) V2ReportResourceDiagnostic(id); },
                    nativeStart: (guard, release, worker, action) => asynchronous.ExecuteCommittedAsync(phase, guard, release, worker, action),
                    nativeResourceId: id, actionAdmission: resource.kind != "UnityTestRun" && resource.kind != "Capture",
                    nativeResult: (parent, observed) => {
                        nativeErrorQueued = observed.NativeError != null;
                        V2ApplyResourceObservation(parent, parent.activeChild.resourceReceipts.Single(item => item.resourceId == id), observed);
                    });
                return;
            }
            if (workerOperation)
            {
                var worker = V2Host.NativeResources as IFlowV2NativeResourceWorker
                    ?? throw new InvalidOperationException("FLOW_V2_NATIVE_WORKER_REQUIRED");
                string id = resource.resourceId;
                var diagnostics = _v2NativeDiagnostics;
                QueueV2Parent(candidate, "ResourceNativeObservation", effectiveDeadline,
                    adopted: () => { if (!nativeErrorQueued) V2ReportResourceDiagnostic(id); }, evidenceOnly: true, actionAdmission: !frameworkRelease && actionEffects,
                    workerTransform: (parent, guard) => {
                        guard();
                        FlowNativeResourceObservation observed;
                        using (performance.Measure(performanceName, performanceRun, performanceInstance))
                            observed = worker.ExecuteFrozen(phase, guard);
                        if (observed?.NativeError != null) { diagnostics.Enqueue(observed.NativeError); nativeErrorQueued = true; }
                        guard();
                        var target = parent.activeChild.resourceReceipts.Single(item => item.resourceId == id);
                        V2ApplyResourceObservation(parent, target, observed);
                        if (!string.IsNullOrEmpty(observed.ErrorCode)) return parent;
                        if (phase.Operation == FlowNativeResourceOperation.Prepare)
                            V2SetResourceIntent(target, "Acquire", target.deadlineUtcMs);
                        else if ((phase.Resource.Kind == FlowNativeResourceKind.AssetTransfer || phase.Resource.Kind == FlowNativeResourceKind.Workspace) && phase.Operation == FlowNativeResourceOperation.Acquire)
                            V2SetResourceIntent(target, "Import", target.deadlineUtcMs);
                        return parent;
                    });
                return;
            }
            FlowNativeResourceObservation nativeObservation = null;
            string resourceFenceRaw = _v2LastFenceRaw;
            string acceptedCommitId = _acceptedV2.commitId;
            var ownerEligible = V2Host.CaptureWorkerEligibility(_acceptedV2.suite.serviceLifecycleId, _acceptedV2.suite.editorIdentity)
                ?? throw new InvalidOperationException("FLOW_V2_WORKER_ELIGIBILITY_REQUIRED");
            try
            {
                FlowNativeResourceObservation observed;
                // Framework-owned release scope grants no business writes and is valid for exact
                // existing tickets only. It never invokes any Step callback after hard failure.
                using (performance.Measure(performanceName, performanceRun, performanceInstance))
                using (_host.EnterCallback(this, false, () => V2FreezeSafety("STEP_COMPILATION_STARTED", "资源操作回调中的 Unity 编译开始事件")))
                {
                    if (_clock() >= effectiveDeadline) throw new TimeoutException("FLOW_V2_RESOURCE_DEADLINE_EXPIRED");
                    observed = V2Host.NativeResources.ExecuteCommitted(phase, () => {
                        RequireOwnerThread();
                        RequireV2FenceRaw(resourceFenceRaw);
                        if (_clock() >= effectiveDeadline || _suiteStorageDisposed || !ownerEligible()
                            || _acceptedV2.commitId != acceptedCommitId
                            || _acceptedV2.suite.serviceLifecycleId != _host.ServiceLifecycleId
                            || _acceptedV2.suite.editorIdentity != _host.EditorIdentity)
                            throw new InvalidOperationException("FLOW_V2_RESOURCE_OWNER_REVOKED");
                        if (!frameworkRelease) V2RequireAdmission(actionEffects);
                        else
                        {
                            string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
                            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
                        }
                    });
                }
                nativeObservation = observed;
                V2ApplyResourceObservation(candidate, candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId), observed);
                if (string.IsNullOrEmpty(observed.ErrorCode) && (resource.kind == "AssetTransfer" || resource.kind == "Workspace") && resource.operation == "Import")
                    V2SetResourceIntent(candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId), "Verify", resource.deadlineUtcMs);
                if (!string.IsNullOrEmpty(observed.ErrorCode) && V2Record != null && V2Child.header.finallyFailureAtUtcMs == 0 && !_v2SafetyStop)
                    V2ApplyFailure(candidate, observed.ErrorCode, FlowStepStatus.Failed, observed.NativeError);
                else V2ReportResourceObservation(resource, observed);
                if (resource.kind == "Capture" && resource.operation == "Acquire" && string.IsNullOrEmpty(observed.ErrorCode)
                    && V2FactBool(observed.FactsJson, "acquired") && !string.IsNullOrEmpty(candidate.activeChild.header.captureSessionId))
                {
                    string session = candidate.activeChild.header.captureSessionId;
                    _evidence = _host.BorrowCapture(session);
                    var capture = candidate.activeChild.header;
                    capture.captureStartSequence = V2MarkBoundary(capture, capture.runId, false);
                    // Capture acquisition is itself a Step. Earlier preparation had no session.
                    V2MarkStepStart(capture, resource.instanceId);
                    candidate.activeChild.header.intervalStartSequence = candidate.activeChild.header.captureStartSequence;
                }
                QueueV2Parent(candidate, "ResourceNativeObservation", V2PersistenceDeadline(candidate), evidenceOnly: true);
            }
            catch (Exception error) { V2FailResource(resource, error, nativeObservation); }
        }
        private long V2EffectiveResourceDeadline(FlowResourceCheckpoint resource) => V2Child.header.finallyFailureAtUtcMs > 0
            ? Math.Min(resource.deadlineUtcMs, V2Child.header.finallyCleanupDeadlineUtcMs)
            : _v2SafetyStop ? Math.Min(resource.deadlineUtcMs, _v2SafetyDeadline) : resource.deadlineUtcMs;

        private void V2ClaimResource(FlowResourceCheckpoint resource, bool frameworkRelease, long effectiveDeadline)
        {
            string raw = _host.GetSessionString(SuiteFenceKey, "");
            var fence = V2Host.DecodeV2SessionFence(raw);
            if (_v2LastFence == null || raw != V2Host.EncodeV2SessionFence(_v2LastFence) || fence.storagePending || fence.storageFailed
                || fence.commitId != _acceptedV2.commitId || fence.operationId != _acceptedV2.suite.operationId)
                throw new InvalidDataException("FLOW_V2_RESOURCE_FENCE_MISMATCH");
            if (fence.callbackDispatched && fence.phaseTicketId == resource.ticketId)
                throw new InvalidOperationException("FLOW_V2_RESOURCE_DISPATCH_UNKNOWN");
            fence.callbackClaimId = Guid.NewGuid().ToString("N"); fence.callbackOccurrenceId = resource.instanceId;
            fence.callbackCommitId = _acceptedV2.commitId;
            fence.callbackPurpose = frameworkRelease ? "FrameworkRelease" : "NativeResource";
            fence.phaseTicketId = resource.ticketId; fence.callbackDispatched = true;
            SaveV2Fence(fence);
            if (_clock() >= effectiveDeadline) throw new TimeoutException("FLOW_V2_RESOURCE_DEADLINE_EXPIRED");
            if (frameworkRelease || resource.kind == "UnityTestRun" && resource.operation == "Observe")
            {
                string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
                if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            }
            else V2RequireAdmission(resource.operation == "Acquire" || resource.kind == "UnityTestRun");
        }

        private static void V2ApplyResourceObservation(FlowSuiteCheckpointV2 parent, FlowResourceCheckpoint resource, FlowNativeResourceObservation observed)
        {
            if (observed == null || resource.resourceId != observed.ResourceId) throw new InvalidDataException("FLOW_V2_RESOURCE_OBSERVATION_IDENTITY");
            FlowJsonCodec.ParseObject(observed.FactsJson);
            resource.ownedFactsJson = observed.FactsJson; resource.state = "Observed";
            resource.errorCode = observed.ErrorCode;
            resource.terminal = observed.Terminal; resource.verified = observed.Verified && observed.Terminal;
            var header = parent.activeChild.header;
            if (resource.kind == "Capture")
            {
                header.captureSessionId = V2Fact(observed.FactsJson, "sessionId");
                if (resource.operation == "Verify" && resource.verified)
                {
                    header.captureStopVerified = true;
                    var manifest = FlowJsonCodec.ParseObject(V2Fact(observed.FactsJson, "manifestJson"));
                    var next = FlowJsonSchema.Property(manifest, "nextSequence");
                    if ((string)next?.Attribute("type") != "number" || !long.TryParse(next.Value,
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long end)
                        || end < header.captureStartSequence)
                        throw new InvalidDataException("FLOW_V2_CAPTURE_RANGE_UNCONFIRMED");
                    header.captureEndSequence = end;
                    if (FlowJsonSchema.Property(manifest, "stopDisposition")?.Value == "manual_preemption")
                    {
                        // Verified files and cleanup, but the Case did not capture its full lifetime.
                        var interrupted = new FlowStepError { code = "FLOW_CAPTURE_MANUALLY_PREEMPTED", message = "日志采集被 Flow Runner 人工提前终止：" + header.captureSessionId };
                        if (string.IsNullOrEmpty(header.error?.code)) header.error = interrupted;
                        else if (header.error.code != interrupted.code && !header.secondaryErrors.Any(e => e.code == interrupted.code)) header.secondaryErrors.Add(interrupted);
                    }
                    // Attribute the final accepted tail to the last occurrence without extending
                    // the fixed Capture range or inventing an empty policy selector.
                    if (header.steps.Count > 0 && end > header.intervalStartSequence)
                    {
                        int index = header.steps.Count - 1;
                        header.intervals.Add(new FlowLogInterval { caseId = header.steps[index].instanceId,
                            phaseId = parent.activeChild.occurrences.Single(item => item.recordIndex == index).phase,
                            fromSequenceInclusive = header.intervalStartSequence, toSequenceExclusive = end });
                        header.intervalStartSequence = end;
                    }
                }
            }
            if (resource.kind == "Artifact" && resource.verified)
            {
                var artifact = new FlowReportArtifact { kind = V2Fact(observed.FactsJson, "kind"), instanceId = resource.instanceId,
                    path = V2Fact(observed.FactsJson, "path"), sha256 = V2Fact(observed.FactsJson, "sha256"),
                    projectRelativePath = V2Fact(observed.FactsJson, "projectRelativePath"),
                    bytes = long.Parse(V2Fact(observed.FactsJson, "bytes"), System.Globalization.CultureInfo.InvariantCulture) };
                if (!header.registeredArtifacts.Any(item => item.path == artifact.path)) header.registeredArtifacts.Add(artifact);
            }
            string artifactsJson = V2Fact(observed.FactsJson, "artifactsJson");
            if (resource.verified && !string.IsNullOrEmpty(artifactsJson))
            {
                var artifacts = FlowJsonCodec.ParseJson(artifactsJson);
                if ((string)artifacts.Attribute("type") != "array") throw new InvalidDataException("FLOW_V2_RESOURCE_ARTIFACTS_INVALID");
                foreach (var item in artifacts.Elements())
                {
                    string Field(string key) => FlowJsonSchema.Property(item, key)?.Value ?? "";
                    var artifact = new FlowReportArtifact { kind = Field("kind"), instanceId = resource.instanceId,
                        path = Field("path"), projectRelativePath = Field("projectRelativePath"), sha256 = Field("sha256"),
                        bytes = long.Parse(Field("bytes"), System.Globalization.CultureInfo.InvariantCulture) };
                    if (artifact.kind == FlowUnityLogFormat.Kind)
                    {
                        if (Field("referenceVersion") != "2" || Field("recordId") != header.captureSessionId || Field("runId") != header.runId) throw new InvalidDataException("FLOW_CAPTURE_RANGE_IDENTITY");
                        artifact.referenceVersion=2; artifact.recordId=header.captureSessionId; artifact.runId=header.runId;
                        artifact.offset=long.Parse(Field("offset"),System.Globalization.CultureInfo.InvariantCulture);
                        artifact.firstLine=long.Parse(Field("firstLine"),System.Globalization.CultureInfo.InvariantCulture);
                        artifact.lastLine=long.Parse(Field("lastLine"),System.Globalization.CultureInfo.InvariantCulture);
                    }
                    bool recorded = false;
                    foreach (var prior in header.registeredArtifacts.Where(value => SamePath(value.path, artifact.path)))
                    {
                        bool alias = resource.kind == "Capture" && resource.operation == "Verify"
                            && prior.instanceId == artifact.instanceId && prior.projectRelativePath == artifact.projectRelativePath
                            && FlowConsolePolicyStorage.IsMetadataAlias(prior.kind, artifact.kind);
                        if (prior.sha256 != artifact.sha256 || prior.bytes != artifact.bytes || prior.kind != artifact.kind && !alias)
                            throw new InvalidDataException("FLOW_V2_RESOURCE_ARTIFACT_CONFLICT");
                        recorded |= prior.kind == artifact.kind;
                    }
                    if (!recorded) header.registeredArtifacts.Add(artifact);
                }
            }
        }
        private void V2ReportResourceObservation(FlowResourceCheckpoint resource, FlowNativeResourceObservation observation)
        {
            if (observation.NativeError != null || !string.IsNullOrEmpty(observation.ErrorCode))
                V2ReportFailure("Flow", "Native resource " + resource.resourceId + ": " + observation.ErrorCode,
                    observation.NativeError, resource.instanceId, true, code: observation.ErrorCode);
        }

        private void V2ReportResourceDiagnostic(string resourceId)
        {
            var resource = V2Child.resourceReceipts.Single(item => item.resourceId == resourceId);
            if (string.IsNullOrEmpty(resource.errorCode)) return;
            string nativeType = V2Fact(resource.ownedFactsJson, "nativeErrorType");
            string nativeStack = V2Fact(resource.ownedFactsJson, "nativeErrorStack");
            V2ReportFailure("Flow", resource.errorCode + "\n" + nativeType + "\n" + nativeStack, null, resource.instanceId, true, code: resource.errorCode);
        }
        private void V2FailResource(FlowResourceCheckpoint resource, Exception error, FlowNativeResourceObservation observed = null, bool synthetic = false)
        {
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var target = candidate.activeChild.resourceReceipts.Single(item => item.resourceId == resource.resourceId);
            if (observed != null && observed.ResourceId == target.resourceId)
            {
                // A failure in owner bookkeeping (for example Borrow/Boundary) cannot erase
                // an already returned native acquisition/session or exact partial targets.
                FlowJsonCodec.ParseObject(observed.FactsJson);
                target.ownedFactsJson = observed.FactsJson; target.terminal = observed.Terminal;
                target.errorCode = string.IsNullOrEmpty(observed.ErrorCode) ? "STEP_RESOURCE_OBSERVATION_UNCONFIRMED" : observed.ErrorCode;
                if (target.kind == "Capture") candidate.activeChild.header.captureSessionId = V2Fact(observed.FactsJson, "sessionId");
            }
            target.state = "Unknown"; target.verified = false;
            if (candidate.activeChild.header.finallyFailureAtUtcMs > 0 || _v2SafetyStop)
            {
                candidate.activeChild.header.unresolvedResources = candidate.activeChild.resourceReceipts.Where(item => !item.verified).Select(item => item.resourceId).ToArray();
                V2ReportFailure("Flow", resource.resourceId + ": " + error.Message, error, resource.instanceId, true, synthetic: synthetic);
            }
            else if (V2Record != null) V2ApplyFailure(candidate, "STEP_RESOURCE_UNCONFIRMED", FlowStepStatus.Failed,
                error, cleanup: V2Record.stage != "Executing", synthetic: synthetic);
            QueueV2Parent(candidate, "ResourceFailure", V2PersistenceDeadline(candidate), evidenceOnly: true);
        }

        private string V2WriteArtifact(string runId, string instanceId, string kind, string fileName, string content, bool json)
        {
            V2RequireWritable(runId, instanceId);
            RequireArtifactFileName(fileName);
            if (string.IsNullOrWhiteSpace(kind) || content == null) throw new ArgumentException("Artifact kind/content required.");
            if (json) FlowJsonCodec.ValidateArtifactJson(content);
            // No proposal is made by this synchronous API: a thrown exception cannot carry
            // pending success. Migrated providers use RequestResource, then ObserveResource.
            throw new InvalidOperationException("FLOW_V2_ARTIFACT_USE_RESOURCE_PROTOCOL");
        }
        private void V2RegisterArtifact(string runId, string instanceId, string kind, string path)
        {
            V2RequireWritable(runId, instanceId);
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Artifact kind/path required.");
            var existing = V2Child.header.registeredArtifacts.SingleOrDefault(item => item.instanceId == instanceId && item.kind == kind && SamePath(item.path, path));
            if (existing == null)
                throw new InvalidOperationException("FLOW_V2_ARTIFACT_REQUIRES_VERIFIED_RESOURCE");
            // Native worker verification already registered this exact accepted artifact.
        }
        private void V2MarkStepStart(FlowStepRun header, string instanceId)
        {
            // A legacy host has no physical bookmarks. Do not take an extra sequence observation
            // merely because the current executor knows how to mark a new-format Step.
            _evidence ??= _host.BorrowCapture(header.captureSessionId);
            if (_evidence is IFlowBookmarkSession bookmarked) bookmarked.Mark(instanceId, false);
        }
        private long V2MarkBoundary(FlowStepRun header, string instanceId, bool endExclusive)
        {
            _evidence ??= _host.BorrowCapture(header.captureSessionId);
            long mark = _evidence is IFlowBookmarkSession bookmarked ? bookmarked.Mark(instanceId, endExclusive) : -1;
            return mark >= 0 ? mark : _evidence.Boundary();
        }
        private void V2CloseLogInterval(FlowSuiteCheckpointV2 parent, int index)
        {
            var header = parent.activeChild.header;
            if (string.IsNullOrEmpty(header.captureSessionId)) return;
            long boundary;
            if (header.captureStopVerified)
            {
                // Finalization can fail after Capture verification. The accepted end is still
                // authoritative; querying the stopped session would fail the safety report too.
                boundary = header.captureEndSequence;
                if (boundary < header.intervalStartSequence)
                    throw new InvalidDataException("FLOW_V2_CAPTURE_RANGE_UNCONFIRMED");
            }
            else
            {
                boundary = V2MarkBoundary(header, header.steps[index].instanceId, true);
            }
            if (boundary > header.intervalStartSequence)
                header.intervals.Add(new FlowLogInterval { caseId = header.steps[index].instanceId,
                    phaseId = parent.activeChild.occurrences.Single(item => item.recordIndex == index).phase,
                    fromSequenceInclusive = header.intervalStartSequence, toSequenceExclusive = boundary });
            header.intervalStartSequence = boundary;
        }
    }
}
