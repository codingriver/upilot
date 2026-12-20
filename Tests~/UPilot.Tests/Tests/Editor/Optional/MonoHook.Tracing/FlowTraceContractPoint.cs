using System;
using System.Runtime.CompilerServices;
namespace CodingRiver.UPilot.Tests
{
    [UPilotMonoHookPoint("test.flow.trace.property", "Flow 属性计数契约", "test")]
    [UPilotFlowTraceTarget("get:UPilot.MonoHook.Tracing.Editor.Tests/CodingRiver.UPilot.Tests.FlowTraceContractPoint::Value")]
    public sealed class FlowTraceContractPoint : UPilotMonoHookPointBase
    {
        static int reads;
        public static int Value { [MethodImpl(MethodImplOptions.NoInlining|MethodImplOptions.NoOptimization)] get {reads++; if(reads<0)throw new InvalidOperationException();return 42+reads;} }
        private sealed class FakeHandle : IUPilotMonoHookHandle
        {
            internal bool Fail; internal Action OnRelease; public bool IsInstalled {get;private set;}=true;
            public void Uninstall(){OnRelease();if(!Fail)IsInstalled=false;}
            public void Dispose()=>Uninstall();
        }
        // Drive the same handle ledger with inert handles; no native failure or test switch in production.
        public static int PartialFailure()
        {
            for(int pass=0;pass<2;pass++)
            {
                var handles=new IUPilotMonoHookHandle[3]; string order="";var original=new ApplicationException("fixture install failure");
                var foreign=new FakeHandle {OnRelease=()=>order+="X"};
                try { FlowProbeOwnership.Acquire(()=>{
                    handles[0]=new FakeHandle {OnRelease=()=>order+="A"};handles[1]=new FakeHandle {OnRelease=()=>order+="B", Fail=pass!=0};throw original;
                },()=>{var errors=FlowProbeOwnership.ReleaseReverse(handles,null);if(errors.Count>0)throw new AggregateException(errors);},(a,b)=>new AggregateException(a,b));return -1; }
                catch(Exception e){if(pass==0 && !ReferenceEquals(e,original) || pass==1 && !(e is AggregateException agg && agg.InnerExceptions.Count==2 && ReferenceEquals(agg.InnerExceptions[0],original)))return -2;}
                if(order!="BA" || !foreign.IsInstalled || handles[0].IsInstalled || handles[1].IsInstalled!=(pass!=0))return -3;
            }
            return 2;
        }
        public static int Exercise(){reads=0;return Value+Value;}
        public override UPilotMonoHookSupport CheckSupport(UPilotMonoHookContext context) => UPilotMonoHookSupport.Unsupported("此测试点只允许 Case 级声明式计数。");
        protected override void InstallCore(UPilotMonoHookContext context) => throw new NotSupportedException("仅供 Case 拥有的声明式计数点。");
        protected override void UninstallCore(UPilotMonoHookContext context) { }
    }
}
