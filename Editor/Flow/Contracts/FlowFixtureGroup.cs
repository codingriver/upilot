using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Frozen declarations only. A handle is author input, never proof of current native ownership.</summary>
    public sealed class FlowFixtureHost
    {
        public string TypeName { get; }
        public string AcquisitionPolicy { get; }
        public string ClosePolicy { get; }
        public string WindowHandle { get; }
        public FlowFixtureHost(string typeName, string acquisitionPolicy, string closePolicy, string windowHandle)
        { TypeName = typeName; AcquisitionPolicy = acquisitionPolicy; ClosePolicy = closePolicy; WindowHandle = windowHandle; }
    }

    /// <summary>One explicit native API call. Provider cannot add implicit setup, fallback or compensation.</summary>
    public sealed class FlowFixtureOperationTemplate
    {
        public string Key { get; }
        public FlowNativeResourceKind Resource { get; }
        public FlowNativeResourceOperation Operation { get; }
        public string ArgumentsJson { get; }
        public FlowFixtureOperationTemplate(string key, FlowNativeResourceKind resource,
            FlowNativeResourceOperation operation, string argumentsJson)
        { Key = key; Resource = resource; Operation = operation; ArgumentsJson = argumentsJson; }
    }

    public sealed class FlowFixtureLifecyclePolicy
    {
        public int Version { get; }
        public string ProviderId { get; }
        public IReadOnlyList<FlowFixtureOperationTemplate> Acquire { get; }
        public IReadOnlyList<FlowFixtureOperationTemplate> Release { get; }
        public FlowFixtureLifecyclePolicy(int version, string providerId,
            IEnumerable<FlowFixtureOperationTemplate> acquire, IEnumerable<FlowFixtureOperationTemplate> release)
        { Version = version; ProviderId = providerId; Acquire = Array.AsReadOnly(acquire.ToArray()); Release = Array.AsReadOnly(release.ToArray()); }
    }

    /// <summary>One contiguous set of selection identities sharing an explicitly declared host/session scope.</summary>
    public sealed class FlowFixtureGroup
    {
        // Protocol 2 definition-only identities remain frozen.
        public const int ContractVersion = 1;
        public const int RuntimeContractVersion = 2;
        public const int RuntimeParentProtocolVersion = 3;
        public const int RuntimeBudgetPolicyVersion = 3;
        public const string RuntimeBudgetPolicy = "suite-fixture-groups/2";
        public const int ParentProtocolVersion = 2;
        public const int BudgetPolicyVersion = 2;
        public const string BudgetPolicy = "suite-fixture-groups/1";
        public int DefinitionContractVersion { get; }
        public FlowFixtureLifecyclePolicy LifecyclePolicy { get; }
        public string GroupId { get; }
        public IReadOnlyList<string> SelectionIds { get; }
        public int SelectionStartOrdinal { get; }
        public int SelectionEndOrdinalExclusive { get; }
        public FlowFixtureHost Host { get; }
        public string UiSessionProviderId { get; }
        public string SharedStateSchemaJson { get; }
        public string SharedStateDefaultsJson { get; }
        public long AcquireMs { get; }
        public long ReleaseMs { get; }
        public FlowFixtureGroup(string groupId, IEnumerable<string> selectionIds, int start, int end,
            FlowFixtureHost host, string uiSessionProviderId, string sharedStateSchemaJson, string sharedStateDefaultsJson,
            long acquireMs, long releaseMs, int contractVersion = ContractVersion, FlowFixtureLifecyclePolicy lifecyclePolicy = null)
        {
            DefinitionContractVersion = contractVersion; LifecyclePolicy = lifecyclePolicy;
            GroupId = groupId; SelectionIds = Array.AsReadOnly(selectionIds.ToArray());
            SelectionStartOrdinal = start; SelectionEndOrdinalExclusive = end; Host = host;
            UiSessionProviderId = uiSessionProviderId; SharedStateSchemaJson = sharedStateSchemaJson;
            SharedStateDefaultsJson = sharedStateDefaultsJson; AcquireMs = acquireMs; ReleaseMs = releaseMs;
        }
    }
}
