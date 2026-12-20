using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Freeze the original Flow owner inside its callback; check it on main-thread async continuations.</summary>
    public interface IFlowAsyncOwnerServices
    {
        Action CaptureOriginalOwner(string runId, string instanceId);
    }
}
