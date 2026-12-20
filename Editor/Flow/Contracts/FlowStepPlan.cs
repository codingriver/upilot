using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Version 1 linear Normal/Finally plan, distinct from the version 2 control-flow graph.</summary>
    [Serializable]
    public sealed class FlowStepPlan
    {
        public int version = 1;
        public FlowStepItem[] steps = Array.Empty<FlowStepItem>();
        public FlowLogRule[] logPolicy = Array.Empty<FlowLogRule>();

        public FlowStepPlan Copy() => new()
        { version = version, steps = steps?.Select(value => value?.Copy()).ToArray(), logPolicy = logPolicy?.Select(value => value?.Copy()).ToArray() };
    }

    [Serializable]
    public sealed class FlowStepItem
    {
        public string instanceId;
        public string stepId;
        public string arguments = "";
        public string phase = "Normal";
        public double timeoutSeconds = -1;
        public double pollIntervalSeconds = -1;
        public double cleanupTimeoutSeconds = 10;
        public bool allowSkipped;
        public FlowStepGizmos gizmos;

        public FlowStepItem Copy() => new()
        {
            instanceId = instanceId, stepId = stepId, arguments = arguments, phase = phase,
            timeoutSeconds = timeoutSeconds, pollIntervalSeconds = pollIntervalSeconds,
            cleanupTimeoutSeconds = cleanupTimeoutSeconds, allowSkipped = allowSkipped,
            gizmos = gizmos == null ? null : new FlowStepGizmos { scene = gizmos.scene, game = gizmos.game },
        };
    }

    [Serializable]
    public sealed class FlowStepGizmos
    {
        public bool scene;
        public bool game;
    }

    [Serializable]
    public sealed class FlowLogRule
    {
        public string id;
        public string action = "allow";
        public string[] levels = Array.Empty<string>();
        public string messageContains;
        public string messageRegex;
        public string stackContains;
        public string stackRegex;
        public string[] phaseIds = Array.Empty<string>();
        public string[] caseIds = Array.Empty<string>();
        public int maximumCount = -1;

        public FlowLogRule Copy() => new()
        {
            id = id, action = action, levels = levels == null ? null : (string[])levels.Clone(),
            messageContains = messageContains, messageRegex = messageRegex, stackContains = stackContains, stackRegex = stackRegex,
            phaseIds = phaseIds == null ? null : (string[])phaseIds.Clone(),
            caseIds = caseIds == null ? null : (string[])caseIds.Clone(), maximumCount = maximumCount,
        };
    }

    [Serializable]
    public sealed class FlowStepValidation
    {
        public static FlowStepValidation Invalid(string code, string message) => new FlowStepValidation {
            ok = false, diagnostics = new List<FlowDiagnostic> { new FlowDiagnostic { code = code, message = message } } };

        public bool ok = true;
        public List<FlowDiagnostic> diagnostics = new();
        public double budgetSeconds;
        public FlowStepBudgetPreview budgetPreview;
    }

    [Serializable]
    public sealed class FlowStepBudgetPreview
    {
        public bool complete = true;
        public double evidenceSeconds = 60;
        public List<FlowStepBudgetPreviewItem> steps = new();
    }

    [Serializable]
    public sealed class FlowStepBudgetPreviewItem
    {
        public int index;
        public string instanceId, stepId, phase;
        public double executionSeconds, cleanupSeconds, pollIntervalSeconds;
        public string executionSource, cleanupSource, pollSource;
    }

    /// <summary>Source provenance is validation-only and never serialized into the executable plan or its hash.</summary>
    public sealed class FlowTimingInput
    {
        public bool cleanupSpecified;
        public bool fieldTypesValid = true;
    }

    public sealed class FlowStepValidationRequest
    {
        public FlowStepPlan plan;
        public IReadOnlyDictionary<int, FlowTimingInput> timingInputs;
        // Optional pre-normalization observation; when absent, use the original plan's arguments directly.
        public bool[] originalArgumentsWereNull;
    }

    public interface IFlowFinallyTimeoutDefaults
    {
        long FinallyTimeoutMs { get; }
    }

    public interface IFlowPlanValidationHost
    {
        // The host invokes createStep inside the same read-only callback scope as Validate, never before that scope.
        IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan snapshot, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep);
        IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules);
        void ReportValidationException(Exception exception, string instanceId, int index);
    }
}
