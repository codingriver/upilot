using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Declares a file-independent Flow case source. The method must be public static,
    /// nongeneric and return a complete FlowPlan v2 JSON string. With CaptureMethod it
    /// takes one string snapshot; otherwise it is parameterless.
    /// Construction must be quick and have no business effects, IO, waits or run submission.
    /// Declaration discovery reads metadata only. Runner scan/refresh invokes once for a syntax-only
    /// presentation; execution preparation constructs afresh and validates before submission.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
    public sealed class FlowPlanSourceAttribute : Attribute
    {
        public string Id { get; }
        public string DisplayName { get; set; } = "";
        /// <summary>Opt in to worker-thread display construction, including all helpers and type initializers.</summary>
        public bool BackgroundSafe { get; set; }
        /// <summary>Optional public static parameterless string method on the same type, called on the main thread.</summary>
        public string CaptureMethod { get; set; } = "";
        public FlowPlanSourceAttribute(string id) { Id = id; }
    }

    [Serializable]
    public sealed class FlowCSharpPlanSource
    {
        public string sourceKey, id, displayName, typeName, methodName, assemblyName, implementationRevision;
        public bool backgroundSafe;
        public string captureMethod;
        public bool valid;
        public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
    }
}
