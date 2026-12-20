using System;
using System.Collections.Generic;
namespace CodingRiver.UPilot
{
    internal static class FlowProbeOwnership
    {
        internal static void Acquire(Action acquire, Action rollback, Func<Exception,Exception,Exception> aggregate)
        {
            try { acquire(); }
            catch(Exception original) { try { rollback(); } catch(Exception cleanup) { throw aggregate(original,cleanup); } throw; }
        }
        internal static List<Exception> ReleaseReverse(IReadOnlyList<IUPilotMonoHookHandle> handles, Action<int> after)
        {
            var failures=new List<Exception>();
            for(int i=handles.Count-1;i>=0;i--)
            {
                try
                {
                    var handle=handles[i];
                    if(handle!=null){handle.Uninstall(); if(handle.IsInstalled)throw new InvalidOperationException("原追踪句柄仍在安装状态："+i);}
                    after?.Invoke(i);
                }
                catch(Exception error){failures.Add(error);}
            }
            return failures;
        }
    }
}
