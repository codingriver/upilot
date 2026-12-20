using System;
using System.Security.Cryptography;
using System.Text;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>业务只定义目标描述；会话归属、安装和验证由 Flow 执行器管理。</summary>
    public abstract class FlowTracerInstallStepBase : MethodProfilerStepBase, IFlowTraceInstallStep
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("target",required:true,minLength:1,maxLength:1024);
        protected virtual string BuildTraceSpec(FlowArgumentReader arguments) => arguments.String("target");
        protected sealed override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("sessionId").Integer("installedMethodCount");
        private string _target, _session;
        protected sealed override void ValidateArguments(FlowArgumentReader arguments)
        {
            var r=FlowTraceTargets.ValidateTarget(BuildTraceSpec(arguments));
            if(!r.Eligible)throw new FlowArgumentValidationException(r.Code,"target",r.Reason+ (r.Candidates.Length>0?"；候选："+string.Join("、",r.Candidates):""));
            _target=r.CanonicalKey;
        }
        protected sealed override void Begin(FlowCommittedPhase phase,FlowStepContext context)
        {
            using var sha=SHA256.Create();
            var key="trace-"+BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(phase.InstanceId))).Replace("-","");
            _session=ProposeResource(phase.RunId,phase.InstanceId,FlowNativeResourceKind.MethodTrace,key,FlowJsonValue.EmptyObject.With("target",FlowJsonValue.From(_target)).ToJson()).ResourceId;
        }
        protected sealed override void Observe(FlowCommittedPhase phase,FlowStepContext context)
        {
            var f=VerifiedFactsOrPending(ObserveResource(phase.RunId,phase.InstanceId,_session),"acquired");if(f==null)return;
            context.PublishOutput("sessionId",_session);context.PublishOutput("installedMethodCount",f.Integer("timingInstalledCount"));Succeed();
        }
    }
    [FlowStep("upilot.tracer_install",Subtitle="安装本 Case 追踪点",Description="验证并安装一个精确的只观察目标；失败不发布会话。")]
    public sealed class FlowTracerInstallStep : FlowTracerInstallStepBase { }

    [FlowStep("upilot.tracer_uninstall",Subtitle="卸载本 Case 追踪点",Description="仅释放原会话，返回独立命中次数和覆盖状态。")]
    public sealed class FlowTracerUninstallStep : MethodProfilerStepBase
    {
        private string _session;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("sessionId",minLength:1,maxLength:256);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("hitCount").Boolean("released").String("coverage");
        protected override void Begin(FlowCommittedPhase phase,FlowStepContext context)
        {
            _session=context.Arguments.String("sessionId");if(string.IsNullOrWhiteSpace(_session))throw new FlowStepException("TRACER_SESSION_REQUIRED","请绑定原安装输出。");
            ProposeResourceOperation(phase.RunId,phase.InstanceId,_session,FlowNativeResourceOperation.Release);
        }
        protected override void Observe(FlowCommittedPhase phase,FlowStepContext context)
        {
            var f=VerifiedFactsOrPending(ObserveResource(phase.RunId,phase.InstanceId,_session),"released");if(f==null)return;
            context.PublishOutput("released",true);context.PublishOutput("coverage",f.String("timingSamplingStatus"));context.PublishOutput("hitCount",f.Integer("traceHitCount"));Succeed();
        }
    }
}
