namespace CodingRiver.UPilot.Flow
{
    /// <summary>Composition port only; the existing native provider owns capability classification and plan validation.</summary>
    public interface IFlowFixtureCapabilityServices
    {
        /// <summary>Classifies the frozen plan without creating native resources or granting execution admission.</summary>
        string CheckRuntimeSupport(FlowPlan plan);
        /// <summary>Preserves the original main-thread provider definition check; never acquires a host or session.</summary>
        string CheckPlan(FlowPlan plan, string editorIdentity);
        /// <summary>Recognizes only the existing exact capability rejection codes.</summary>
        bool IsRuntimeRejectionCode(string code);
    }
}
