using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowPhaseProtocolDeclarationTests
    {
        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> f) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception e, string n, int i) => Assert.Fail(e.ToString());
        }
        private sealed class LegacyRegistry : IFlowStepRegistry
        {
            private readonly IFlowStepRegistry _inner;
            internal LegacyRegistry(IFlowStepRegistry inner) => _inner = inner;
            public IReadOnlyList<FlowDiagnostic> Diagnostics => _inner.Diagnostics;
            public FlowStepDescriptor[] Catalog() => _inner.Catalog();
            public bool TryGet(string id, out FlowStepDescriptor descriptor) => _inner.TryGet(id, out descriptor);
            public IFlowStep Create(string id) => _inner.Create(id);
            public FlowStepValidation ValidatePlan(FlowStepValidationRequest r, IFlowPlanValidationHost h) => _inner.ValidatePlan(r, h);
        }
        private static FlowStepRegistrationCandidate Candidate(int protocol, Action construct, Func<FlowStepMetadata> metadata = null, string id = "step") => new(id, new FlowStepDescriptor {
            stepId = id, typeIdentity = "Project." + id + ", Project", implementationRevision = "11111111-2222-3333-4444-555555555555",
            timeoutSeconds = 1, pollIntervalSeconds = 0.01,
        }, true, () => { construct(); return null; }, metadata ?? (() => new FlowStepMetadata()), protocol);
        private static FlowStepRegistry Registry(params FlowStepRegistrationCandidate[] candidates) => new(candidates, e => Assert.Fail(e.ToString()));
        private static FlowCompileResult Compile(IFlowStepRegistry registry, string declaration = "", string casePolicy = "", bool captureFirst = false)
        {
            string normal = "{\"kind\":\"Action\",\"nodeId\":\"action\",\"stepId\":\"step\",\"arguments\":{}" + declaration + "}";
            if (captureFirst)
                normal = "{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[{\"kind\":\"Action\",\"nodeId\":\"capture\",\"stepId\":\"upilot.console_capture_start\",\"arguments\":{}}," + normal + "]}";
            string request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":500000},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":" + normal
                + casePolicy + ",\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";
            return new FlowPlanCompiler(registry, new Host()).Compile(new FlowPlanRequest(request));
        }

















        [Test]
        public void FrozenMetadataReaderUsesCompiledSchemaObjectsAndDetachedCopies()
        {
            var plan = Compile(Registry(Candidate(1, () => Assert.Fail()))).Plan;
            var action = (FlowAction)plan.Cases[0].Normal;
            var metadata = FlowCompiledPlanReader.ReadActionMetadata(action);
            Assert.That(metadata.argumentSchema, Is.EqualTo("{}")); metadata.argumentSchema = "changed";
            Assert.That(FlowCompiledPlanReader.ReadActionMetadata(action).argumentSchema, Is.EqualTo("{}"));
        }
    }
}
