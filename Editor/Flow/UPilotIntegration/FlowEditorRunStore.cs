using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>v1 compatibility surface; the single Store implementation is in Flow.Core.</summary>
    internal sealed class FlowEditorRunStore
    {
        private static IFlowPersistenceServices Services => FlowServiceBinding.PersistenceServices;
        private static FlowUnityPersistenceHost Host => FlowUnityPersistenceHost.Instance;
        internal static string EditorIdentity => Host.EditorIdentity;
        internal static void SaveJson(string path, string json) => Services.SaveJson(path, json);
    }
}
