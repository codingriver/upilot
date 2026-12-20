using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using System.Text.RegularExpressions;

namespace CodingRiver.UPilot.Tests.Automation
{
    public class AutomationStepRegistryTests
    {
        public sealed class InvalidStep { }
        public abstract class AbstractStep : FlowStepBase { }
        public sealed class GenericStep<T> : FlowStepBase
        { public override void Execute(string runId, string instanceId, string contextJson, string arguments) { } }
        public sealed class NoConstructorStep : FlowStepBase
        {
            public NoConstructorStep(int value) { }
            public override void Execute(string runId, string instanceId, string contextJson, string arguments) { }
        }
        internal static FlowStepDiscovery Registry(params KeyValuePair<Type, FlowStepAttribute>[] entries) => new(entries);
        internal static KeyValuePair<Type, FlowStepAttribute> Entry<T>(string id) => new(typeof(T), new FlowStepAttribute(id));
        internal static FlowStepPlan Plan(params FlowStepItem[] items) => new() { steps = items };
        internal static FlowStepItem Item(string id, string arguments = "", string phase = "Normal") => new()
        { instanceId = Guid.NewGuid().ToString("N"), stepId = id, arguments = arguments, phase = phase, pollIntervalSeconds = 0 };


















        [FlowStep("upilot.test.suspension_probe", Description = "用于异步挂起测试的只读探针，记录构造、校验和执行次数，执行时直接成功。", Subtitle = "测试异步挂起探针")]
        public sealed class SuspensionProbe : FlowReadOnlyStepBase, IFlowStepMetadataProvider
        {
            public FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}" };
            internal static int Constructed, Validated, Executed;
            public SuspensionProbe() { Constructed++; }
            public override string Validate(string runId, string instanceId, string contextJson, string arguments)
            { Validated++; return "{\"ok\":true}"; }
            public override void Execute(string runId, string instanceId, string contextJson, string arguments) { Executed++; Succeed(); }
        }
        private static string StoredRun()
        {
            string path = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowState + "/" + UPilotOutputPaths.Files.FlowCheckpoint,
                UPilotProjectConfig.ProjectRoot);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        [Test]
        public void AdmissionDistinguishesPendingInitializationFromFailedRecovery()
        {
            var observation = new FlowExecutionService.AdmissionObservation {
                currentMode = "edit",
                context = new EditorContextPayload { connected = true, authoritative = true,
                    compilePhase = "completed", playModeState = "edit" }
            };
            var plan = Plan();
            Assert.That(FlowExecutionService.CheckAdmission(plan, observation).code, Is.EqualTo("STEP_SERVICE_INITIALIZING"));
            observation.executor = new FlowExecutionService.CurrentSnapshot();
            Assert.That(FlowExecutionService.CheckAdmission(plan, observation).code, Is.EqualTo("STEP_SERVICE_INITIALIZING"));
            foreach (string error in new[] { "FLOW_V2_RESTORE_UNVERIFIED",
                "FLOW_STORAGE_RECOVERY_UNVERIFIED: original read failed", "STEP_SERVICE_INITIALIZATION_FAILED: original constructor failed" })
            {
                observation.executor.error = error;
                var result = FlowExecutionService.CheckAdmission(plan, observation);
                Assert.That(result.ok, Is.False);
                Assert.That(result.code, Is.EqualTo(error.Split(':')[0]));
                StringAssert.Contains(error, result.message);
                StringAssert.Contains("explicitly restart UPilot", result.message);
                Assert.That(observation.executor.initialized, Is.False);
                Assert.That(observation.executor.error, Is.EqualTo(error));
            }
            observation.executor = new FlowExecutionService.CurrentSnapshot { initialized = true, busy = true };
            Assert.That(FlowExecutionService.CheckAdmission(plan, observation).code, Is.EqualTo("STEP_EXECUTOR_BUSY"));
            observation.executor.busy = false;
            Assert.That(FlowExecutionService.CheckAdmission(plan, observation).ok, Is.True);
        }

        [TestCase("play")]
        [TestCase("pause")]
        public void AcceptedPlanMayChangeModeButRetainsStartAndOwnerAdmission(string mode)
        {
            const string lifetime = "original-service";
            var plan = new FlowPlan("mode transition", Array.Empty<FlowCase>(), null,
                "{\"editorModes\":[\"EditMode\"],\"requiresReady\":true}", "{}", "{}", 60000, 60000, "{}", "original-plan");
            var observation = new FlowExecutionService.AdmissionObservation {
                currentMode = "edit",
                context = new EditorContextPayload { connected = true, authoritative = true,
                    compilePhase = "completed", playModeState = "edit" },
                executor = new FlowExecutionService.CurrentSnapshot { initialized = true },
                lifecycle = new CodingRiver.UPilot.Lifecycle.LifecycleSnapshot {
                    ServiceLifetime = lifetime, State = CodingRiver.UPilot.Lifecycle.LifecycleState.Ready,
                    Operation = new CodingRiver.UPilot.Lifecycle.LifecycleOperationSnapshot {
                        Outcome = CodingRiver.UPilot.Lifecycle.LifecycleOutcome.Succeeded }
                }
            };
            string Admission(bool owned = true) => FlowExecutionService.CheckAcceptedPlanAdmission(plan, observation, owned, lifetime);
            Assert.That(Admission(), Is.Null, "The declared start mode is still admitted.");
            observation.currentMode = observation.context.playModeState = mode;
            Assert.That(Admission(), Is.EqualTo("STEP_MODE_NOT_SUPPORTED"), "An unaccepted plan cannot start in another mode.");
            var accepted = observation.executor.suite = new FlowStepSuiteRun {
                planHash = plan.PlanHash, serviceLifecycleId = lifetime, status = "Running" };
            observation.executor.busy = true;
            Assert.That(Admission(), Is.Null, "The original accepted plan must persist after an explicit mode Step.");
            Assert.That(Admission(false), Is.EqualTo("STEP_EXECUTOR_BUSY"));
            accepted.planHash = "another-plan";
            Assert.That(Admission(), Is.EqualTo("STEP_MODE_NOT_SUPPORTED"));
            accepted.planHash = plan.PlanHash;
            accepted.terminal = true;
            Assert.That(Admission(), Is.EqualTo("STEP_MODE_NOT_SUPPORTED"), "A successor must satisfy start requirements again.");
            accepted.terminal = false;
            observation.context.isStale = true;
            Assert.That(Admission(), Is.EqualTo("STEP_EDITOR_STATE_UNAVAILABLE"));
            observation.context.isStale = false;
            observation.context.compilePhase = "compiling";
            Assert.That(Admission(), Is.EqualTo("STEP_EDITOR_COMPILING"));
            observation.context.compilePhase = "completed";
            observation.lifecycle.ServiceLifetime = "new-service";
            Assert.That(Admission(), Is.EqualTo("FLOW_SERVICE_LIFETIME_CHANGED"));
        }

        [TestCase("play")]
        [TestCase("pause")]
        public void AcceptedModeActionReadsOptionalSceneFromJsonAndRetainsAdmission(string mode)
        {
            const string lifetime = "original-service";
            var observation = new FlowExecutionService.AdmissionObservation {
                currentMode = mode,
                context = new EditorContextPayload { connected = true, authoritative = true,
                    compilePhase = "completed", playModeState = mode },
                executor = new FlowExecutionService.CurrentSnapshot { initialized = true },
                lifecycle = new CodingRiver.UPilot.Lifecycle.LifecycleSnapshot {
                    ServiceLifetime = lifetime, State = CodingRiver.UPilot.Lifecycle.LifecycleState.Ready,
                    Operation = new CodingRiver.UPilot.Lifecycle.LifecycleOperationSnapshot {
                        Outcome = CodingRiver.UPilot.Lifecycle.LifecycleOutcome.Succeeded }
                }
            };
            var metadata = new FlowStepMetadata { allowedModes = new[] { "edit", "play", "pause" } };
            string Admission(string arguments = "{}", string stepId = "upilot.enter_play_mode", bool restoring = true)
                => FlowExecutionService.CheckAcceptedActionAdmission(
                    new FlowAction("enter", stepId, "type", "revision", arguments, "json", "{}", "{}", 1000, 1000, 10, false),
                    metadata, restoring, observation, lifetime);
            Assert.That(Admission(), Is.Null, "An empty JSON object does not specify a launch scene after reload.");
            Assert.That(Admission("{\"scenePath\":\"\"}"), Is.Null);
            Assert.That(Admission(restoring: false), Is.Null);
            Assert.That(Admission("{\"scenePath\":\"Assets/Scenes/Launch.unity\"}"), Is.EqualTo("STEP_EDIT_MODE_REQUIRED"));
            Assert.That(Admission("{\"scenePath\":\"Assets/Scenes/Launch.unity\"}", "upilot.open_scene"), Is.EqualTo("STEP_EDIT_MODE_REQUIRED"));
            observation.currentMode = observation.context.playModeState = "edit";
            Assert.That(Admission("{\"scenePath\":\"Assets/Scenes/Launch.unity\"}"), Is.Null);
            observation.currentMode = observation.context.playModeState = mode;
            metadata.allowedModes = new[] { "edit" };
            Assert.That(Admission(), Is.EqualTo("STEP_MODE_NOT_SUPPORTED"));
            metadata.allowedModes = new[] { "edit", "play", "pause" };
            observation.context.isStale = true;
            Assert.That(Admission(), Is.EqualTo("STEP_EDITOR_STATE_UNAVAILABLE"));
            observation.context.isStale = false;
            observation.context.compilePhase = "compiling";
            Assert.That(Admission(), Is.EqualTo("STEP_EDITOR_COMPILING"));
            observation.context.compilePhase = "completed";
            observation.lifecycle.ServiceLifetime = "new-service";
            Assert.That(Admission(), Is.EqualTo("FLOW_SERVICE_LIFETIME_CHANGED"));
        }

        private static FlowExecutionService.AdmissionObservation ReadyAdmissionObservation() => new() {
            currentMode = "edit",
            context = new EditorContextPayload {
                connected = true, authoritative = true, compilePhase = "completed", playModeState = "edit",
                source = "admission-test", sessionId = "original-session", snapshotId = "original-snapshot",
                producerEpoch = "original-producer", sequence = 23, compileOperationId = "original-compile",
                writeBatchId = "original-batch", contextUpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 6000,
                lastMainThreadPumpAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 6000
            },
            executor = new FlowExecutionService.CurrentSnapshot { initialized = true }
        };

        [TestCase(UStatus.Unknown, "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase(UStatus.EditModeCompileReloadPending, "STEP_EDITOR_COMPILING")]
        [TestCase(UStatus.PlayModeCompiling, "STEP_EDITOR_COMPILING")]
        [TestCase(UStatus.PlayModePausedCompileDeferred, "STEP_EDITOR_COMPILING")]
        [TestCase(UStatus.CompileDomainReloading, "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase(UStatus.EditModeCompileFailed, "STEP_EDITOR_COMPILE_FAILED")]
        [TestCase(UStatus.EditModeUpdatingAssets, "STEP_EDITOR_UPDATING")]
        [TestCase(UStatus.EnteringPlayMode, "STEP_MODE_TRANSITION_BUSY")]
        [TestCase(UStatus.BuildingPlayer, "STEP_EDITOR_STATE_UNAVAILABLE")]
        public void UnifiedMainStateCannotBeOverriddenByLegacyCompileSuccess(UStatus status, string code)
        {
            var observation = ReadyAdmissionObservation();
            observation.context.uStatusSnapshot = new UStatusSnapshot { status = status };
            var result = FlowExecutionService.CheckAdmission(Plan(), observation);
            Assert.That(result.ok, Is.False);
            Assert.That(result.code, Is.EqualTo(code));
        }

        [TestCase("unknown")]
        [TestCase("queued")]
        [TestCase("verifying")]
        [TestCase("failed")]
        public void NativeIdleAdmissionDoesNotRequireHistoricalCompileReceipt(string phase)
        {
            var observation = ReadyAdmissionObservation();
            observation.context.uStatusSnapshot = new UStatusSnapshot { status = UStatus.EditModeIdle };
            observation.context.compilePhase = phase;
            observation.context.verificationPending = true;
            Assert.That(FlowExecutionService.CheckAdmission(Plan(), observation).ok, Is.True);
        }

        [TestCase("context_missing", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("disconnected", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("not_authoritative", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("context_stale", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("compile_state_unknown", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("mode_mismatch", "STEP_EDITOR_STATE_UNAVAILABLE")]
        [TestCase("compilation_in_progress", "STEP_EDITOR_COMPILING")]
        [TestCase("verification_pending", "STEP_EDITOR_COMPILING")]
        [TestCase("compile_failed", "STEP_EDITOR_COMPILE_FAILED")]
        [TestCase("asset_updating", "STEP_EDITOR_UPDATING")]
        [TestCase("mode_transition", "STEP_MODE_TRANSITION_BUSY")]
        public void EditorAdmissionRejectionRetainsOriginalReasonAndFacts(string reason, string code)
        {
            var observation = ReadyAdmissionObservation();
            switch (reason)
            {
                case "context_missing": observation.context = null; break;
                case "disconnected": observation.context.connected = false; break;
                case "not_authoritative": observation.context.authoritative = false; observation.context.isStale = true; break;
                case "context_stale": observation.context.isStale = true; break;
                case "compile_state_unknown": observation.context.compilePhase = "unknown"; observation.context.compileEvidenceUnavailableReason = "original evidence missing"; break;
                case "mode_mismatch": observation.context.playModeState = "play"; break;
                case "compilation_in_progress": observation.isCompiling = true; break;
                case "verification_pending": observation.context.verificationPending = true; break;
                case "compile_failed": observation.context.compilePhase = "failed"; break;
                case "asset_updating": observation.isUpdating = true; break;
                case "mode_transition": observation.currentMode = "enteringPlay"; break;
            }
            var result = FlowExecutionService.CheckAdmission(Plan(), observation);
            Assert.That(result.ok, Is.False);
            Assert.That(result.code, Is.EqualTo(code));
            Assert.That(result.message, Does.Contain(" editorState="));
            string detail = result.message.Substring(result.message.IndexOf(" editorState=", StringComparison.Ordinal) + " editorState=".Length);
            var facts = FlowStepJsonCodec.ParseObject(detail);
            string Fact(string name) => FlowSchemaApi.Property(facts, name)?.Value;
            Assert.That(Fact("reason"), Is.EqualTo(reason == "verification_pending" ? "compilation_in_progress" : reason));
            Assert.That(Fact("contextPresent"), Is.EqualTo(observation.context != null ? "true" : "false"));
            Assert.That(Fact("currentMode"), Is.EqualTo(observation.currentMode));
            if (observation.context != null)
            {
                Assert.That(Fact("snapshotId"), Is.EqualTo("original-snapshot"));
                Assert.That(Fact("compileOperationId"), Is.EqualTo("original-compile"));
                Assert.That(Fact("writeBatchId"), Is.EqualTo("original-batch"));
                Assert.That(Fact("contextMode"), Is.EqualTo(observation.context.playModeState));
                Assert.That(long.Parse(Fact("contextAgeMs")), Is.GreaterThanOrEqualTo(6000));
                Assert.That(Fact("observedIsCompiling"), Is.EqualTo(observation.isCompiling ? "true" : "false"));
                Assert.That(Fact("verificationPending"), Is.EqualTo(observation.context.verificationPending ? "true" : "false"));
                observation.context.snapshotId = "later-healthy-snapshot";
                Assert.That(result.message, Does.Not.Contain("later-healthy-snapshot"), "Diagnostics must freeze the rejecting observation.");
            }
            else Assert.That(Fact("contextAgeMs"), Is.EqualTo("-1"), "A missing observation has unknown age.");
        }

        [Test]
        public void PublicStartLogsOriginalAdmissionFactsWithoutExecutingOrResampling()
        {
            const string source = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"admission diagnostic\",\"budget\":{\"totalMs\":600000},"
                + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Action\",\"nodeId\":\"probe\",\"stepId\":\"upilot.test.suspension_probe\",\"arguments\":{}},"
                + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
                + "\"selection\":[{\"selectionId\":\"selected\",\"caseId\":\"case\",\"inputs\":{}}]}";
            var validation = JsonUtility.FromJson<FlowExecutionService.FlowValidationResult>(FlowExecutionService.ValidateFlowJson(source));
            Assert.That(validation.ok, Is.True);
            Assert.That(validation.executionSupported, Is.True, validation.executionRejectionCode);
            var field = typeof(FlowExecutionService).GetField("s_readAdmission", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            var originalReader = field.GetValue(null);
            var rejected = ReadyAdmissionObservation(); rejected.context.isStale = true;
            var laterHealthy = ReadyAdmissionObservation(); laterHealthy.context.snapshotId = "later-healthy-snapshot";
            int reads = 0;
            string operationId = "admission-diagnostic-" + Guid.NewGuid().ToString("N");
            string before = StoredRun();
            int executed = SuspensionProbe.Executed;
            try
            {
                field.SetValue(null, new Func<FlowExecutionService.AdmissionObservation>(() => ++reads == 1 ? rejected : laterHealthy));
                LogAssert.Expect(LogType.Error, new Regex("(?s)STEP_EDITOR_STATE_UNAVAILABLE operationId=" + operationId
                    + ".*captured context is stale.*\"reason\":\"context_stale\".*original-snapshot.*original-compile"));
                var reply = FlowStepJsonCodec.ParseObject(FlowExecutionService.StartFlowJson(operationId, source, validation.planHash, validation.hashFormat));
                Assert.That(FlowSchemaApi.Property(reply, "started")?.Value, Is.EqualTo("false"));
                Assert.That(FlowSchemaApi.Property(reply, "code")?.Value, Is.EqualTo("STEP_EDITOR_STATE_UNAVAILABLE"));
                Assert.That(FlowSchemaApi.Property(reply, "currentMode")?.Value, Is.EqualTo("edit"));
                Assert.That(FlowSchemaApi.Property(reply, "message")?.Value, Does.Contain("original-snapshot").And.Not.Contain("later-healthy-snapshot"));
                Assert.That(FlowSchemaApi.Property(reply, "detail")?.Value, Is.EqualTo(FlowSchemaApi.Property(reply, "message")?.Value));
                Assert.That(reads, Is.EqualTo(1), "Logging must retain the rejected observation instead of querying a later state.");
                Assert.That(SuspensionProbe.Executed, Is.EqualTo(executed));
                Assert.That(StoredRun(), Is.EqualTo(before));
            }
            finally { field.SetValue(null, originalReader); }
        }

        [Test]
        public void PublicValidationInvokesValidatorButNeverExecutesOrWritesRun()
        {
            var before = StoredRun();
            var validated = SuspensionProbe.Validated;
            var executed = SuspensionProbe.Executed;
            var json = FlowExecutionService.ValidateFlowJson(
                "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"static validation\",\"budget\":{\"totalMs\":600000},"
                + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Action\",\"nodeId\":\"probe\",\"stepId\":\"upilot.test.suspension_probe\",\"arguments\":{}},"
                + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
                + "\"selection\":[{\"selectionId\":\"selected\",\"caseId\":\"case\",\"inputs\":{}}]}");
            var result = FlowStepJsonCodec.Validation(json);
            Assert.That(result.ok, Is.True);
            // Callback validation codec intentionally reads only ok/diagnostics; inspect the plan facade budget separately.
            Assert.That(FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(json), "planHash")?.Value, Is.Not.Empty);
            Assert.That(SuspensionProbe.Validated, Is.GreaterThan(validated));
            Assert.That(SuspensionProbe.Executed, Is.EqualTo(executed));
            Assert.That(StoredRun(), Is.EqualTo(before));
        }




    }
}
