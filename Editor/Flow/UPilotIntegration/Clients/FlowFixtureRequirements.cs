using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Frozen declarations only; no native APIs, provider creation, execution loop or lease.</summary>
    internal sealed class FlowFixtureRequirements
    {
        private bool _official, _input, _menus;
        private string _officialSdk;
        private readonly FlowTimeoutDefaults _timeouts;
        private FlowFixtureRequirements(FlowTimeoutDefaults timeouts) { _timeouts = timeouts; }
        private static readonly HashSet<string> Menus = new(StringComparer.Ordinal) {
            "open_context_menu", "select_context_menu_item", "open_popup_menu", "select_popup_menu_item",
            "assert_menu_item", "assert_menu_item_disabled", "menu_item" };
        internal static FlowFixtureRequirements Capture(FlowRunOptions options)
        {
            // Project overrides are captured on the Editor thread, with the same existing profile mapping.
            var effective = UPilotFlowProjectSettingsUtility.ApplyOverrides(options);
            return new FlowFixtureRequirements(UPilotFlowProjectSettings.instance.CaptureTimeoutDefaults()) { _official = effective.RequireOfficialHost || effective.RequireOfficialPointerDriver,
                _input = effective.RequireInputSystemKeyboardDriver };
        }
        internal static FlowFixtureRequirements Native(XElement plan)
        {
            var requirements = new FlowFixtureRequirements(UPilotFlowProjectSettings.instance.CaptureTimeoutDefaults());
            var options = FlowJsonSchema.Property(FlowJsonSchema.Property(plan, "executionPolicy"), "runOptions");
            requirements._official = FlowJsonSchema.Property(options, "RequireOfficialHost")?.Value == "true"
                || FlowJsonSchema.Property(options, "RequireOfficialPointerDriver")?.Value == "true";
            requirements._input = FlowJsonSchema.Property(options, "RequireInputSystemKeyboardDriver")?.Value == "true";
            foreach (var node in NativeActions(plan))
            {
                string stepId = FlowJsonSchema.Property(node, "stepId")?.Value;
                if (stepId == null || !stepId.StartsWith("upilot.flow.ui.", StringComparison.Ordinal)) continue;
                string action = stepId.Substring("upilot.flow.ui.".Length);
                var parameters = FlowJsonSchema.Property(FlowJsonSchema.Property(node, "arguments"), "parameters");
                if (Menus.Contains(action) || action == "click" && !string.IsNullOrWhiteSpace(FlowJsonSchema.Property(parameters, "menu_item")?.Value))
                { requirements._menus = true; requirements._official = true; }
                string driver = FlowJsonSchema.Property(parameters, "driver")?.Value;
                if (driver == "input-system") requirements._input = true;
                requirements.RecordOfficialDriver(driver);
            }
            return requirements;
        }

        private void RecordOfficialDriver(string driver)
        {
            string sdk = FlowOfficialUiToolkit.DriverSdk(driver);
            if (sdk == null) return;
            if (_officialSdk != null && _officialSdk != sdk)
                throw new FormatException("FLOW_UI_REQUESTED_DRIVER_PROVIDER_MISMATCH");
            _official = true;
            _officialSdk = sdk;
        }

        // Only traverse the native control tree; arguments and user data are never plan nodes.
        private static IEnumerable<XElement> NativeActions(XElement plan)
        {
            var pending = new Stack<XElement>();
            foreach (var definition in FlowJsonSchema.Property(plan, "caseDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                foreach (string phase in new[] { "normal", "finally" })
                    if (FlowJsonSchema.Property(definition, phase) is XElement root) pending.Push(root);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                string kind = FlowJsonSchema.Property(node, "kind")?.Value;
                if (kind == "Action") { yield return node; continue; }
                if (kind == "Sequence")
                    foreach (var child in FlowJsonSchema.Property(node, "children")?.Elements() ?? Enumerable.Empty<XElement>()) pending.Push(child);
                foreach (string field in kind == "If" ? new[] { "then", "else" }
                    : kind == "BoundedLoop" ? new[] { "probe", "body" } : Array.Empty<string>())
                    if (FlowJsonSchema.Property(node, field) is XElement child) pending.Push(child);
            }
        }

        internal object BorrowExact(VisualElement root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            var windows = Resources.FindObjectsOfTypeAll<EditorWindow>().Where(window => window != null
                && ReferenceEquals(window.rootVisualElement, root) && root.panel != null
                && ReferenceEquals(window.rootVisualElement.panel, root.panel)).ToArray();
            if (windows.Length != 1) throw new InvalidOperationException("FLOW_ROOT_OVERRIDE_EXACT_ATTACHED_WINDOW_REQUIRED");
            return Binding(new Dictionary<string, object> {
                ["kind"] = "EditorWindow", ["typeName"] = windows[0].GetType().AssemblyQualifiedName,
                ["acquisitionPolicy"] = "BorrowExact", ["closePolicy"] = "Detach",
                ["windowHandle"] = EditorWindowFixtureResources.WindowHandle(windows[0]) });
        }

        internal void Inspect(List<object> sources, CancellationToken token)
        {
            long totalBytes = sources.Cast<Dictionary<string, object>>().Sum(source => (long)Convert.FromBase64String((string)source["rawBase64"]).Length);
            if (totalBytes > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
            foreach (var source in sources.Cast<Dictionary<string, object>>())
            {
                token.ThrowIfCancellationRequested();
                var authored = new FlowYamlImportSource(Convert.FromBase64String((string)source["rawBase64"]), (string)source["sourcePath"]);
                var definition = FlowYamlPlanImporter.InspectSource(authored);
                FlowYamlExternalDataReceipt external = null;
                string csv = definition.Data?.FromCsv, json = definition.Data?.FromJson;
                if (!string.IsNullOrWhiteSpace(csv) || !string.IsNullOrWhiteSpace(json))
                {
                    string relative = !string.IsNullOrWhiteSpace(csv) ? csv : json;
                    string resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(authored.SourcePath)) ?? "", relative));
                    using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (totalBytes + stream.Length > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
                    using var memory = new MemoryStream(); var buffer = new byte[8192]; int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    { token.ThrowIfCancellationRequested(); if (totalBytes + memory.Length + read > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT"); memory.Write(buffer, 0, read); }
                    byte[] bytes = memory.ToArray(); using var algorithm = SHA256.Create();
                    totalBytes += bytes.Length;
                    string hash = string.Concat(algorithm.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
                    external = new FlowYamlExternalDataReceipt(resolved, bytes, hash);
                    source.Add("externalData", new Dictionary<string, object> { ["resolvedPath"] = resolved,
                        ["rawBase64"] = Convert.ToBase64String(bytes), ["expectedSha256"] = hash });
                }
                IEnumerable<StepDefinition> Walk(IEnumerable<StepDefinition> steps)
                {
                    foreach (var step in steps ?? Enumerable.Empty<StepDefinition>())
                    { yield return step; if (step.RepeatWhile != null) foreach (var child in Walk(step.RepeatWhile.Steps)) yield return child; }
                }
                var rows = FlowYamlPlanImporter.InspectRows(authored, external);
                foreach (var step in Walk(definition.Steps).Concat(Walk(definition.Fixture?.Setup)).Concat(Walk(definition.Fixture?.Teardown)))
                {
                    bool clickMenu = step.Action == "click" && step.Parameters.TryGetValue("menu_item", out string menuItem)
                        && (rows.Count > 0 ? rows.Any(row => !string.IsNullOrWhiteSpace(TemplateRenderer.Render(menuItem, row, step.Name)))
                            : !string.IsNullOrWhiteSpace(TemplateRenderer.Render(menuItem, null, step.Name)));
                    if (Menus.Contains(step.Action ?? "") || clickMenu)
                    { _menus = true; _official = true; }
                    if (!step.Parameters.TryGetValue("driver", out string driver)) continue;
                    IEnumerable<string> drivers = rows?.Count > 0 ? rows.Select(row => TemplateRenderer.Render(driver, row, step.Name))
                        : new[] { TemplateRenderer.Render(driver, null, step.Name) };
                    foreach (string requested in drivers)
                    {
                        if (requested == "input-system") _input = true;
                        RecordOfficialDriver(requested);
                    }
                }
            }
        }
        internal object Binding(Dictionary<string, object> host)
        {
            string sdk = _officialSdk ?? FlowOfficialUiToolkit.EditorSdk;
            string provider = _official ? FlowOfficialUiToolkit.Provider(sdk, _input)
                : _input ? "unity.editor.ui-elements+input-system/1" : "unity.editor.ui-elements/1";
            string session = _official ? FlowOfficialUiToolkit.Session(sdk, _input)
                : _input ? "unity.ui-elements+input-system/1" : "unity.ui-elements/1";
            object Effect(string key, string resource, string operation, string field = null, string value = null) => new Dictionary<string, object> {
                ["key"] = key, ["resource"] = resource, ["operation"] = operation,
                ["arguments"] = field == null ? new Dictionary<string, object>() : new Dictionary<string, object> { [field] = value } };
            var acquire = new List<object> { Effect("host", "Host", "Prepare"), Effect("create", "UiSession", "Create") };
            if (_input) { acquire.Add(Effect("input-setup", "UiSession", "InputSetUp"));
                acquire.Add(Effect("keyboard-create", "UiSession", "CreateDevices", "device", "keyboard"));
                acquire.Add(Effect("mouse-create", "UiSession", "CreateDevices", "device", "mouse")); }
            if (_official) acquire.Add(Effect("event-setup", "UiSession", "EventSetUp"));
            acquire.Add(Effect("bind", "UiSession", "Bind"));
            if (_official) acquire.Add(Effect("frame-update", "UiSession", "FrameUpdate"));
            if (_menus) { acquire.Add(Effect("menu-create", "UiSession", "MenuFixtureCreate"));
                foreach (string kind in new[] { "context", "popup" }) acquire.Add(Effect("menu-initialize-" + kind, "UiSession", "MenuInitialize", "kind", kind));
                foreach (string kind in new[] { "context", "popup" }) acquire.Add(Effect("menu-setup-" + kind, "UiSession", "MenuSetUp", "kind", kind)); }
            acquire.Add(Effect("observe", "UiSession", "Observe"));
            var release = new List<object>();
            if (_menus) { foreach (string kind in new[] { "popup", "context" }) release.Add(Effect("menu-teardown-" + kind, "UiSession", "MenuTearDown", "kind", kind));
                foreach (string kind in new[] { "popup", "context" }) release.Add(Effect("menu-shutdown-" + kind, "UiSession", "MenuShutdown", "kind", kind));
                release.Add(Effect("menu-dispose", "UiSession", "MenuFixtureDispose")); }
            release.Add(Effect("detach", "UiSession", "Detach"));
            if (_official) release.Add(Effect("event-teardown", "UiSession", "EventTearDown"));
            if (_input) { release.Add(Effect("mouse-destroy", "UiSession", "DestroyDevices", "device", "mouse"));
                release.Add(Effect("keyboard-destroy", "UiSession", "DestroyDevices", "device", "keyboard"));
                release.Add(Effect("input-teardown", "UiSession", "InputTearDown")); }
            release.Add(Effect("dispose", "UiSession", "Dispose")); release.Add(Effect("host-detach", "Host", "Detach"));
            return new Dictionary<string, object> { ["groupId"] = "borrowed-root", ["host"] = host,
                ["uiSessionProviderId"] = session, ["acquireMs"] = _timeouts.FixtureAcquireMs, ["releaseMs"] = _timeouts.FixtureReleaseMs,
                ["sharedStateSchema"] = new Dictionary<string, object> { ["type"] = "object", ["properties"] = new Dictionary<string, object>(), ["additionalProperties"] = false },
                ["sharedStateDefaults"] = new Dictionary<string, object>(), ["lifecyclePolicy"] = new Dictionary<string, object> {
                    ["version"] = 1, ["providerId"] = provider, ["acquire"] = acquire, ["release"] = release } };
        }
    }
}
