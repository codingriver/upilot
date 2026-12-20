using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Registers a concrete step. Constructors and Validate must have no side effects.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
    public sealed class FlowStepAttribute : Attribute
    {
        public string Id { get; }
        /// <summary>Optional short display text, independent of the stable Step ID and argument contract.</summary>
        public string Subtitle { get; set; } = "";
        public string Description { get; set; } = "";
        public string ArgumentsExample { get; set; } = "";
        private double _timeoutSeconds = 60;
        public double TimeoutSeconds { get => _timeoutSeconds; set { _timeoutSeconds = value; HasTimeoutOverride = true; } }
        public bool HasTimeoutOverride { get; private set; }
        public double PollIntervalSeconds { get; set; } = 0.1;
        public FlowStepAttribute(string id) { Id = id; }
    }
}
