using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
namespace CodingRiver.UPilot
{
    [Serializable] public sealed class FlowProviderSettingsPreview
    {
        public bool[] requested = new bool[2];
        public string[] symbols = Array.Empty<string>();
        public string projectPath, configPath, buildTarget, diagnostic;
        public FlowProviderFacts[] facts = Array.Empty<FlowProviderFacts>();
    }
    [Serializable] public sealed class FlowProviderFacts
    {
        public string provider, packageVersion, requirement, available, status;
        public bool supported, compiled;
    }
    /// <summary>Explicit project configuration only. Reads never install packages or change defines.</summary>
    public static class UPilotFlowProviderSettings
    {
        public static readonly string[] ProviderKeys = { "uitkNative", "inputSystem" };
        public static readonly string[] ProviderDefines = { "UPILOT_FLOW_UITK_NATIVE", "UPILOT_FLOW_INPUT_SYSTEM" };
        private static IFlowDefinitionServices Json => FlowEditorModules.Current.Definitions;
        private static NamedBuildTarget Target => NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
        private static string[] Symbols() => PlayerSettings.GetScriptingDefineSymbols(Target).Split(';')
            .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        public static async Task<FlowProviderSettingsPreview> PreviewAsync()
        {
            string path = UPilotProjectConfig.ConfigPath, project = UPilotProjectConfig.ProjectRoot;
            var symbols = Symbols(); string target = Target.TargetName;
            var preview = await Task.Run(() => PreviewDocument(File.Exists(path) ? File.ReadAllText(path) : "{}"));
            preview.symbols = symbols;
            preview.projectPath = project; preview.configPath = path; preview.buildTarget = target;
            preview.facts = ReadFacts(preview);
            return preview;
        }
        public static async Task<string> PreviewJsonAsync() => JsonUtility.ToJson(await PreviewAsync());
        // Isolated document input supports temporary-file validation without changing real preferences.
        public static FlowProviderSettingsPreview PreviewDocument(string document)
        {
            var providers = ParseProviders(document);
            var result = new FlowProviderSettingsPreview();
            for (int i = 0; i < ProviderKeys.Length; i++)
                result.requested[i] = ReadRequested(providers, ProviderKeys[i]) ?? false;
            result.diagnostic = "基础 Flow 和 IMGUI 默认提供。两个可选扩展在显式应用后更新编译配置；已编译不代表本次运行准入通过。";
            return result;
        }
        private static XElement ParseProviders(string document)
        {
            Json.ValidateArtifactJson(document);
            var root = Json.ParseObject(document);
            return Child(Child(Child(root, "features", false), "flow", false), "providers", false);
        }
        private static bool? ReadRequested(XElement providers, string key)
        {
            var provider = Child(providers, key, false);
            if (provider == null) return null;
            bool? requested = ReadBoolean(provider.Element("requested"));
            if (!requested.HasValue) throw new FormatException("FLOW_PROVIDER_REQUEST_INVALID: " + key);
            return requested.Value;
        }
        // Loaded package/assembly observations only. No installation, fixture creation or admission.
        private static FlowProviderFacts[] ReadFacts(FlowProviderSettingsPreview preview) =>
            FlowEditorModules.Current.ObserveProviderCapabilities().Select((fact, index) => new FlowProviderFacts {
                provider = fact.provider, packageVersion = fact.packageVersion, requirement = fact.requirement,
                supported = fact.supported, compiled = fact.compiled,
                available = "Unknown — requires fresh admission and original resource ownership",
                status = index < ProviderKeys.Length && !preview.requested[index] ? "未启用"
                    : !fact.dependenciesPresent ? "缺少依赖" : !fact.supported ? "版本不支持"
                    : !fact.compiled ? "待应用并编译" : "已编译，待运行核验"
            }).ToArray();
        private static bool? ReadBoolean(XElement node)
        {
            if (node == null) return null;
            Json.RequireType(node, "boolean"); return node.Value == "true";
        }
        private static XElement Child(XElement parent, string name, bool create)
        {
            if (parent == null) return null;
            var child = parent.Element(name);
            if (child != null) { Json.RequireType(child, "object"); return child; }
            if (!create) return null;
            child = new XElement(name, new XAttribute("type", "object")); parent.Add(child); return child;
        }
        public static string SaveDocument(string path, bool[] requested)
        {
            if (requested == null || requested.Length != ProviderKeys.Length) throw new ArgumentException("FLOW_PROVIDER_REQUESTS_REQUIRED");
            using (UPilotProjectConfig.BeginWrite())
            {
                string raw = File.Exists(path) ? File.ReadAllText(path) : "{}";
                Json.ValidateArtifactJson(raw); var root = Json.ParseObject(raw);
                var flow = Child(Child(root, "features", true), "flow", true);
                var providers = Child(flow, "providers", true);
                for (int i = 0; i < ProviderKeys.Length; i++)
                {
                    var provider = Child(providers, ProviderKeys[i], true);
                    Json.SetProperty(provider, "requested", Json.ParseJson(requested[i] ? "true" : "false"));
                }
                UPilotPortRegistry.AtomicWrite(path, Json.WriteJson(root));
                string actual = File.ReadAllText(path);
                var checkedProviders = ParseProviders(actual);
                for (int i = 0; i < ProviderKeys.Length; i++)
                    if (ReadRequested(checkedProviders, ProviderKeys[i]) != requested[i])
                        throw new IOException("FLOW_PROVIDER_SAVE_READBACK_MISMATCH");
                return actual;
            }
        }
        public static async Task<string> SaveAsync(FlowProviderSettingsPreview preview, bool[] requested)
        {
            if (preview == null || requested == null || requested.Length != ProviderKeys.Length) throw new ArgumentException("FLOW_PROVIDER_PREVIEW_REQUIRED");
            if (preview.projectPath != UPilotProjectConfig.ProjectRoot || preview.configPath != UPilotProjectConfig.ConfigPath
                || preview.buildTarget != Target.TargetName || !preview.symbols.SequenceEqual(Symbols()))
                throw new InvalidOperationException("FLOW_PROVIDER_PREVIEW_STALE: refresh the preview before saving");
            var captured = requested.ToArray(); string path = preview.configPath;
            var revision = UPilotProjectConfig.Revision;
            try
            {
                string actual = await Task.Run(() => SaveDocument(path, captured));
                if (preview.projectPath != UPilotProjectConfig.ProjectRoot || preview.buildTarget != Target.TargetName)
                    throw new InvalidOperationException("FLOW_PROVIDER_TARGET_CHANGED_AFTER_SAVE");
                // A different save may have completed while the worker returned its readback.
                if (revision == UPilotProjectConfig.Revision) UPilotProjectConfig.ApplyVerifiedDocument(actual);
                else await UPilotProjectConfig.ReloadAsync();
                if (preview.projectPath != UPilotProjectConfig.ProjectRoot || preview.buildTarget != Target.TargetName)
                    throw new InvalidOperationException("FLOW_PROVIDER_TARGET_CHANGED_AFTER_SAVE");
                UPilotProjectConfig.RequireValid();
                var currentProviders = ParseProviders(UPilotProjectConfig.RuntimeSettingsJson);
                for (int i = 0; i < ProviderKeys.Length; i++)
                    if (ReadRequested(currentProviders, ProviderKeys[i]) != captured[i])
                        throw new InvalidOperationException("FLOW_PROVIDER_SETTINGS_CHANGED_AFTER_SAVE: refresh before applying defines");
                var defines = ProjectSymbols(Symbols(), captured);
                string expected = string.Join(";", defines);
                if (PlayerSettings.GetScriptingDefineSymbols(Target) != expected)
                    PlayerSettings.SetScriptingDefineSymbols(Target, expected);
                if (!Symbols().OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(defines.OrderBy(x => x, StringComparer.Ordinal)))
                    throw new InvalidOperationException("FLOW_PROVIDER_DEFINE_READBACK_MISMATCH: configuration saved; define result unconfirmed");
                return "Configuration and defines verified. Unity compilation and runtime capability are pending separate verification.";
            }
            catch (Exception error) { Logger.LogException(error); throw; }
        }
        public static string[] ProjectSymbols(string[] symbols, bool[] requested)
        {
            if (symbols == null || requested == null || requested.Length != ProviderKeys.Length)
                throw new ArgumentException("FLOW_PROVIDER_REQUESTS_REQUIRED");
            return symbols.Where(x => !ProviderDefines.Contains(x, StringComparer.Ordinal))
                .Concat(ProviderDefines.Where((_, index) => requested[index])).Distinct(StringComparer.Ordinal).ToArray();
        }

    }
    /// <summary>One draft set and one explicit save. Capability information remains read-only.</summary>
    internal sealed class UPilotFlowProviderSettingsPanel
    {
        private static readonly string[] ProviderLabels = { "官方 UI Toolkit 测试扩展", "InputSystem 测试输入" };
        private bool _details;
        private readonly Action _repaint;
        private FlowProviderSettingsPreview _preview;
        private FlowProviderSettingsPreview _guiPreview;
        private bool _guiInitialized;
        private bool[] _draft;
        private bool _busy;
        private string _message = "";
        internal UPilotFlowProviderSettingsPanel(Action repaint) => _repaint = repaint;
        internal async Task LoadAsync()
        {
            if (_busy) return;
            _busy = true;
            try { _preview = await UPilotFlowProviderSettings.PreviewAsync(); _draft = _preview.requested.ToArray(); _message = _preview.diagnostic; }
            catch (Exception error) { Logger.LogException(error); _message = error.Message; }
            finally { _busy = false; _repaint?.Invoke(); }
        }
        internal void DrawGui()
        {
            // Async reads may complete between Layout and Repaint; retain the same control structure.
            if (!_guiInitialized || Event.current.type == EventType.Layout)
            {
                _guiPreview = _preview;
                _guiInitialized = true;
            }
            EditorGUILayout.HelpBox("基础 Flow、普通 UITK 和 IMGUI 默认提供。IMGUI 仅在步骤执行时安装 Hook，并由原步骤清理。以下两个可选扩展在应用后生效。", MessageType.Info);
            using (new EditorGUI.DisabledScope(_busy))
            {
                if (_guiPreview != null)
                    for (int i = 0; i < UPilotFlowProviderSettings.ProviderKeys.Length; i++)
                    {
                        _draft[i] = EditorGUILayout.Toggle(ProviderLabels[i], _draft[i]);

                        if (_guiPreview.facts.Length > i) {
                            var fact = _guiPreview.facts[i];
                            EditorGUILayout.LabelField(fact.status, EditorStyles.wordWrappedMiniLabel);
                        }
                    }
                _details = EditorGUILayout.Foldout(_details, "依赖详情");
                if (_details && _guiPreview != null)
                    foreach (var fact in _guiPreview.facts)
                        EditorGUILayout.LabelField(fact.provider + ": " + fact.status + "\n" + fact.requirement
                            + "\nPackage: " + fact.packageVersion + "; " + fact.available, EditorStyles.wordWrappedMiniLabel);
                if (GUILayout.Button("重新读取配置")) _ = LoadAsync();
                using (new EditorGUI.DisabledScope(_preview == null))
                    if (GUILayout.Button("应用并编译")) _ = SaveAsync();
            }
            EditorGUILayout.HelpBox(_message, MessageType.None);
        }
        private async Task SaveAsync()
        {
            if (_busy) return;
            _busy = true;
            try { _message = await UPilotFlowProviderSettings.SaveAsync(_preview, _draft); _preview = await UPilotFlowProviderSettings.PreviewAsync(); }
            catch (Exception error) { _message = "保存未确认：" + error.Message; }
            finally { _busy = false; _repaint?.Invoke(); }
        }
    }
}
