using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Single registration policy and state; no Unity discovery, globals, transport or execution loop.</summary>
    public sealed class FlowStepRegistry : IFlowStepRegistry, IFlowStepPhaseRegistry
    {
        private sealed class Registration
        {
            internal readonly Func<IFlowStep> Factory;
            internal readonly int PhaseProtocolVersion;
            internal Registration(Func<IFlowStep> factory, int phaseProtocolVersion)
            { Factory = factory; PhaseProtocolVersion = phaseProtocolVersion; }
        }
        private readonly Dictionary<string, Registration> _factories = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FlowStepDescriptor> _descriptors = new(StringComparer.Ordinal);
        private readonly List<FlowDiagnostic> _diagnostics = new();

        public FlowStepRegistry(IEnumerable<FlowStepRegistrationCandidate> candidates, Action<Exception> reportException)
        {
            if (candidates == null) throw new ArgumentNullException(nameof(candidates));
            if (reportException == null) throw new ArgumentNullException(nameof(reportException));
            foreach (var candidate in candidates.OrderBy(value => value.SortKey, StringComparer.Ordinal))
            {
                var descriptor = candidate.Descriptor.Copy();
                // A declaration is accepted only after its lazy reader has completed and validated it.
                descriptor.hasMetadata = false;
                descriptor.metadata = null;
                string id = descriptor.stepId;
                if (string.IsNullOrWhiteSpace(id) || id != id.Trim())
                    Add("STEP_ID_INVALID", candidate.SortKey);
                else if (_descriptors.ContainsKey(id))
                {
                    Add("STEP_ID_DUPLICATE", id);
                    _factories.Remove(id);
                }
                else
                {
                    _descriptors.Add(id, descriptor);
                    if (!candidate.ContractValid || candidate.CreateStep == null)
                        Add("STEP_CONTRACT_INVALID", id);
                    else if (candidate.PhaseProtocolVersion < 0 || candidate.PhaseProtocolVersion > 1)
                        Add("STEP_PHASE_PROTOCOL_UNSUPPORTED", id);
                    else if (!Finite(descriptor.timeoutSeconds) || descriptor.timeoutSeconds <= 0
                        || !Finite(descriptor.pollIntervalSeconds) || descriptor.pollIntervalSeconds < 0)
                        Add("STEP_METADATA_INVALID", id);
                    else
                    {
                        try
                        {
                            if (candidate.ReadMetadata == null) throw new FormatException("Step metadata is required.");
                            if (candidate.ReadMetadata != null)
                            {
                                var metadata = candidate.ReadMetadata();
                                if (metadata == null || metadata.version != 1
                                    || metadata.argumentEncoding != "json")
                                    throw new FormatException("Invalid Step metadata contract.");
                                descriptor.metadata = metadata.Copy();
                                if (descriptor.metadata.focus == null || string.IsNullOrWhiteSpace(descriptor.metadata.focus.inputPath))
                                    descriptor.metadata.focus = FlowFocusPolicies.ForBuiltIn(id);
                                descriptor.hasMetadata = true;
                            }
                            _factories.Add(id, new Registration(candidate.CreateStep, candidate.PhaseProtocolVersion));
                        }
                        catch (Exception ex)
                        {
                            Add("STEP_METADATA_INVALID", id);
                            reportException(ex);
                        }
                    }
                }
            }
        }

        public IReadOnlyList<FlowDiagnostic> Diagnostics => Array.AsReadOnly(_diagnostics.Select(value => value.Copy()).ToArray());
        public FlowStepDescriptor[] Catalog() => _descriptors.Values.Select(value => value.Copy()).ToArray();

        public bool TryGet(string id, out FlowStepDescriptor descriptor)
        {
            bool present = _descriptors.TryGetValue(id ?? "", out var stored);
            descriptor = present ? stored.Copy() : null;
            return present && _factories.ContainsKey(id ?? "");
        }

        public bool TryGetPhaseProtocolVersion(string stepId, out int phaseProtocolVersion)
        {
            bool present = _factories.TryGetValue(stepId ?? "", out var registration);
            phaseProtocolVersion = present ? registration.PhaseProtocolVersion : 0;
            return present;
        }
        public IFlowStep Create(string id) => _factories[id].Factory();
        public FlowStepValidation ValidatePlan(FlowStepValidationRequest request, IFlowPlanValidationHost host) =>
            FlowStepPlanValidator.Validate(request, this, host);
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private void Add(string code, string subject) => _diagnostics.Add(new FlowDiagnostic
        { code = code, message = code + ": " + subject, subjectId = subject });
    }
}
