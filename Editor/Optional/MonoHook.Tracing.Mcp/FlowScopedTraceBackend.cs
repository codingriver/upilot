using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed partial class FlowTracerMethodTimingBackend
    {
        // Persist only the owning session identity. Domain recreation must not turn an unknown release into a free target.
        private static string HoldKey(MethodInfo m) => "UPilot.Flow.Trace.Hold/" + UnityEngine.Hash128.Compute(
            m.DeclaringType.Assembly.GetName().Name + "/" + m.DeclaringType.FullName + "::" + m.Name + "(" +
            string.Join(",",m.GetParameters().Select(p=>p.ParameterType.AssemblyQualifiedName)) + "):" + m.ReturnType.AssemblyQualifiedName);
        private static bool HasTraceHold(MethodInfo m) => !string.IsNullOrEmpty(SessionState.GetString(HoldKey(m), ""));
        private static HashSet<string> _traceProjectAssemblies;
        private static HashSet<string> TraceProjectAssemblies => _traceProjectAssemblies ??= new HashSet<string>(
            CompilationPipeline.GetAssemblies(AssembliesType.Editor).Where(a => a.sourceFiles.Any(IsProjectAssetScript)).Select(a => a.name), StringComparer.Ordinal);
        public TraceTargetCheck CheckTrace(string key)
        {
            var check = FlowTraceTargets.Resolve(key);
            if(check.Code.Length!=0) return check;
            try
            {
                bool trusted=false; System.Reflection.Assembly providerAssembly=null;
                if(check.Resolution=="Point")
                {
                    var types=TypeCache.GetTypesWithAttribute<UPilotMonoHookPointAttribute>().Where(t=>!t.IsAbstract && typeof(IUPilotMonoHookPointProvider).IsAssignableFrom(t))
                        .Where(t=>{var a=t.GetCustomAttribute<UPilotMonoHookPointAttribute>(false);return (string.IsNullOrWhiteSpace(a.Id)?UPilotMonoHookPointIdentity.FromProviderType(t):a.Id)==key;}).Take(2).ToArray();
                    if(types.Length!=1)return FlowTraceTargets.Failure(types.Length==0?"TRACER_POINT_NOT_FOUND":"TRACER_TARGET_AMBIGUOUS",key,types.Length==0?"NotFound":"Ambiguous");
                    check.Resolution="Unique"; var type=types[0]; providerAssembly=type.Assembly;trusted=type.Assembly==typeof(UPilotTraceMethodPointBase).Assembly;
                    if(trusted && typeof(UPilotTraceMethodPointBase).IsAssignableFrom(type))
                        check.Members=((UPilotTraceMethodPointBase)Activator.CreateInstance(type,true)).DescribeRequiredTargets();
                    else if(trusted && typeof(UPilotBuiltInMonoHookPointBase).IsAssignableFrom(type))
                        check.Members=UPilotMonoHookInstallationService.DescribeScopedTargets(key);
                    else {
                        var keys=type.GetCustomAttributes<UPilotFlowTraceTargetAttribute>(false).Select(a=>a.Key).ToArray();
                        if(keys.Length==0)throw new NotSupportedException("点位未声明可独立持有的精确绑定；不能接管全局追踪器。");
                        var members=new List<MethodInfo>();foreach(var k in keys){var r=FlowTraceTargets.Resolve(k);if(r.Members.Length!=1)return r.Code.Length!=0?r:FlowTraceTargets.Failure("TRACER_POINT_BINDING_INVALID",k);members.Add(r.Members[0]);}check.Members=members.ToArray();trusted=false;
                    }
                }
                if(Application.platform!=RuntimePlatform.WindowsEditor || IntPtr.Size!=8 || Type.GetType("Mono.Runtime")==null)throw new NotSupportedException("仅支持 Windows x64 Mono Editor。");
                if(check.Members.Length==0 || check.Members.Length>64 || check.Members.Any(m=>m==null) || check.Members.Distinct().Count()!=check.Members.Length)throw new NotSupportedException("点位绑定为空、不完整、重复或超过 64 项。");
                var assemblies=trusted?null:TraceProjectAssemblies;
                foreach(var m in check.Members){
                    if(!trusted && m.DeclaringType.Assembly!=providerAssembly && !assemblies.Contains(m.DeclaringType.Assembly.GetName().Name))throw new NotSupportedException("仅允许直接选择当前项目 Assets 脚本；引擎入口需使用内置受审计点位。");
                    if(HasTraceHold(m) || UPilotMonoHookFactory.HasReservation(m)){check.Code="TRACER_TARGET_BUSY";check.Reason="该物理方法已被占用："+m;check.Support="RuntimeCheckRequired";return check;}
                    if(!UPilotTraceMethodPointBase.Validate(m,out string reason))throw new NotSupportedException(m+": "+reason);
                    CheckProxySignature(m,key);
                }
                check.Support="Eligible";return check;
            }
            catch(Exception e){check.Support="Unsupported";check.Code="TRACER_TARGET_UNSUPPORTED";check.Reason=e.GetBaseException().Message;return check;}
        }
        public IFlowMethodTimingBinding PrepareTrace(string target)
        {
            if(EditorApplication.isPlayingOrWillChangePlaymode)throw new FlowStepException("TRACER_MODE","需要稳定 EditMode。");
            var r=CheckTrace(target);if(!r.Eligible)throw new FlowStepException(r.Code,r.Reason);
            var spec=new FlowMethodTimingSpec { CountOnly=true, WindowHandle="", RootIndex=-1,MaxSamples=1,
                Methods=r.Members.Select(m=>new FlowMethodTimingSpec.Method {Id=m.DeclaringType.FullName+"::"+m.Name}).ToArray()};
            return new Binding(spec,r.Members,null);
        }
    }
}
