// -----------------------------------------------------------------------
// UPilot Editor - project configuration.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using UnityEngine;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class UPilotProjectConfigData
    {
        // General saves preserve the last-read Flow document. Only the explicit Flow settings writer changes it.
        [NonSerialized] internal string flowSourceDocument;
        public int schemaVersion = 2;
        public UPilotMcpConfig mcp = new();
        public UPilotCacheConfig cache = new();
        public UPilotOutputsConfig outputs = new();
        public UPilotFeaturesConfig features = new();
        public UPilotRuntimeConfig runtime = new();
        public UPilotSafetyConfig safety = new();
        public UPilotUpdateConfig updates = new();
        public UPilotAgentsConfig agents = new();
    }

    [Serializable]
    public sealed class UPilotOutputsConfig
    {
        public const int DefaultRetentionDays = UPilotOutputPaths.DefaultRetentionDays;
        public int retentionDays = DefaultRetentionDays;
        public string logLevel = nameof(Logger.LogLevel.Info);
        internal static readonly string[] LogLevels = Enum.GetNames(typeof(Logger.LogLevel));
        internal static string RequireLogLevel(string value) =>
            LogLevels.FirstOrDefault(name => string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("outputs.logLevel 必须是 Debug、Info、Warning、Error 或 Exception。");
        public static int Normalize(int days) => UPilotOutputPaths.NormalizeRetention(days);
    }

    [Serializable]
    public sealed class UPilotMcpConfig
    {
        public string httpHost = "127.0.0.1";
        public int httpPort = 8011;
        public string wsHost = "127.0.0.1";
        public int wsPort = 8765;
    }

    [Serializable]
    public sealed class UPilotCacheConfig
    {
        public const int DefaultContextStaleMs = 10 * 60 * 1000;
        public int contextStaleMs = DefaultContextStaleMs;
    }

    [Serializable]
    public sealed class UPilotFeaturesConfig
    {
        public UPilotFlowFeatureConfig flow = new();
    }

    [Serializable]
    public sealed class UPilotFlowFeatureConfig
    {
        public UPilotFlowProvidersConfig providers;
        public UPilotFlowRunnerConfig runner = new();
    }
    [Serializable] public sealed class UPilotFlowRunnerConfig
    {
        public bool scanJsonYaml = true;
        public bool scanCSharp = true;
    }
    [Serializable] public sealed class UPilotFlowProviderRequest { public bool requested; }
    [Serializable] public sealed class UPilotFlowProvidersConfig
    {
        public UPilotFlowProviderRequest uitkNative;
        public UPilotFlowProviderRequest inputSystem;
    }

    [Serializable]
    public sealed class UPilotRuntimeConfig
    {
        public string mode = "python";
        public string pythonPath = "";
        public string pythonLockSha256 = "";
        public string serverExePath = "";
        public string serverVersion = "";
    }

    [Serializable]
    public sealed class UPilotSafetyConfig
    {
        public const string UnsavedScenePolicyBlock = "block";
        public const string UnsavedScenePolicyAutoSave = "autoSave";
        public const string UnsavedScenePolicyIgnore = "ignore";

        public bool writeAccessApproved = true;
        public string writeAccessApprovedAtUtc = "";
        public static string NormalizeUnsavedScenePolicy(string value)
        {
            return string.Equals(value, UnsavedScenePolicyAutoSave, StringComparison.OrdinalIgnoreCase)
                ? UnsavedScenePolicyAutoSave
                : string.Equals(value, UnsavedScenePolicyIgnore, StringComparison.OrdinalIgnoreCase)
                    ? UnsavedScenePolicyIgnore
                    : UnsavedScenePolicyBlock;
        }
    }

    [Serializable]
    public sealed class UPilotAutomationAuthorizationConfig
    {
        public string[] automationAuthorizationScopes = Array.Empty<string>();
        public string automationAuthorizationCatalogHash = "";
        public int automationAuthorizationScopeVersion;
        public string automationAuthorizationApprovedAtUtc = "";

        // Missing preferences grant the complete current catalog; explicit saved choices remain exact.
        public static UPilotAutomationAuthorizationConfig CreateDefault() => new UPilotAutomationAuthorizationConfig
        {
            automationAuthorizationScopes = UPilotAutomationAuthorizationCatalog.All.Select(scope => scope.key).ToArray(),
            automationAuthorizationCatalogHash = UPilotAutomationAuthorizationCatalog.Hash,
            automationAuthorizationScopeVersion = UPilotAutomationAuthorizationCatalog.ScopeVersion,
            automationAuthorizationApprovedAtUtc = "",
        };

        public UPilotAutomationAuthorizationConfig Clone() => new UPilotAutomationAuthorizationConfig
        {
            automationAuthorizationScopes = automationAuthorizationScopes?.ToArray(),
            automationAuthorizationCatalogHash = automationAuthorizationCatalogHash,
            automationAuthorizationScopeVersion = automationAuthorizationScopeVersion,
            automationAuthorizationApprovedAtUtc = automationAuthorizationApprovedAtUtc,
        };

        public static bool ValuesEqual(UPilotAutomationAuthorizationConfig left, UPilotAutomationAuthorizationConfig right) =>
            ReferenceEquals(left, right) || left != null && right != null &&
            left.automationAuthorizationScopeVersion == right.automationAuthorizationScopeVersion &&
            string.Equals(left.automationAuthorizationCatalogHash, right.automationAuthorizationCatalogHash, StringComparison.Ordinal) &&
            string.Equals(left.automationAuthorizationApprovedAtUtc, right.automationAuthorizationApprovedAtUtc, StringComparison.Ordinal) &&
            (left.automationAuthorizationScopes ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual((right.automationAuthorizationScopes ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    public sealed class UPilotAutomationAuthorizationScope
    {
        public string key, label, risk, tools, targetRequirement;
        public UPilotAutomationAuthorizationScope(string k, string l, string r, string t, string target)
        { key = k; label = l; risk = r; tools = t; targetRequirement = target; }
    }

    /// <summary>Finite UI mirror of the service catalog. New catalog versions cannot inherit select-all.</summary>
    public static class UPilotAutomationAuthorizationCatalog
    {
        public const int ScopeVersion = 1;
        private static readonly UPilotAutomationAuthorizationScope[] Entries =
        {
            new("editorModeTransition", "自动切换 EditMode / PlayMode", "改变编辑器运行状态；不会恢复旧模式。", "ensure_ready, playmode", "当前已验证项目和目标模式"),
            new("scenePolicyExecution", "执行已选未保存场景策略", "autoSave 写入，ignore 丢弃修改；block 永不覆盖。", "test, acceptance, scene.prepareForAutomation", "当前项目已加载场景"),
            new("captureForceStop", "强制停止无 ownerToken 的 Capture", "仅精确 sessionId，停止后保留证据。", "console_capture_stop", "当前项目 active sessionId"),
            new("captureAcceptanceClearance", "自动停止验收前阻塞的 Capture", "逐个处理，失败即停止验收。", "upilot_acceptance_run", "精确 active sessionId"),
            new("captureArtifactCleanup", "清理过期 Capture 产物", "仍需 dry-run 和 confirmToken。", "console_capture_cleanup", "预览列出的项目内目录"),
            new("destructiveProjectWrite", "项目写入授权", "仅已建模、当前项目写入。", "write-gated tools", "精确项目内路径"),
            new("configCsvApply", "确认配置 CSV 写入", "仍需 preview/confirmToken。", "config_csv_patch", "预览哈希与目标记录"),
            new("prefabPatchApply", "确认 Prefab patch", "仍需 preview/confirmToken。", "prefab_patch", "精确 Prefab/组件"),
            new("textureImporterApply", "确认 Texture Importer patch", "仍需 preview/confirmToken。", "texture_importer_patch", "精确资产"),
            new("snapshotBaselineUpdate", "确认 Snapshot baseline 更新", "仍需 preview/confirmToken。", "snapshot_baseline_update", "精确基线和哈希"),
            new("assetMoveDelete", "精确资产移动/删除", "仅当前项目已检查路径。", "asset tools", "精确源/目标路径"),
            new("editorWindowForceDiscard", "强制关闭窗口/丢弃草稿", "仅已识别 Unity 窗口。", "editor window", "精确 instanceId"),
            new("hangRestart", "声明的 Unity 挂起恢复或重启", "仍须精确 Editor 身份和诊断。", "hang/restart", "当前项目 Editor PID/身份"),
        };
        public static IReadOnlyList<UPilotAutomationAuthorizationScope> All => Entries;
        public static bool Has(UPilotAutomationAuthorizationConfig authorization, string scope) =>
            (authorization?.automationAuthorizationScopes ?? Array.Empty<string>()).Contains(scope, StringComparer.Ordinal);
        public static bool IsFull(UPilotAutomationAuthorizationConfig authorization) => authorization != null &&
            authorization.automationAuthorizationCatalogHash == Hash && authorization.automationAuthorizationScopeVersion == ScopeVersion && Entries.All(x => Has(authorization, x.key));
        public static void SetAll(UPilotAutomationAuthorizationConfig authorization, bool enabled)
        {
            authorization.automationAuthorizationScopes = enabled ? Entries.Select(x => x.key).ToArray() : Array.Empty<string>();
            authorization.automationAuthorizationCatalogHash = enabled ? Hash : "";
            authorization.automationAuthorizationScopeVersion = enabled ? ScopeVersion : 0;
            authorization.automationAuthorizationApprovedAtUtc = enabled ? DateTimeOffset.UtcNow.ToString("O") : "";
        }
        public static void SetScope(UPilotAutomationAuthorizationConfig authorization, string scope, bool enabled)
        {
            if (!Entries.Any(x => x.key == scope)) throw new ArgumentException("Unknown automation authorization scope.", nameof(scope));
            var values = new HashSet<string>(authorization.automationAuthorizationScopes ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (enabled) values.Add(scope); else values.Remove(scope);
            authorization.automationAuthorizationScopes = values.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            authorization.automationAuthorizationCatalogHash = "";
            authorization.automationAuthorizationScopeVersion = 0;
            authorization.automationAuthorizationApprovedAtUtc = DateTimeOffset.UtcNow.ToString("O");
        }
        public static string Hash
        {
            get { var canonical = string.Join("|", Entries.Select(x => x.key)); using var sha = SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical))).Replace("-", "").ToLowerInvariant(); }
        }
    }

    [Serializable]
    public sealed class UPilotUpdateConfig
    {
        public string manifestUrl = "";
        public string channel = "auto";
    }

    [Serializable]
    public sealed class UPilotAgentsConfig
    {
        public bool selectionInitialized;
        public string[] enabledClients = Array.Empty<string>();
    }

    public static class UPilotProjectConfig
    {
        private static UPilotProjectConfigData _cached = new();
        private static long _revision;
        private static long _reloadRequest;
        private static Exception _loadError;
        private static readonly object WriteLock = new();
        internal static long Revision => Volatile.Read(ref _revision);
        internal static bool IsLoaded { get; private set; }
        internal static bool IsValid => IsLoaded && _loadError == null;
        internal static string ProjectLogLevel => Volatile.Read(ref _cached).outputs.logLevel;
        internal static int OutputRetentionDays => Volatile.Read(ref _cached).outputs.retentionDays;
        internal static string LoadErrorCode => !IsLoaded ? "PROJECT_SETTINGS_NOT_LOADED" : _loadError == null ? "" : "PROJECT_SETTINGS_INVALID";
        internal static event Action Changed;
        private static void NotifyChanged()
        {
            var listeners = Changed;
            if (listeners == null) return;
            foreach (Action listener in listeners.GetInvocationList())
                try { listener(); } catch (Exception error) { Logger.LogException(error); }
        }

        public static string ProjectRoot => Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        public static string ConfigPath => Path.Combine(ProjectRoot, ".upilot", "config.json");

        // Never perform IO or expose the owner's mutable nested objects from a runtime getter.
        public static UPilotProjectConfigData Current
        {
            get
            {
                var copy = JsonUtility.FromJson<UPilotProjectConfigData>(JsonUtility.ToJson(_cached));
                copy.flowSourceDocument = _cached.flowSourceDocument;
                if (!IsValid)
                {
                    // Keep observed endpoints available for status and stopping existing work.
                    // An invalid document cannot keep granting new writes or maintenance.
                    copy.safety ??= new UPilotSafetyConfig();
                    copy.safety.writeAccessApproved = false;
                    copy.safety.writeAccessApprovedAtUtc = "";
                    // An unrelated edit must not persist these effective permission suspensions.
                    copy.flowSourceDocument = JsonUtility.ToJson(copy);
                }
                copy.runtime = UPilotPythonRuntimeSettings.ApplyBinding(copy.runtime, UPilotPythonRuntimeSettings.Binding);
                return copy;
            }
        }

        internal static void RequireValid()
        {
            if (IsValid) return;
            var error = new InvalidOperationException(LoadErrorCode + ": reload or explicitly save a valid project configuration.", _loadError);
            Logger.ReportFailure("SETTINGS", $"Project settings unavailable operation=memory-read path={ConfigPath} code={LoadErrorCode}",
                error, "project-settings-read", fingerprint: LoadErrorCode);
            throw error;
        }

        internal static string RuntimeSettingsJson => IsValid ? JsonUtility.ToJson(_cached) : "";

        internal static IDisposable BeginWrite()
        {
            // Explicit saves may be retried by the user; never stall Editor updates behind worker IO.
            if (!Monitor.TryEnter(WriteLock)) throw new IOException("项目配置正在保存，请稍后再次点击保存。");
            return new WriteScope();
        }

        private sealed class WriteScope : IDisposable
        {
            public void Dispose() => Monitor.Exit(WriteLock);
        }

        public static UPilotProjectConfigData Load() => Load(ConfigPath);

        internal static UPilotProjectConfigData Load(string path)
        {
            return Parse(UPilotUserSettings.SerializeDocument(UPilotUserSettings.ReadDocument(path)));
        }

        internal static UPilotProjectConfigData Parse(string json)
        {
            // Overwrite explicit defaults: legacy missing fields must not become false.
            var result = new UPilotProjectConfigData();
            ValidateFields(UPilotUserSettings.ParseDocument(json),
                UPilotUserSettings.ParseDocument(JsonUtility.ToJson(result)), "");
            JsonUtility.FromJsonOverwrite(json, result);
            result.flowSourceDocument = json;
            result.outputs ??= new UPilotOutputsConfig();
            result.outputs.retentionDays = UPilotOutputsConfig.Normalize(result.outputs.retentionDays);
            result.outputs.logLevel = UPilotOutputsConfig.RequireLogLevel(result.outputs.logLevel ?? nameof(Logger.LogLevel.Info));
            return result;
        }

        // Legacy per-project grant and escalation settings are no longer runtime inputs.
        internal static bool RemoveLegacyMaintenanceSettings(XElement document)
        {
            var section = UPilotUserSettings.FindProperty(document, "aiServiceMaintenance");
            if (section == null) return false;
            section.Remove();
            return true;
        }

        public static void Reload()
        {
            Interlocked.Increment(ref _reloadRequest);
            UPilotPythonRuntimeSettings.ReloadBinding();
            try { Publish(Load(), "reload"); }
            catch (Exception error) { RecordLoadFailure(error, "reload"); throw; }
        }

        internal static async Task ReloadAsync()
        {
            var path = ConfigPath;
            var revision = Volatile.Read(ref _revision);
            var request = Interlocked.Increment(ref _reloadRequest);
            try
            {
                var json = await Task.Run(() => UPilotUserSettings.SerializeDocument(UPilotUserSettings.ReadDocument(path)));
                if (request != Volatile.Read(ref _reloadRequest) || revision != Volatile.Read(ref _revision)) return;
                UPilotPythonRuntimeSettings.ReloadBinding();
                Publish(Parse(json), "bridge-start");
            }
            catch (Exception error)
            {
                if (request != Volatile.Read(ref _reloadRequest) || revision != Volatile.Read(ref _revision)) return;
                RecordLoadFailure(error, "bridge-start");
                throw;
            }
        }

        internal static void ApplyVerifiedDocument(string json)
        {
            var parsed = Parse(json);
            Interlocked.Increment(ref _revision);
            Publish(parsed, "verified-save");
        }

        private static void Publish(UPilotProjectConfigData config, string operation)
        {
            var previous = IsValid ? JsonUtility.ToJson(_cached) : null;
            Volatile.Write(ref _cached, config);
            Logger.ApplyProjectLevel((Logger.LogLevel)Enum.Parse(typeof(Logger.LogLevel), config.outputs.logLevel));
            _loadError = null;
            IsLoaded = true;
            Logger.CloseDiagnostics("project-settings-load");
            Logger.CloseDiagnostics("project-settings-read");
            if (previous != JsonUtility.ToJson(config))
                Logger.Log("SETTINGS", $"Project settings published operation={operation} path={ConfigPath} revision={_revision}");
            NotifyChanged();
        }

        private static void RecordLoadFailure(Exception error, string operation)
        {
            IsLoaded = true;
            _loadError = error;
            Logger.ReportFailure("SETTINGS", $"Project settings load failed operation={operation} path={ConfigPath}; project configuration is invalid, no defaults published.",
                error, "project-settings-load", fingerprint: "project-load");
            NotifyChanged();
        }

        private static void ValidateFields(XElement actual, XElement defaults, string path)
        {
            if ((string)actual.Attribute("type") != (string)defaults.Attribute("type"))
                throw new InvalidDataException("Invalid project setting type: " + path);
            if ((string)defaults.Attribute("type") != "object") return;
            foreach (var field in defaults.Elements())
            {
                var name = UPilotUserSettings.PropertyName(field);
                var value = UPilotUserSettings.FindProperty(actual, name);
                if (value == null || (string)field.Attribute("type") == "null") continue;
                var fieldPath = string.IsNullOrEmpty(path) ? name : path + "." + name;
                ValidateFields(value, field, fieldPath);
                if ((string)field.Attribute("type") == "number" && !int.TryParse(value.Value, out _))
                    throw new InvalidDataException("Expected an integer project setting: " + fieldPath);
                if ((string)field.Attribute("type") == "array" && value.Elements().Any(x => (string)x.Attribute("type") != "string"))
                    throw new InvalidDataException("Expected string entries: " + fieldPath);
            }
        }

        // Compare known DTO leaves against the draft's original document; preserve all other latest fields.
        private static void MergeChanges(XElement target, XElement baseline, XElement draft, string path,
            bool initialize, bool updateEndpoints, List<string> submitted)
        {
            foreach (var field in draft.Elements())
            {
                var name = UPilotUserSettings.PropertyName(field);
                var key = string.IsNullOrEmpty(path) ? name : path + "." + name;
                if (key == "features.flow" || IsLocalPythonField(key) || (!updateEndpoints && key == "mcp")) continue;
                var previous = baseline == null ? null : UPilotUserSettings.FindProperty(baseline, name);
                var current = UPilotUserSettings.FindProperty(target, name);
                if ((string)field.Attribute("type") == "object")
                {
                    var missing = current == null;
                    var submittedBefore = submitted.Count;
                    current ??= new XElement(field.Name, field.Attributes());
                    if ((string)current.Attribute("type") != "object") throw new InvalidDataException("Invalid project object: " + key);
                    MergeChanges(current, previous, field, key, initialize, updateEndpoints, submitted);
                    if (missing && submitted.Count != submittedBefore)
                        UPilotUserSettings.SetProperty(target, name, current);
                }
                else if (initialize || !Equivalent(previous, field) || (updateEndpoints && path == "mcp" && current == null))
                {
                    UPilotUserSettings.SetProperty(target, name, new XElement(field));
                    submitted.Add(key);
                }
            }
        }

        private static readonly string[] LocalPythonFields = { "runtime.pythonPath", "runtime.pythonLockSha256" };

        private static bool IsLocalPythonField(string key) => LocalPythonFields.Contains(key);

        internal static List<string> RemoveLegacyPythonFields(XElement document)
        {
            var removed = new List<string>();
            foreach (var field in LocalPythonFields)
            {
                var legacy = FieldAt(document, field);
                if (legacy == null) continue;
                legacy.Remove();
                removed.Add(field);
            }
            return removed;
        }

        private static XElement FieldAt(XElement root, string path)
        {
            foreach (var name in path.Split('.')) { root = root == null ? null : UPilotUserSettings.FindProperty(root, name); }
            return root;
        }

        private static bool Equivalent(XElement left, XElement right)
        {
            if (left == null || right == null) return left == right;
            var type = (string)left.Attribute("type");
            if (type != (string)right.Attribute("type")) return false;
            if (type == "object")
                return left.Elements().Count() == right.Elements().Count() && left.Elements().All(field =>
                    Equivalent(field, UPilotUserSettings.FindProperty(right, UPilotUserSettings.PropertyName(field))));
            if (type == "array")
                return left.Elements().Count() == right.Elements().Count() && left.Elements().Zip(right.Elements(), Equivalent).All(equal => equal);
            return left.Value == right.Value;
        }

        internal static string Serialize(UPilotProjectConfigData config)
        {
            var json = Flow.FlowEditorModules.Current.Definitions;
            var result = json.ParseObject(JsonUtility.ToJson(config, true));
            var features = result.Element("features");
            features?.Element("flow")?.Remove();
            var runtime = FieldAt(result, "runtime");
            XElement source = null;
            if (!string.IsNullOrEmpty(config.flowSourceDocument))
            {
                json.ValidateArtifactJson(config.flowSourceDocument);
                source = json.ParseObject(config.flowSourceDocument);
            }
            foreach (var name in new[] { "pythonPath", "pythonLockSha256" })
            {
                runtime?.Element(name)?.Remove();
                var legacy = FieldAt(source, "runtime." + name);
                if (legacy != null && runtime != null) UPilotUserSettings.SetProperty(runtime, name, new XElement(legacy));
            }
            var flow = FieldAt(source, "features.flow");
            if (flow != null && features != null) features.Add(new XElement(flow));
            return json.WriteJson(result);
        }

        public static void Save(UPilotProjectConfigData config, bool updateEndpoints = false) =>
            Save(config, updateEndpoints, expectedRuntime: null);

        internal static void Save(UPilotProjectConfigData config, bool updateEndpoints, string expectedRuntime,
            bool bindPython = false, bool requireWriteApproval = false, bool? writeAccess = null)
        {
            try
            {
                if (config == null) throw new ArgumentNullException(nameof(config));
                config.outputs ??= new UPilotOutputsConfig();
                config.outputs.retentionDays = UPilotOutputsConfig.Normalize(config.outputs.retentionDays);
                string verified;
                var submitted = new List<string>();
                var accessChanged = false;
                using (BeginWrite())
                {
                    var initial = !File.Exists(ConfigPath);
                    var latest = UPilotUserSettings.ReadDocument(ConfigPath);
                    if (!updateEndpoints && (initial || FieldAt(latest, "mcp.wsPort") == null || FieldAt(latest, "mcp.httpPort") == null))
                        throw new IOException("项目端点尚未确认，请先在连接设置中确认并保存 HTTP/WS 端口。");
                    var before = Parse(UPilotUserSettings.SerializeDocument(latest));
                    var binding = UPilotPythonRuntimeSettings.ReadBinding();
                    if (requireWriteApproval && before.safety?.writeAccessApproved != true)
                        throw new IOException("项目写入授权已撤销。");
                    var baseline = Parse(config.flowSourceDocument ?? JsonUtility.ToJson(_cached));
                    var baselineFields = UPilotUserSettings.ParseDocument(JsonUtility.ToJson(baseline));
                    if (expectedRuntime != null &&
                        JsonUtility.ToJson(UPilotPythonRuntimeSettings.ApplyBinding(before.runtime, binding)) != expectedRuntime)
                        throw new IOException("磁盘中的服务运行配置已变化，请重新确认 Python 环境。");
                    if (expectedRuntime != null || bindPython) FieldAt(baselineFields, "runtime.mode")?.Remove();
                    var draft = UPilotUserSettings.ParseDocument(JsonUtility.ToJson(config));
                    MergeChanges(latest, baselineFields, draft,
                        "", initial, updateEndpoints || initial, submitted);
                    if (writeAccess.HasValue)
                        accessChanged = SubmitWriteAccess(latest, writeAccess.Value, submitted, initial);
                    if (RemoveLegacyMaintenanceSettings(latest)) submitted.Add("aiServiceMaintenance");
                    if (bindPython)
                    {
                        if (config.runtime?.mode != "python") throw new IOException("本机 Python 绑定需要选择 Python 运行模式。");
                        submitted.AddRange(RemoveLegacyPythonFields(latest));
                    }
                    if (submitted.Count == 0 && !bindPython) return;
                    var desiredJson = UPilotUserSettings.SerializeDocument(latest);
                    var desired = Parse(desiredJson);
                    UPilotPortRegistry.ValidatePorts(desired.mcp.wsPort, desired.mcp.httpPort);
                    if (initial || desired.mcp.wsPort != before.mcp.wsPort || desired.mcp.httpPort != before.mcp.httpPort)
                        foreach (var port in new[] { desired.mcp.wsPort, desired.mcp.httpPort })
                            if (!UPilotPortAllocator.IsPortAvailable(port)) throw new IOException("Project port unavailable: " + port);
                    XElement actual = latest;
                    void WriteProject()
                    {
                        if (submitted.Count > 0) UPilotPortRegistry.AtomicWrite(ConfigPath, desiredJson);
                    }

                    void VerifyProject()
                    {
                        if (submitted.Count == 0) return;
                        actual = UPilotUserSettings.ReadDocument(ConfigPath, requireExisting: true);
                        foreach (var field in submitted)
                            if (!Equivalent(FieldAt(actual, field), FieldAt(latest, field)))
                                throw new IOException("Project settings readback mismatch: " + field);
                    }

                    if (bindPython)
                        UPilotPythonRuntimeSettings.CommitBinding(config.runtime.pythonPath,
                            config.runtime.pythonLockSha256, WriteProject, VerifyProject);
                    else
                    {
                        WriteProject();
                        VerifyProject();
                    }
                    verified = UPilotUserSettings.SerializeDocument(actual);
                }
                ApplyVerifiedDocument(verified);
                if (accessChanged)
                    Logger.LogWarning("SETTINGS", WriteAccessNotice(writeAccess.Value, ProjectRoot));
                Logger.Log("SETTINGS", $"[UPilotSettings] Project save verified path={ConfigPath} fields={string.Join(",", submitted)}");
                if (updateEndpoints) UPilotPortRegistration.OnEndpointsConfirmed();
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETTINGS", $"Project save unconfirmed operation=save path={ConfigPath}; previous memory settings retained, reload or save again explicitly.",
                    ex, "project-settings-save", terminal: true);
                throw;
            }
            // Best-effort user-settings reference data must not block Save.
            try { UPilotPortRegistry.ForUser().Sync(ProjectRoot); }
            catch (Exception ex) { UPilotPortRegistration.Report("同步参考端口登记", ex); }
        }

        internal static bool SubmitWriteAccess(XElement document, bool approved, List<string> submitted, bool initial)
        {
            var previous = FieldAt(document, "safety.writeAccessApproved");
            if (!initial && previous != null && previous.Value == (approved ? "true" : "false"))
                return false;

            var safety = UPilotUserSettings.FindProperty(document, "safety");
            if (safety == null)
            {
                UPilotUserSettings.SetProperty(document, "safety", UPilotUserSettings.ParseDocument("{}"));
                safety = UPilotUserSettings.FindProperty(document, "safety");
            }
            var value = UPilotUserSettings.ParseDocument(JsonUtility.ToJson(new UPilotSafetyConfig
            {
                writeAccessApproved = approved,
                writeAccessApprovedAtUtc = approved ? DateTime.UtcNow.ToString("O") : ""
            }));
            foreach (var name in new[] { "writeAccessApproved", "writeAccessApprovedAtUtc" })
            {
                UPilotUserSettings.SetProperty(safety, name, UPilotUserSettings.FindProperty(value, name));
                if (!submitted.Contains("safety." + name)) submitted.Add("safety." + name);
            }
            return true;
        }

        internal static string WriteAccessNotice(bool approved, string project) => approved
            ? $"[UPilot][授权] 已允许 Agent 通过 MCP 修改当前 Unity 项目的脚本、资源和设置。项目：{project}。可在高级设置 > Agent > Agent 操作授权中撤销。"
            : $"[UPilot][授权] 已撤销 Agent 写入权限，当前项目进入 Safe 模式，写入工具将被拒绝。项目：{project}";

        public static void ApproveProjectWriteAccess() => SetProjectWriteAccess(true);
        public static void RevokeProjectWriteAccess() => SetProjectWriteAccess(false);

        internal static void SetProjectWriteAccess(bool approved)
        {
            RequireValid();
            Save(Current, updateEndpoints: false, expectedRuntime: null, writeAccess: approved);
        }

        public static void ApplyEndpoints(UPilotBridge bridge)
        {
            var config = Current.mcp ?? new UPilotMcpConfig();
            bridge.ApplyProjectEndpoints(config.wsHost, config.wsPort, config.httpPort);
        }
    }
}
