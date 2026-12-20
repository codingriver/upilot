using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowStepTestDefinitionDocument
    {
        public int version = 1;
        public FlowCatalogDescriptor catalog = new();
        public FlowStepCaseBinding[] caseBindings = Array.Empty<FlowStepCaseBinding>();
        public FlowStepPlanTemplate[] planTemplates = Array.Empty<FlowStepPlanTemplate>();
        public FlowStepPlanFragment[] fragments = Array.Empty<FlowStepPlanFragment>();
    }

    [Serializable]
    public sealed class FlowStepParameterDefinition
    {
        public string name;
        public string type = "string";
        public bool required = true;
        // Empty means no default; JSON null is an explicit null value.
        public string defaultJson = "";
    }

    [Serializable]
    public sealed class FlowStepDataRow
    {
        public string rowId;
        public string valuesJson = "{}";
    }

    [Serializable]
    public sealed class FlowStepCaseBinding
    {
        public string caseId;
        public string planTemplateId = "";
        public FlowStepParameterDefinition[] parameters = Array.Empty<FlowStepParameterDefinition>();
        public FlowStepDataRow[] dataRows = Array.Empty<FlowStepDataRow>();
        public FlowStepTemplateItem[] items = Array.Empty<FlowStepTemplateItem>();
        public FlowLogRule[] logPolicy = Array.Empty<FlowLogRule>();
        public string[] expectedErrorCodes = Array.Empty<string>();
    }

    [Serializable]
    public sealed class FlowStepPlanTemplate
    {
        public string templateId;
        public FlowStepTemplateItem[] items = Array.Empty<FlowStepTemplateItem>();
    }

    [Serializable]
    public sealed class FlowStepPlanFragment
    {
        public string id;
        public FlowStepTemplateItem[] items = Array.Empty<FlowStepTemplateItem>();
    }

    [Serializable]
    public sealed class FlowStepTemplateItem
    {
        public string instanceId;
        public string stepId = "";
        public string arguments = "";
        public string argumentsJsonTemplate = "";
        public string inputsJson = "{}";
        public string fragmentId = "";
        public string phase = "Normal";
        public double timeoutSeconds = -1;
        public double pollIntervalSeconds = -1;
        public double cleanupTimeoutSeconds = 10;
        public bool allowSkipped;
        public FlowStepGizmos gizmos;
    }

    [Serializable]
    public sealed class FlowStepSuiteRequest
    {
        public int version = 1;
        public FlowStepTestDefinitionDocument document;
        public FlowSelectionRequest selection;
        public string[] rowIds;
        public string parametersJson = "{}";
        public bool continueOnCaseFailure = true;
        public double timeoutSeconds = -1;
    }

    [Serializable]
    public sealed class FlowStepSuiteCompilation
    {
        public bool ok;
        public List<FlowDiagnostic> diagnostics = new();
        public double budgetSeconds;
        public FlowStepSuitePlan plan;
        public FlowStepSuiteAcceptanceSnapshot acceptanceSnapshot;
    }

    [Serializable]
    public sealed class FlowStepSuitePlan
    {
        public int version = 1;
        public string suiteId = "";
        public string displayName = "";
        public string definitionHash;
        public bool continueOnCaseFailure;
        public double timeoutSeconds;
        public FlowStepSuiteCasePlan[] cases = Array.Empty<FlowStepSuiteCasePlan>();
    }

    [Serializable]
    public sealed class FlowStepSuiteCasePlan
    {
        public string caseId, displayName, rowId, caseInstanceId, templateId;
        public string parametersJson, templateHash, planHash;
        public string[] stepTypeIdentities = Array.Empty<string>();
        public string[] expectedErrorCodes = Array.Empty<string>();
        public double budgetSeconds;
        public FlowStepPlan plan;
        public FlowStepInputBinding[] inputBindings = Array.Empty<FlowStepInputBinding>();
    }

    [Serializable]
    public sealed class FlowStepSuiteAcceptanceSnapshot
    {
        public int version = 1;
        public string requestJson, requestSha256, planHash, snapshotSha256;
        public FlowStepSuiteCaseInputSnapshot[] caseInputs = Array.Empty<FlowStepSuiteCaseInputSnapshot>();
    }

    [Serializable]
    public sealed class FlowStepSuiteCaseInputSnapshot
    {
        public string caseId, rowId, caseInstanceId, parametersJson, inputSha256, planHash, templateId, templateHash;
        public FlowStepSuiteContractSnapshot[] stepContracts = Array.Empty<FlowStepSuiteContractSnapshot>();
    }

    [Serializable]
    public sealed class FlowStepSuiteContractSnapshot
    {
        public string instanceId, stepId, typeIdentity;
        public bool hasMetadata;
        public string metadataJson = "", metadataSha256 = "";
    }

    [Serializable]
    public sealed class FlowStepInputBinding
    {
        public string consumerInstanceId;
        public string inputName;
        public string producerInstanceId;
        public string outputKey;
    }

    public static class FlowStepSuiteLimits
    {
        public const int MaximumCases = 512;
        public const int MaximumSteps = 4096;
        public const int BudgetPolicyVersion = 1;
        public const double CaseDispatchAllowanceSeconds = 60;
        public const double SuiteReportBudgetSeconds = 60;
        public const int MaximumFragmentDepth = 16;
    }

    public interface IFlowSuiteCompilerHost
    {
        FlowStepValidation ValidatePlan(FlowStepPlan plan);
        string HashTemplate(FlowStepTemplateItem[] items);
        string HashRequest(FlowStepSuiteRequest request);
        string HashPlan(FlowStepPlan plan, int gizmosPolicyVersion);
        int SerializedPlanLength(FlowStepSuitePlan plan);
        FlowStepSuiteAcceptanceSnapshot CreateAcceptance(FlowStepSuiteRequest request, FlowStepSuitePlan plan);
        void ReportCompilationException(Exception exception, string phase);
    }
}
