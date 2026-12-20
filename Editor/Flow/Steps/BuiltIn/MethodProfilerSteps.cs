using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public abstract class MethodProfilerStepBase : FlowObjectStepBase
    {
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string[] Requirements => new[] { "authoritativeEditor", "writeAccess" };

        protected static FlowJsonValue VerifiedFactsOrPending(FlowNativeResourceObservation observation, string expectedFact)
        {
            if (!string.IsNullOrEmpty(observation.ErrorCode))
                throw new FlowStepException(observation.ErrorCode, observation.NativeError?.Message ?? "追踪资源操作失败；详见原资源诊断。", observation.NativeError);
            if (!observation.Terminal) return null;
            var facts = FlowAuthoringServices.ParseValue(observation.FactsJson);
            if (!observation.Verified || expectedFact != null && facts.Property(expectedFact)?.Boolean() != true)
                throw new FlowStepException("FLOW_METHOD_TIMING_UNVERIFIED", "方法耗时监控资源未核验。");
            return facts;
        }
    }

    [FlowStep("upilot.method_profiler_install", Subtitle = "安装方法耗时监控", Description = "为本 Case 临时监控指定托管方法的调用耗时，不保存全局追踪器配置。")]
    public sealed class MethodProfilerInstallStep : MethodProfilerStepBase
    {
        private string _sessionId;
        protected override FlowArgumentSchema Arguments => FlowMethodTimingSpec.Schema();
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("sessionId").Integer("installedMethodCount");

        protected override void ValidateArguments(FlowArgumentReader arguments) =>
            FlowMethodTimingSpec.Read(FlowAuthoringServices.ParseValue(arguments.ToJson()));

        private static string KeyForStartOccurrence(string occurrenceId)
        {
            using var sha = SHA256.Create();
            return "start-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(occurrenceId))).Replace("-", "").ToLowerInvariant();
        }

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _sessionId = ProposeResource(phase.RunId, phase.InstanceId, FlowNativeResourceKind.MethodTiming,
                KeyForStartOccurrence(phase.InstanceId), context.Arguments.ToJson()).ResourceId;
        }

        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var facts = VerifiedFactsOrPending(ObserveResource(phase.RunId, phase.InstanceId, _sessionId), "acquired");
            if (facts == null) return;
            context.PublishOutput("sessionId", _sessionId);
            context.PublishOutput("installedMethodCount", facts.Integer("timingInstalledCount"));
            Succeed();
        }
    }

    [FlowStep("upilot.method_profiler_uninstall", Subtitle = "卸载本次监控并生成报告", Description = "停止采样，只卸载当前 Case 的指定方法监控会话，并提交已核验的 JSON 报告。")]
    public sealed class MethodProfilerUninstallStep : MethodProfilerStepBase
    {
        private string _sessionId, _artifactId, _samplingStatus;
        private long _sampleCount;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("sessionId", minLength: 1, maxLength: 256);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Boolean("released").Integer("sampleCount")
            .String("reportArtifactId").String("samplingStatus");

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _sessionId = context.Arguments.String("sessionId");
            if (string.IsNullOrWhiteSpace(_sessionId))
                throw new FlowStepException("FLOW_METHOD_TIMING_SESSION_REQUIRED", "请绑定安装 Step 的 sessionId。");
            ProposeResourceOperation(phase.RunId, phase.InstanceId, _sessionId, FlowNativeResourceOperation.Release);
        }

        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_artifactId == null)
            {
                var facts = VerifiedFactsOrPending(ObserveResource(phase.RunId, phase.InstanceId, _sessionId), "released");
                if (facts == null) return;
                _sampleCount = facts.Integer("timingSampleCount");
                _samplingStatus = facts.String("timingSamplingStatus");
                string ordinal = phase.InstanceId.Substring(phase.InstanceId.LastIndexOf('/') + 1);
                string path = Path.GetFullPath(Path.Combine(Application.dataPath, "../Logs/UPilot/FlowMethodProfiler",
                    phase.RunId, ordinal, "method-profiler.json"));
                _artifactId = ProposeJsonArtifact(phase.RunId, phase.InstanceId, "method-profiler", "methodProfiler",
                    path, facts.String("timingReportJson")).ResourceId;
                return;
            }
            if (VerifiedFactsOrPending(ObserveResource(phase.RunId, phase.InstanceId, _artifactId), null) == null) return;
            context.PublishOutput("released", true);
            context.PublishOutput("sampleCount", _sampleCount);
            context.PublishOutput("samplingStatus", _samplingStatus);
            context.PublishOutput("reportArtifactId", _artifactId);
            Succeed();
        }
    }
}
