using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowPlanCompiler
    {
        private sealed partial class Compilation
        {
            private FlowFixtureGroup[] CompileFixtureGroups(XElement value, IReadOnlyList<FlowCaseSelection> selection)
            {
                if (value == null) return System.Array.Empty<FlowFixtureGroup>();
                var groups = new List<FlowFixtureGroup>();
                var groupIds = new HashSet<string>(StringComparer.Ordinal);
                var positions = selection.Select((row, index) => (row.SelectionId, index))
                    .ToDictionary(item => item.SelectionId, item => item.index, StringComparer.Ordinal);
                var claimed = new HashSet<string>(StringComparer.Ordinal);
                int previousEnd = 0, groupIndex = 0;
                foreach (var raw in Items(value, "fixtureGroups", 0, selection.Count))
                {
                    string path = "fixtureGroups[" + groupIndex++ + "]";
                    Fields(raw, path, "contractVersion", "groupId", "selectionIds", "host", "uiSession", "sharedStateSchema", "sharedStateDefaults", "budget", "lifecyclePolicy");
                    int contract = (int)Integer(Property(raw, "contractVersion"), path + ".contractVersion", FlowFixtureGroup.ContractVersion, FlowFixtureGroup.RuntimeContractVersion);
                    Require(groups.Count == 0 || groups[0].DefinitionContractVersion == contract,
                        "FLOW_FIXTURE_CONTRACT_MIXED", path, "A Suite freezes one fixture contract version.");
                    string id = Text(Property(raw, "groupId"), path + ".groupId");
                    Require(groupIds.Add(id), "FLOW_FIXTURE_GROUP_DUPLICATE", path + ".groupId", "Fixture group IDs must be unique.");
                    string[] ids = Items(Property(raw, "selectionIds"), path + ".selectionIds", 1, selection.Count)
                        .Select(item => Text(item, path + ".selectionIds")).ToArray();
                    int first = -1;
                    for (int i = 0; i < ids.Length; i++)
                    {
                        Require(positions.TryGetValue(ids[i], out int position), "FLOW_FIXTURE_SELECTION_UNKNOWN", path + ".selectionIds", "Fixture references an unknown selection ID.");
                        Require(claimed.Add(ids[i]), "FLOW_FIXTURE_SELECTION_OVERLAP", path + ".selectionIds", "Selections cannot be duplicated or shared by fixture groups.");
                        if (i == 0) first = position;
                        Require(position == first + i, "FLOW_FIXTURE_SELECTION_ORDER", path + ".selectionIds", "A fixture group must retain a contiguous ordered selection interval.");
                    }
                    int end = checked(first + ids.Length);
                    Require(first >= previousEnd, "FLOW_FIXTURE_GROUP_ORDER", path, "Fixture groups must follow the accepted selection order.");
                    previousEnd = end;
                    var host = Property(raw, "host");
                    Fields(host, path + ".host", "kind", "typeName", "acquisitionPolicy", "closePolicy", "windowHandle");
                    Require(Text(Property(host, "kind"), path + ".host.kind") == "EditorWindow", "FLOW_FIXTURE_HOST_KIND", path + ".host.kind", "Only the declared EditorWindow host contract is supported.");
                    string typeName = Text(Property(host, "typeName"), path + ".host.typeName");
                    string acquisition = Text(Property(host, "acquisitionPolicy"), path + ".host.acquisitionPolicy");
                    string close = Text(Property(host, "closePolicy"), path + ".host.closePolicy");
                    Require(acquisition == "BorrowExact" || acquisition == "CreateOwned" || acquisition == "ReopenFrozenMatches",
                        "FLOW_FIXTURE_ACQUISITION_POLICY", path + ".host.acquisitionPolicy", "Unknown fixture acquisition policy.");
                    string handle = null;
                    if (acquisition == "BorrowExact")
                    {
                        handle = Text(Property(host, "windowHandle"), path + ".host.windowHandle");
                        var parts = handle.Split(':');
                        Require(parts.Length == 3 && parts[0] == "window" && Guid.TryParseExact(parts[1], "N", out var epoch)
                            && epoch.ToString("N") == parts[1] && ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong wireId)
                            && wireId != 0 && wireId.ToString(CultureInfo.InvariantCulture) == parts[2],
                            "FLOW_FIXTURE_WINDOW_HANDLE", path + ".host.windowHandle", "BorrowExact requires a domain-qualified existing window handle; current native identity remains unverified.");
                        Require(close == "LeaveOpen" || close == "Detach", "FLOW_FIXTURE_CLOSE_POLICY", path + ".host.closePolicy", "A borrowed window cannot acquire close ownership.");
                    }
                    else
                    {
                        Require(Property(host, "windowHandle") == null, "FLOW_FIXTURE_WINDOW_HANDLE", path + ".host.windowHandle", "An acquisition cannot declare a fabricated existing-window identity.");
                        Require(close == "LeaveOpen" || close == "CloseOwned", "FLOW_FIXTURE_CLOSE_POLICY", path + ".host.closePolicy", "Owned-window close policy must be explicit.");
                    }
                    var session = Property(raw, "uiSession"); Fields(session, path + ".uiSession", "providerId");
                    string provider = Text(Property(session, "providerId"), path + ".uiSession.providerId");
                    var schema = Property(raw, "sharedStateSchema");
                    Require(Type(schema) == "object" && Property(schema, "type")?.Value == "object", "FLOW_FIXTURE_SHARED_STATE_SCHEMA", path + ".sharedStateSchema", "Fixture shared data requires an object schema.");
                    string schemaJson = Json(schema); CheckSharedStateInput(schemaJson); FlowJsonSchema.Parse(schemaJson);
                    var defaults = Property(raw, "sharedStateDefaults");
                    Require(Type(defaults) == "object", "FLOW_FIXTURE_SHARED_STATE_DEFAULTS", path + ".sharedStateDefaults", "Fixture shared defaults must be an explicit complete object.");
                    string defaultsJson = Json(defaults); CheckSharedStateInput(defaultsJson);
                    FlowJsonSchema.Validate(defaults, schema);
                    var budget = Property(raw, "budget");
                    if (budget != null || _snapshot) Fields(budget, path + ".budget", "acquireMs", "releaseMs");
                    long acquire = !_snapshot && Property(budget, "acquireMs") == null ? _timeouts.FixtureAcquireMs
                        : Integer(Property(budget, "acquireMs"), path + ".budget.acquireMs", 1, long.MaxValue);
                    long release = !_snapshot && Property(budget, "releaseMs") == null ? _timeouts.FixtureReleaseMs
                        : Integer(Property(budget, "releaseMs"), path + ".budget.releaseMs", 1, long.MaxValue);
                    groups.Add(new FlowFixtureGroup(id, ids, first, end, new FlowFixtureHost(typeName, acquisition, close, handle),
                        provider, schemaJson, defaultsJson, acquire, release, contract,
                        CompileLifecycle(Property(raw, "lifecyclePolicy"), contract, acquisition, close, path + ".lifecyclePolicy")));
                }
                return groups.ToArray();
            }

            private static FlowFixtureLifecyclePolicy CompileLifecycle(XElement value, int contract, string acquisition, string close, string path)
            {
                if (contract == FlowFixtureGroup.ContractVersion)
                { Require(value == null, "FLOW_FIXTURE_LIFECYCLE_CONTRACT", path, "Contract 1 cannot retain runtime operations."); return null; }
                Fields(value, path, "version", "providerId", "acquire", "release");
                Integer(Property(value, "version"), path + ".version", 1, 1);
                string provider = Text(Property(value, "providerId"), path + ".providerId");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                FlowFixtureOperationTemplate[] ReadOperations(string name)
                {
                    return Items(Property(value, name), path + "." + name, name == "acquire" ? 1 : 0, 256).Select(raw => {
                        Fields(raw, path, "key", "resource", "operation", "arguments");
                        string key = Text(Property(raw, "key"), path + ".key");
                        Require(key.Length <= 128 && keys.Add(key), "FLOW_FIXTURE_OPERATION_KEY", path, "Operation keys are bounded and unique across both ordered lists.");
                        string resourceText = Text(Property(raw, "resource"), path + ".resource");
                        string operationText = Text(Property(raw, "operation"), path + ".operation");
                        Require(Enum.TryParse(resourceText, false, out FlowNativeResourceKind resource) && resource.ToString() == resourceText
                            && Enum.TryParse(operationText, false, out FlowNativeResourceOperation operation) && operation.ToString() == operationText
                            && FlowFixtureOperations.Allowed(resource, operation, name),
                            "FLOW_FIXTURE_OPERATION_UNSUPPORTED", path, "The explicit provider operation must belong to the closed resource/purpose allowlist.");
                        Enum.TryParse(operationText, false, out FlowNativeResourceOperation parsedOperation);
                        var arguments = Property(raw, "arguments");
                        Require(Type(arguments) == "object", "FLOW_FIXTURE_OPERATION_ARGUMENTS", path, "Each single native call freezes its arguments object.");
                        string argumentsJson = Json(arguments); CheckSharedStateInput(argumentsJson);
                        return new FlowFixtureOperationTemplate(key, resource, parsedOperation, argumentsJson);
                    }).ToArray();
                }
                var acquire = ReadOperations("acquire"); var release = ReadOperations("release");
                var closedHandles = new HashSet<string>(StringComparer.Ordinal);
                foreach (var operation in acquire.Where(item => item.Operation == FlowNativeResourceOperation.CloseFrozen))
                {
                    var arguments = Parse(operation.ArgumentsJson); Fields(arguments, path + ".CloseFrozen.arguments", "windowHandle");
                    string handle = Text(Property(arguments, "windowHandle"), path + ".CloseFrozen.windowHandle"); var parts = handle.Split(':');
                    Require(parts.Length == 3 && parts[0] == "window" && Guid.TryParseExact(parts[1], "N", out var epoch)
                        && epoch.ToString("N") == parts[1] && ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong wireId)
                        && wireId != 0 && wireId.ToString(CultureInfo.InvariantCulture) == parts[2] && closedHandles.Add(handle),
                        "FLOW_FIXTURE_CLOSE_FROZEN_HANDLE", path, "Each CloseFrozen authorizes one unique exact domain-qualified window; provider freeze must verify the complete frozen set.");
                }
                Require(FlowFixtureOperations.ValidPolicy(acquire, release, acquisition, close),
                    "FLOW_FIXTURE_LIFECYCLE_POLICY", path, "Native sequence must retain acquisition, binding and close permissions and dependency order.");
                return new FlowFixtureLifecyclePolicy(1, provider, acquire, release);
            }

            private static XElement FixtureOperationJson(FlowFixtureOperationTemplate operation) =>
                Object(("key", String(operation.Key)), ("resource", String(operation.Resource.ToString())),
                    ("operation", String(operation.Operation.ToString())), ("arguments", Parse(operation.ArgumentsJson)));

            private static XElement FixtureGroupJson(FlowFixtureGroup group)
            {
                var host = Object(("kind", String("EditorWindow")), ("typeName", String(group.Host.TypeName)),
                    ("acquisitionPolicy", String(group.Host.AcquisitionPolicy)), ("closePolicy", String(group.Host.ClosePolicy)));
                if (group.Host.WindowHandle != null) FlowJsonCodec.SetProperty(host, "windowHandle", String(group.Host.WindowHandle));
                var result = Object(("contractVersion", Number(group.DefinitionContractVersion)), ("groupId", String(group.GroupId)),
                    ("selectionIds", Array(group.SelectionIds.Select(String))),
                    ("selectionStartOrdinal", Number(group.SelectionStartOrdinal)), ("selectionEndOrdinalExclusive", Number(group.SelectionEndOrdinalExclusive)),
                    ("host", host), ("uiSession", Object(("providerId", String(group.UiSessionProviderId)))),
                    ("sharedStateSchema", Parse(group.SharedStateSchemaJson)), ("sharedStateDefaults", Parse(group.SharedStateDefaultsJson)),
                    ("budget", Object(("acquireMs", Number(group.AcquireMs)), ("releaseMs", Number(group.ReleaseMs)))));
                if (group.LifecyclePolicy != null)
                    FlowJsonCodec.SetProperty(result, "lifecyclePolicy", Object(("version", Number(group.LifecyclePolicy.Version)),
                        ("providerId", String(group.LifecyclePolicy.ProviderId)),
                        ("acquire", Array(group.LifecyclePolicy.Acquire.Select(FixtureOperationJson))),
                        ("release", Array(group.LifecyclePolicy.Release.Select(FixtureOperationJson)))));
                return result;
            }
        }
    }
}
