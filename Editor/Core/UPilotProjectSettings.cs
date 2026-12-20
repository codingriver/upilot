// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotProjectSettingsValues
    {
        internal bool autoStart = true, debugWireLogs, entityIdLogs;
        internal int outputRetentionDays = 3;
        internal string wsHost = "127.0.0.1", logLevel = nameof(Logger.LogLevel.Info), pythonPath = "", serverExePath = "", pythonEntryPath = "";
        internal string skippedReleaseReminderVersion = "";
        internal int wsPort = 8765, httpPort = 8011;
        internal UPilotServerRuntimeMode runtimeMode = UPilotServerRuntimeMode.Python;
    }

    internal sealed class UPilotProjectSettingsSaveResult
    {
        internal bool Success, HasChanges, PartialSuccess;
        internal string Message = "";
    }

    // Per-call storage seams keep tests away from the actual project, preferences and port registry.
    internal sealed class UPilotProjectSettingsStorage
    {
        internal string ConfigPath = UPilotProjectConfig.ConfigPath;
        internal Func<string, bool> HasPreference = EditorPrefs.HasKey;
        internal Func<string, object, object> ReadPreference = (key, fallback) => fallback is bool boolean
            ? (object)EditorPrefs.GetBool(key, boolean) : fallback is int number
                ? EditorPrefs.GetInt(key, number) : EditorPrefs.GetString(key, (string)fallback);
        internal Action<string, object> WritePreference = (key, value) => {
            if (value is bool boolean) EditorPrefs.SetBool(key, boolean);
            else if (value is int number) EditorPrefs.SetInt(key, number);
            else EditorPrefs.SetString(key, (string)value);
        };
        internal Action<string, string> WriteDocument = UPilotPortRegistry.AtomicWrite;
        internal Func<int, bool> PortAvailable = UPilotPortAllocator.IsPortAvailable;
        internal Action<Action> SaveStopped = save => UPilotMcpServerManager.Instance.SaveWhileServiceStopped(save);
        internal Func<string> StopReason = () => UPilotMcpServerManager.Instance.CanEditServiceLaunchSettings(out var reason) ? "" : reason;
        internal Func<string, Task> ValidatePython = UPilotServerRuntimeService.ValidateExistingPythonAsync;
        internal bool UseLocalPythonBinding;
        internal Action<UPilotProjectSettingsValues, ISet<string>> ApplyVerified;
        internal Action NotifyChanged = () => UPilotMcpServerManager.Instance.InvalidateStatusCache();
        internal string VerifiedProjectJson;
        internal string AdvisoryMessage = "";
        internal UPilotProjectSettingsStorage() { ApplyVerified = Apply; }

        private void Apply(UPilotProjectSettingsValues values, ISet<string> fields)
        {
            if (fields.Any(name => UPilotProjectSettingsDraft.JsonFields.Contains(name)))
            {
                if (string.IsNullOrEmpty(VerifiedProjectJson)) throw new InvalidOperationException("已验证的项目配置快照缺失。");
                UPilotProjectConfig.ApplyVerifiedDocument(VerifiedProjectJson);
                if (fields.Overlaps(UPilotProjectSettingsDraft.EndpointFields))
                {
                    UPilotProjectConfig.ApplyEndpoints(UPilotBridge.Instance);
                    UPilotPortRegistration.OnEndpointsConfirmed();
                    // Advisory reference registration is independent of the verified project save.
                    try
                    {
                        if (!UPilotPortRegistry.ForUser().TrySyncReference(UPilotProjectConfig.ProjectRoot))
                            AdvisoryMessage = "项目配置已保存并验证，但参考端口登记同步失败；请到维护页检查端口登记。";
                    }
                    catch (Exception ex)
                    {
                        UPilotPortRegistration.Report("同步参考端口登记", ex);
                        AdvisoryMessage = "项目配置已保存并验证，但参考端口登记同步失败；请到维护页检查端口登记。";
                    }
                }
            }
            UPilotMcpServerManager.Instance.ApplyVerifiedProjectPreferences(values, fields);
            if (fields.Contains(nameof(values.debugWireLogs)))
                UPilotBridge.Instance.ApplyVerifiedPreferences(values.debugWireLogs);
            if (fields.Contains(nameof(values.entityIdLogs))) UPilotEntityIds.ApplyVerifiedDebugLogs(values.entityIdLogs);
            if (fields.Contains(nameof(values.skippedReleaseReminderVersion)))
                UPilotUpdateService.Instance.ApplyVerifiedSkippedReleaseReminderVersion(values.skippedReleaseReminderVersion);
        }
    }

    internal sealed class UPilotProjectSettingsDraft
    {
        internal UPilotProjectSettingsValues Values = Defaults();
        private readonly UPilotProjectSettingsStorage _storage;
        private readonly Dictionary<string, object> _baseline = new Dictionary<string, object>();
        private readonly Dictionary<string, object> _pendingApply = new Dictionary<string, object>();
        private readonly HashSet<string> _unconfirmed = new HashSet<string>();
        private Dictionary<string, object> _saveCandidate;
        private bool _saving, _endpointsConfirmed;
        private static readonly FieldInfo[] Fields = typeof(UPilotProjectSettingsValues).GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        internal static readonly HashSet<string> EndpointFields = new HashSet<string> { "wsHost", "wsPort", "httpPort" };
        private static readonly HashSet<string> RuntimeFields = new HashSet<string> { "runtimeMode", "pythonPath", "serverExePath" };
        private static readonly HashSet<string> LaunchFields = new HashSet<string> { "wsHost", "wsPort", "httpPort", "runtimeMode", "pythonPath", "serverExePath", "pythonEntryPath" };
        private static readonly Dictionary<string, string> JsonPaths = new Dictionary<string, string> {
            { "wsHost", "mcp.wsHost" }, { "wsPort", "mcp.wsPort" }, { "httpPort", "mcp.httpPort" },
            { "runtimeMode", "runtime.mode" }, { "pythonPath", "runtime.pythonPath" }, { "serverExePath", "runtime.serverExePath" },
            { "outputRetentionDays", "outputs.retentionDays" }, { "logLevel", "outputs.logLevel" },
        };
        internal static readonly HashSet<string> JsonFields = new HashSet<string>(JsonPaths.Keys);
        private static readonly Dictionary<string, (int min, int max)> Ranges = new Dictionary<string, (int, int)> {
            { "outputRetentionDays", (1, 365) }, { "wsPort", (1, 65535) }, { "httpPort", (1, 65535) },
        };

        internal UPilotProjectSettingsDraft() : this(new UPilotProjectSettingsStorage { UseLocalPythonBinding = true }) { }
        internal UPilotProjectSettingsDraft(UPilotProjectSettingsStorage storage)
        {
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
            foreach (var field in Fields) _baseline[field.Name] = Normalize(field.GetValue(Values));
        }
        private static UPilotProjectSettingsValues Defaults() => new UPilotProjectSettingsValues { pythonEntryPath = UPilotPackageIdentity.PythonEntry };
        private static object Normalize(object value) => value is string text ? text.Trim() : value;
        private static FieldInfo Field(string name) => Fields.Single(field => field.Name == name);
        private object DraftValue(string name) => Normalize(Field(name).GetValue(Values));
        private object Value(string name) => _saveCandidate != null ? _saveCandidate[name] : DraftValue(name);
        private HashSet<string> Changes()
        {
            var changes = new HashSet<string>(Fields.Where(field => !Equals(Normalize(field.GetValue(Values)), _baseline[field.Name]) ||
                _unconfirmed.Contains(field.Name) || _pendingApply.ContainsKey(field.Name)).Select(field => field.Name));
            var activePath = Values.runtimeMode == UPilotServerRuntimeMode.Python ? "pythonPath" : "serverExePath";
            var inactivePath = activePath == "pythonPath" ? "serverExePath" : "pythonPath";
            // A retained draft for the other mode is not submitted or probed by this mode.
            if (!_unconfirmed.Contains(inactivePath) && !_pendingApply.ContainsKey(inactivePath)) changes.Remove(inactivePath);
            if (_endpointsConfirmed) changes.UnionWith(EndpointFields);
            if (changes.Overlaps(EndpointFields)) changes.UnionWith(EndpointFields);
            if (changes.Overlaps(RuntimeFields)) { changes.Add("runtimeMode"); changes.Add(activePath); }
            return changes;
        }
        internal bool HasChanges => Changes().Count != 0;

        internal void RestoreDefaults()
        {
            var defaults = Defaults();
            foreach (var field in Fields.Where(field => !LaunchFields.Contains(field.Name))) field.SetValue(Values, field.GetValue(defaults));
        }

        internal bool RestoreEndpointDefaults(out string error)
        {
            if (!ConfirmEndpoints(out error)) return false;
            Values.wsHost = "127.0.0.1"; Values.wsPort = 8765; Values.httpPort = 8011;
            return true;
        }

        internal bool ConfirmEndpoints(out string error)
        {
            error = _storage.StopReason();
            if (!string.IsNullOrEmpty(error)) return false;
            _endpointsConfirmed = true;
            return true;
        }

        internal void Reload(out string error)
        {
            error = "";
            try
            {
                var loaded = Defaults();
                var root = UPilotUserSettings.ReadDocument(_storage.ConfigPath);
                foreach (var field in Fields)
                {
                    var fallback = field.GetValue(loaded);
                    field.SetValue(loaded, JsonPaths.TryGetValue(field.Name, out var path)
                        ? ReadJson(root, path, fallback, false) : ReadPreference(field.Name, fallback, false));
                }
                if (_storage.UseLocalPythonBinding)
                    loaded.pythonPath = UPilotPythonRuntimeSettings.ResolvePath(
                        loaded.runtimeMode == UPilotServerRuntimeMode.Python ? "python" : "exe",
                        loaded.pythonPath, UPilotPythonRuntimeSettings.ReadBinding());
                foreach (var field in Fields)
                {
                    if (_endpointsConfirmed && EndpointFields.Contains(field.Name)) continue;
                    if (!Equals(DraftValue(field.Name), _baseline[field.Name]) || _unconfirmed.Contains(field.Name) || _pendingApply.ContainsKey(field.Name)) continue;
                    var value = Normalize(field.GetValue(loaded));
                    field.SetValue(Values, value);
                    _baseline[field.Name] = value;
                }
            }
            catch (Exception ex) { error = "读取当前项目设置失败，已保留草稿和原保存基准。"; Report("load", "document", ex); }
        }

        internal bool TryValidate(out string error)
        {
            try { Validate(Changes()); error = ""; return true; }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private void Validate(HashSet<string> changes)
        {
            foreach (var name in changes)
                if (Ranges.TryGetValue(name, out var range) && ((int)Value(name) < range.min || (int)Value(name) > range.max))
                    throw new ArgumentException($"{name} 必须在 {range.min}–{range.max} 之间。");
            if (changes.Overlaps(EndpointFields))
            {
                if (Uri.CheckHostName((string)Value("wsHost")) == UriHostNameType.Unknown) throw new ArgumentException("主机地址必须是有效 IP 或主机名。");
                if ((int)Value("wsPort") == (int)Value("httpPort")) throw new ArgumentException("wsPort/httpPort 必须是不同的有效端口。");
            }
            if (changes.Contains("logLevel")) UPilotOutputsConfig.RequireLogLevel((string)Value("logLevel"));
            if (changes.Overlaps(RuntimeFields))
            {
                var mode = (UPilotServerRuntimeMode)Value("runtimeMode");
                if (mode != UPilotServerRuntimeMode.Python && mode != UPilotServerRuntimeMode.StandaloneExe)
                    throw new ArgumentException("请选择有效的服务运行方式。");
                var pathField = mode == UPilotServerRuntimeMode.Python ? "pythonPath" : "serverExePath";
                RequireExistingPath((string)Value(pathField), pathField);
            }
            if (changes.Contains("pythonEntryPath")) RequireExistingPath((string)Value("pythonEntryPath"), "pythonEntryPath");
            if (changes.Overlaps(LaunchFields))
            {
                var reason = _storage.StopReason();
                if (!string.IsNullOrEmpty(reason)) throw new InvalidOperationException(reason);
            }
        }

        private static void RequireExistingPath(string path, string field)
        {
            path = (path ?? "").Trim();
            if (!Path.IsPathRooted(path) || !File.Exists(path))
                throw new FileNotFoundException(field + "：请选择现有文件的绝对路径；保存不会安装环境或下载服务。", path);
        }

        internal async Task<UPilotProjectSettingsSaveResult> SaveAsync()
        {
            var changes = Changes();
            if (changes.Count == 0) return new UPilotProjectSettingsSaveResult { Success = true, Message = "没有需要保存的修改" };
            var result = new UPilotProjectSettingsSaveResult { HasChanges = true };
            if (_saving) { result.Message = "当前项目设置正在保存。"; return result; }
            _saving = true;
            _storage.AdvisoryMessage = "";
            _saveCandidate = Fields.ToDictionary(field => field.Name, field => Normalize(field.GetValue(Values)));
            var confirmed = 0;
            var failures = new List<string>();
            try
            {
                Validate(changes);
                // A pending cache application retries without re-running validation processes or persistence.
                var writes = new HashSet<string>(changes.Where(name => _unconfirmed.Contains(name) ||
                    !_pendingApply.TryGetValue(name, out var value) || !Equals(value, Value(name))));
                if (writes.Overlaps(EndpointFields)) writes.UnionWith(EndpointFields);
                if (writes.Overlaps(RuntimeFields))
                { writes.Add("runtimeMode"); writes.Add((UPilotServerRuntimeMode)Value("runtimeMode") == UPilotServerRuntimeMode.Python ? "pythonPath" : "serverExePath"); }
                var retryApply = new HashSet<string>(changes.Except(writes));
                PythonEnvironmentResult verifiedPython = null;
                if (writes.Overlaps(RuntimeFields) && (UPilotServerRuntimeMode)Value("runtimeMode") == UPilotServerRuntimeMode.Python)
                {
                    var python = (string)Value("pythonPath");
                    if (_storage.UseLocalPythonBinding)
                        verifiedPython = await UPilotServerRuntimeService.CheckExistingPythonAsync(python);
                    else await _storage.ValidatePython(python);
                }
                Action<string, HashSet<string>, Action> attempt = (name, selected, action) => {
                    try
                    {
                        if (selected.Overlaps(LaunchFields))
                        {
                            var reason = _storage.StopReason();
                            if (!string.IsNullOrEmpty(reason)) throw new InvalidOperationException(reason);
                            _storage.SaveStopped(action);
                        }
                        else action();
                    }
                    catch (Exception ex) { failures.Add(name + "：" + ex.Message); Report("save", name, ex); }
                };
                Action commit = () => {
                    var json = new HashSet<string>(writes.Where(JsonFields.Contains));
                    if (json.Count != 0) attempt("项目配置", json, () =>
                    {
                        SaveJson(json, verifiedPython);
                        confirmed += json.Count;
                        ApplyAndConfirm(json);
                    });
                    foreach (var name in Fields.Select(field => field.Name).Where(name => writes.Contains(name) && !JsonFields.Contains(name)))
                    {
                        var selected = new HashSet<string> { name };
                        attempt(string.Join(",", selected), selected, () => {
                            SavePreferences(selected);
                            confirmed += selected.Count;
                            ApplyAndConfirm(selected);
                        });
                    }
                    foreach (var launch in new[] { true, false })
                    {
                        var selected = new HashSet<string>(retryApply.Where(name => LaunchFields.Contains(name) == launch));
                        if (selected.Count != 0) attempt("运行缓存", selected, () => { ApplyAndConfirm(selected); confirmed += selected.Count; });
                    }
                };
                commit();
                if (verifiedPython != null && _pendingApply.Count == 0 && !_unconfirmed.Contains("pythonPath"))
                    await UPilotPythonRuntimeSettings.RememberDefaultAsync(verifiedPython);
                if (confirmed > 0)
                {
                    try { _storage.NotifyChanged(); }
                    catch (Exception ex) { Report("notify", "status", ex); _storage.AdvisoryMessage += "\n项目设置已保存，但状态显示刷新失败。"; }
                }
                result.Success = failures.Count == 0;
                result.PartialSuccess = !result.Success && confirmed > 0;
                result.Message = result.Success ? "保存成功" : FailureMessage(failures);
                if (!string.IsNullOrEmpty(_storage.AdvisoryMessage)) result.Message += "\n" + _storage.AdvisoryMessage;
            }
            catch (Exception ex)
            {
                result.PartialSuccess = confirmed > 0;
                result.Message = FailureMessage(new[] { ex.Message });
                Report("save", string.Join(",", changes), ex);
            }
            finally { _saving = false; _saveCandidate = null; }
            return result;
        }

        private string FailureMessage(IEnumerable<string> errors) =>
            (_pendingApply.Count != 0 ? "配置已保存并验证，但部分运行缓存应用失败，请再次点击保存。" : "部分项目设置保存失败，无法确认保存结果，请再次点击保存。") +
            "\n" + string.Join("\n", errors);

        private void SaveJson(HashSet<string> fields, PythonEnvironmentResult verifiedPython)
        {
            foreach (var name in fields) { _unconfirmed.Add(name); _pendingApply.Remove(name); }
            using (UPilotProjectConfig.BeginWrite())
            {
                var endpointsSubmitted = fields.Overlaps(EndpointFields);
                if (!endpointsSubmitted && !File.Exists(_storage.ConfigPath))
                    throw new IOException("项目配置尚未初始化，请先在连接配置中确认并保存端点。");
                var root = UPilotUserSettings.ReadDocument(_storage.ConfigPath);
                bool removedMaintenance = UPilotProjectConfig.RemoveLegacyMaintenanceSettings(root);
                var bindPython = verifiedPython != null;
                foreach (var name in fields)
                    if (!bindPython || name != "pythonPath") SetJson(root, JsonPaths[name], Value(name));
                if (bindPython) UPilotProjectConfig.RemoveLegacyPythonFields(root);
                // The selected EXE's old version is no longer evidence for the new file.
                if (fields.Contains("serverExePath")) SetJson(root, "runtime.serverVersion", "");
                var ws = (int)ReadJson(root, "mcp.wsPort", -1, true);
                var http = (int)ReadJson(root, "mcp.httpPort", -1, true);
                UPilotPortRegistry.ValidatePorts(ws, http);
                if (endpointsSubmitted)
                {
                    if (!_storage.PortAvailable(ws) || !_storage.PortAvailable(http)) throw new IOException("HTTP 或 WS 端口当前不可绑定，请确认端口。 ");
                }
                var candidateJson = UPilotUserSettings.SerializeDocument(root);
                UPilotProjectConfig.Parse(candidateJson);
                void WriteProject() => _storage.WriteDocument(_storage.ConfigPath, candidateJson);
                void VerifyProject()
                {
                    var actual = UPilotUserSettings.ReadDocument(_storage.ConfigPath, requireExisting: true);
                    if (removedMaintenance && UPilotUserSettings.FindProperty(actual, "aiServiceMaintenance") != null)
                        throw new IOException("旧服务维护配置清理未得到验证。");
                    foreach (var name in fields)
                        if ((!bindPython || name != "pythonPath") &&
                            !Equals(ReadJson(actual, JsonPaths[name], Value(name), true), Value(name)))
                            throw new IOException("项目设置回读不匹配：" + name);
                    if (bindPython && UPilotProjectConfig.RemoveLegacyPythonFields(actual).Any())
                        throw new IOException("旧 Python 项目字段清理未得到验证。");
                    if (fields.Contains("serverExePath") && (string)ReadJson(actual, "runtime.serverVersion", "", true) != "")
                        throw new IOException("Server EXE 版本清除未得到验证。");
                    _storage.VerifiedProjectJson = UPilotUserSettings.SerializeDocument(actual);
                }
                if (bindPython)
                {
                    UPilotPythonRuntimeSettings.CommitBinding((string)Value("pythonPath"),
                        verifiedPython.DependencyLockSha256, WriteProject, VerifyProject);
                }
                else
                {
                    WriteProject();
                    VerifyProject();
                }
            }
            foreach (var name in fields) { _unconfirmed.Remove(name); _pendingApply[name] = Value(name); }
        }

        private string[] PreferenceKeys(string name)
        {
            switch (name)
            {
                case "autoStart": return new[] { UPilotPreferences.McpAutoStartKey, UPilotPreferences.BridgeEnabledKey };
                case "debugWireLogs": return new[] { UPilotPreferences.DebugWireLogsKey };
                case "entityIdLogs": return new[] { UPilotPreferences.EntityIdLogsKey };
                case "pythonEntryPath": return new[] { UPilotPreferences.McpPythonEntryKey };
                case "skippedReleaseReminderVersion": return new[] { UPilotUpdateService.SkippedReleaseReminderVersionPreferenceKey };
                default: throw new ArgumentException("未知项目偏好：" + name, nameof(name));
            }
        }

        private object ReadPreference(string name, object fallback, bool strict)
        {
            var keys = PreferenceKeys(name);
            object result = null;
            foreach (var key in keys)
            {
                var value = ReadPreferenceKey(key, fallback, strict);
                if (value == null || value.GetType() != fallback.GetType()) throw new IOException("项目偏好类型不匹配：" + name);
                if (strict && result != null && !Equals(result, value)) throw new IOException("项目偏好关联键不匹配：" + name);
                result = result is bool boolean ? boolean && (bool)value : value;
            }
            if (!strict && name == "pythonEntryPath")
            {
                var entry = (string)Normalize(result);
                var current = UPilotPackageIdentity.PythonEntry;
                var resolved = UPilotMcpServerManager.ResolvePythonEntryPreference(entry, null,
                    UPilotProjectConfig.ProjectRoot, current, out var inferredManaged);
                var marker = PreferenceKeys(name)[0] + ".Managed";
                if (!_storage.HasPreference(marker)) return resolved;
                var value = ReadPreferenceKey(marker, inferredManaged, false);
                if (!(value is bool managed)) throw new IOException("Python 入口托管标记类型不匹配。");
                return UPilotMcpServerManager.ResolvePythonEntryPreference(entry, managed,
                    UPilotProjectConfig.ProjectRoot, current, out _);
            }
            return Normalize(result);
        }

        private object ReadPreferenceKey(string key, object fallback, bool strict)
        {
            if (!strict) return _storage.ReadPreference(key, fallback);
            if (!_storage.HasPreference(key)) throw new IOException("保存后缺少项目偏好：" + key);
            // EditorPrefs returns its fallback for an incompatible stored type. Two different
            // sentinels distinguish that fallback from an actual, explicitly saved value.
            object first = fallback is bool ? false : fallback is int ? (object)int.MinValue : "UPilot.ProjectSettings.Readback.A";
            object second = fallback is bool ? true : fallback is int ? (object)int.MaxValue : "UPilot.ProjectSettings.Readback.B";
            var left = _storage.ReadPreference(key, first);
            var right = _storage.ReadPreference(key, second);
            if (left == null || left.GetType() != fallback.GetType() || !Equals(left, right))
                throw new IOException("项目偏好类型无法确认：" + key);
            return left;
        }

        private void SavePreferences(HashSet<string> fields)
        {
            foreach (var name in fields) { _unconfirmed.Add(name); _pendingApply.Remove(name); }
            foreach (var name in fields)
            {
                var value = Value(name);
                foreach (var key in PreferenceKeys(name)) _storage.WritePreference(key, value);
                if (name == "pythonEntryPath")
                    _storage.WritePreference(UPilotPreferences.McpPythonEntryKey + ".Managed", LifecycleIdentity.SamePath((string)value, UPilotPackageIdentity.PythonEntry));
            }
            foreach (var name in fields)
            {
                var value = Value(name);
                if (!Equals(ReadPreference(name, value, true), value)) throw new IOException("项目偏好回读不匹配：" + name);
                if (name == "pythonEntryPath")
                {
                    var key = UPilotPreferences.McpPythonEntryKey + ".Managed";
                    var expected = LifecycleIdentity.SamePath((string)value, UPilotPackageIdentity.PythonEntry);
                    if (!Equals(ReadPreferenceKey(key, expected, true), expected))
                        throw new IOException("Python 入口受管标记回读不匹配。");
                }
            }
            foreach (var name in fields) { _unconfirmed.Remove(name); _pendingApply[name] = Value(name); }
        }

        private void ApplyAndConfirm(HashSet<string> fields)
        {
            var candidate = new UPilotProjectSettingsValues();
            foreach (var field in Fields) field.SetValue(candidate, Value(field.Name));
            _storage.ApplyVerified(candidate, fields);
            foreach (var name in fields)
            {
                _baseline[name] = Value(name);
                if (Equals(DraftValue(name), Value(name))) Field(name).SetValue(Values, Value(name));
                _pendingApply.Remove(name);
                _unconfirmed.Remove(name);
            }
            if (EndpointFields.All(fields.Contains)) _endpointsConfirmed = false;
        }

        private static object ReadJson(XElement root, string path, object fallback, bool strict)
        {
            var parts = path.Split('.');
            var section = UPilotUserSettings.FindProperty(root, parts[0]);
            if (section == null) { if (strict) throw new IOException("保存后缺少设置组：" + parts[0]); return fallback; }
            if ((string)section.Attribute("type") != "object") throw new InvalidDataException("项目设置组类型错误：" + parts[0]);
            var field = UPilotUserSettings.FindProperty(section, parts[1]);
            if (field == null) { if (strict) throw new IOException("保存后缺少设置：" + path); return fallback; }
            if (fallback is int) return checked((int)UPilotUserSettings.ReadInteger(field, path));
            if ((string)field.Attribute("type") != "string") throw new InvalidDataException("项目设置必须是字符串：" + path);
            if (fallback is UPilotServerRuntimeMode)
            {
                if (field.Value == "python") return UPilotServerRuntimeMode.Python;
                if (field.Value == "exe") return UPilotServerRuntimeMode.StandaloneExe;
                throw new InvalidDataException("未知服务运行方式。");
            }
            return path == "outputs.logLevel" ? UPilotOutputsConfig.RequireLogLevel(field.Value) : field.Value;
        }

        private static void SetJson(XElement root, string path, object value)
        {
            var parts = path.Split('.');
            var section = UPilotUserSettings.FindProperty(root, parts[0]);
            if (section == null)
            {
                UPilotUserSettings.SetProperty(root, parts[0], new XElement("item", new XAttribute("type", "object")));
                section = UPilotUserSettings.FindProperty(root, parts[0]);
            }
            if ((string)section.Attribute("type") != "object") throw new InvalidDataException("项目设置组类型错误：" + parts[0]);
            UPilotUserSettings.FindProperty(section, parts[1]);
            var text = value is UPilotServerRuntimeMode mode ? mode == UPilotServerRuntimeMode.Python ? "python" : "exe" : value as string;
            UPilotUserSettings.SetProperty(section, parts[1], value is int number ? UPilotUserSettings.Number(number) :
                new XElement("item", new XAttribute("type", "string"), text ?? ""));
        }

        private void Report(string operation, string field, Exception error) =>
            Logger.ReportFailure("SETTINGS", $"[UPilotProjectSettings] operation={operation}; path={_storage.ConfigPath}; field={field}", error);
    }
}
