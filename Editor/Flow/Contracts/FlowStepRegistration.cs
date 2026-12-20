using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached registration data. Mutating a returned snapshot never changes a registry.</summary>
    [Serializable]
    public sealed class FlowStepMetadata
    {
        public int version = 1;
        public string argumentEncoding = "json";
        public string argumentSchema = "{}";
        public string[] allowedModes = Array.Empty<string>();
        public string[] requirements = Array.Empty<string>();
        public string[] resourceClaims = Array.Empty<string>();
        public string completionKind = "observedResult";
        public string recoverySupport = "unsupported";
        public string inputSchema = "{}";
        public string outputSchema = "{}";
        // Zero pair denotes historical metadata without configurable field defaults.
        public int defaultStringLength, defaultArrayItems;
        public bool supportsBoundInputs;
        // Provider declaration used by static probe validation; this does not sandbox Step code.
        public bool readOnly;
        public FlowFocusMetadata focus;

        public FlowStepMetadata Copy() => new()
        {
            version = version, argumentEncoding = argumentEncoding, argumentSchema = argumentSchema,
            allowedModes = allowedModes == null ? null : (string[])allowedModes.Clone(),
            requirements = requirements == null ? null : (string[])requirements.Clone(),
            resourceClaims = resourceClaims == null ? null : (string[])resourceClaims.Clone(),
            completionKind = completionKind, recoverySupport = recoverySupport,
            defaultStringLength = defaultStringLength, defaultArrayItems = defaultArrayItems,
            inputSchema = inputSchema, outputSchema = outputSchema, supportsBoundInputs = supportsBoundInputs, readOnly = readOnly, focus = focus?.Copy(),
        };
    }

    [Serializable]
    public sealed class FlowStepDescriptor
    {
        public bool supportsPrepare;
        public bool hasMetadata;
        public FlowStepMetadata metadata;
        public string stepId;
        public string subtitle;
        public string description;
        public string argumentsExample;
        public string typeIdentity;
        // Original implementation module MVID, separate from legacy serialized catalog identity.
        public string implementationRevision;
        public double timeoutSeconds;
        public bool usesProjectTimeout;
        public double pollIntervalSeconds;

        public FlowStepDescriptor Copy() => new()
        {
            supportsPrepare = supportsPrepare, hasMetadata = hasMetadata, metadata = hasMetadata ? metadata?.Copy() : null,
            stepId = stepId, subtitle = subtitle, description = description, argumentsExample = argumentsExample,
            typeIdentity = typeIdentity, implementationRevision = implementationRevision,
            usesProjectTimeout = usesProjectTimeout, timeoutSeconds = timeoutSeconds, pollIntervalSeconds = pollIntervalSeconds,
        };
    }

    [Serializable]
    public sealed class FlowDiagnostic
    {
        public string code;
        public string severity = "error";
        public string message;
        public string subjectId;
        public string argumentPath;
        public string stage;
        public int index = -1;

        public FlowDiagnostic Copy() => new()
        { code = code, severity = severity, message = message, subjectId = subjectId, index = index,
            argumentPath = argumentPath, stage = stage };
    }

    /// <summary>
    /// Discovery supplies facts and lazy factories; only the registry decides admission/order.
    /// ReadMetadata must validate its provider's schema contract and have no execution effects.
    /// Neither callback is invoked for an invalid/duplicate candidate. CreateStep is never invoked during registration.
    /// </summary>
    public sealed class FlowStepRegistrationCandidate
    {
        public string SortKey { get; }
        public FlowStepDescriptor Descriptor { get; }
        public bool ContractValid { get; }
        public Func<IFlowStep> CreateStep { get; }
        public Func<FlowStepMetadata> ReadMetadata { get; }
        // Discovery declaration only. Reading it never constructs a business Step.
        public int PhaseProtocolVersion { get; }

        public FlowStepRegistrationCandidate(string sortKey, FlowStepDescriptor descriptor, bool contractValid,
            Func<IFlowStep> createStep, Func<FlowStepMetadata> readMetadata = null)
            : this(sortKey, descriptor, contractValid, createStep, readMetadata, 0) { }
        public FlowStepRegistrationCandidate(string sortKey, FlowStepDescriptor descriptor, bool contractValid,
            Func<IFlowStep> createStep, Func<FlowStepMetadata> readMetadata, int phaseProtocolVersion)
        {
            SortKey = sortKey;
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            ContractValid = contractValid;
            CreateStep = createStep;
            ReadMetadata = readMetadata;
            PhaseProtocolVersion = phaseProtocolVersion;
        }
    }

    /// <summary>Optional capability on the same registry entries, separate from legacy metadata bytes.</summary>
    public interface IFlowStepPhaseRegistry
    {
        bool TryGetPhaseProtocolVersion(string stepId, out int phaseProtocolVersion);
    }

    public interface IFlowStepRegistry
    {
        IReadOnlyList<FlowDiagnostic> Diagnostics { get; }
        FlowStepDescriptor[] Catalog();
        bool TryGet(string id, out FlowStepDescriptor descriptor);
        IFlowStep Create(string id);
        FlowStepValidation ValidatePlan(FlowStepValidationRequest request, IFlowPlanValidationHost host);
    }
}
