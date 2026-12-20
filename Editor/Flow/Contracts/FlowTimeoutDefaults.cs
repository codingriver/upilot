using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached authoring defaults. Effective durations are frozen by the compiler.</summary>
    public sealed class FlowTimeoutDefaults
    {
        public const int DefaultStepMs = 60000, DefaultCleanupMs = 10000, DefaultModeMs = 180000, DefaultReportMs = 15000;
        private readonly FlowRuntimeTimeouts _runtime;
        public FlowRuntimeTimeouts Runtime => _runtime.Copy();
        private readonly Dictionary<string, int> _stepOverrides;
        public IReadOnlyDictionary<string, int> StepOverrides => new Dictionary<string, int>(_stepOverrides);
        public int StepTimeoutMs { get; }
        public int CleanupTimeoutMs { get; }
        public int CaseTimeoutMs { get; } // zero selects plan-derived Normal budget
        public int FinallyTimeoutMs { get; }
        public int ModeTimeoutMs { get; }
        public int ReportTimeoutMs { get; }
        public int FixtureAcquireMs { get; }
        public int FixtureReleaseMs { get; }
        public FlowTimeoutDefaults(int step = DefaultStepMs, int cleanup = DefaultCleanupMs, int normal = 0,
            int finallyMs = 120000, int mode = DefaultModeMs, int report = DefaultReportMs, int fixtureAcquire = 30000, int fixtureRelease = 30000,
            FlowRuntimeTimeouts runtime = null, IReadOnlyDictionary<string, int> stepOverrides = null)
        {
            if (step <= 0 || cleanup <= 0 || normal < 0 || finallyMs <= 0 || mode <= 0 || report <= 0 || fixtureAcquire <= 0 || fixtureRelease <= 0)
                throw new ArgumentOutOfRangeException(nameof(step), "Flow timeout defaults must be positive; only automatic Case may be zero.");
            _runtime = (runtime ?? new FlowRuntimeTimeouts()).Copy();
            _stepOverrides = (stepOverrides ?? new Dictionary<string, int>()).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (_stepOverrides.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value <= 0)) throw new ArgumentException("Invalid Step timeout override.");
            StepTimeoutMs = step; CleanupTimeoutMs = cleanup; CaseTimeoutMs = normal;
            FinallyTimeoutMs = finallyMs; ModeTimeoutMs = mode; ReportTimeoutMs = report;
            FixtureAcquireMs = fixtureAcquire; FixtureReleaseMs = fixtureRelease;
        }
        public long StepDuration(FlowStepDescriptor descriptor) => IsModeStep(descriptor.stepId) ? ModeTimeoutMs
            : _stepOverrides.TryGetValue(descriptor.stepId, out int special) ? special
            : descriptor.usesProjectTimeout ? StepTimeoutMs : checked((long)Math.Ceiling(descriptor.timeoutSeconds * 1000));
        public static bool IsModeStep(string id) => id == "upilot.enter_play_mode" || id == "upilot.enter_edit_mode";
    }
    public interface IFlowTimeoutDefaults { FlowTimeoutDefaults TimeoutDefaults { get; } }
}
