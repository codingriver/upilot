using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Execution-local storage boundary. It does not change the service lifetime.</summary>
    public interface IFlowStorageGenerationHost
    {
        string FlowStorageGeneration { get; }
    }

    /// <summary>Memory-only occupation, including failed recovery and unresolved terminal owners.</summary>
    public interface IFlowResettableExecutor
    {
        bool HasResettableWork { get; }
    }

    /// <summary>Committed Flow-only reset boundary, projected through authoritative Editor snapshots.</summary>
    [Serializable]
    public sealed class FlowResetSnapshot
    {
        public string serviceLifecycleId = "", generation = "0";
    }

    /// <summary>Read-only optional module projection; never initializes or advances an executor.</summary>
    public interface IFlowResetStateSource
    {
        FlowResetSnapshot ObserveFlowReset();
    }
}
