// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class MaterialCreateMessage   { public MaterialCreatePayload payload; }
    [Serializable] public class MaterialCreatePayload   { public string materialPath = ""; public string shaderName = "Standard"; }

    [Serializable] public class MaterialModifyMessage   { public MaterialModifyPayload payload; }
    [Serializable] public class MaterialModifyPayload   { public string materialPath = ""; public string properties = ""; }

    [Serializable] public class MaterialAssignMessage   { public MaterialAssignPayload payload; }
    [Serializable] public class MaterialAssignPayload   { public ulong targetGameObjectId; public string materialPath = ""; public int materialIndex; }

    [Serializable]
    public class MaterialAssignResultPayload
    {
        public ulong targetGameObjectId, rendererId;
        public int materialIndex;
        public string materialPath, materialGuid;
        public bool verified, changed;
    }

    [Serializable] public class MaterialGetMessage      { public MaterialGetPayload payload; }
    [Serializable] public class MaterialGetPayload      { public string materialPath = ""; }

    [Serializable]
    public class MaterialInfoPayload
    {
        public string materialPath;
        public string shaderName;
        public bool shaderAvailable;
        public ulong  instanceId;
        public List<MaterialPropertyInfoPayload> properties = new List<MaterialPropertyInfoPayload>();
    }

    [Serializable]
    public class MaterialPropertyInfoPayload
    {
        public string name;
        public string type;   // Float, Color, Vector, Texture, Int
        public string value;
    }

    [Serializable]
    public class MaterialCreateResultPayload
    {
        public string materialPath;
        public ulong  instanceId;
        public string shaderName;
    }

    [Serializable]
    public class ShaderListResultPayload
    {
        public List<string> shaders = new List<string>();
    }

    [Serializable] public class ShaderInspectMessage { public ShaderInspectPayload payload; }
    [Serializable] public class ShaderInspectPayload { public string assetPath = ""; public bool includeWarnings = true; }

    [Serializable]
    public class ShaderDiagnosticMessagePayload
    {
        public string severity;
        public string message;
        public int line;
        public string platform;
        public string file;
    }

    [Serializable]
    public class ShaderDiagnosticResultPayload
    {
        public string assetPath;
        public string shaderName;
        public ulong instanceId;
        public bool imported;
        public bool supported;
        public int propertyCount;
        public bool messagesAvailable;
        public bool messagesReadComplete;
        public int messageCount;
        public int errorCount;
        public int warningCount;
        public List<string> dependencies = new List<string>();
        public List<ShaderDiagnosticMessagePayload> messages = new List<ShaderDiagnosticMessagePayload>();
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotMaterialService
    {
        private readonly UPilotBridge _bridge;

        public UPilotMaterialService(UPilotBridge bridge) { _bridge = bridge; }

        public void RegisterCommands()
        {
            _bridge.Router.Register("material.create",  HandleCreateAsync);
            _bridge.Router.Register("material.modify",  HandleModifyAsync);
            _bridge.Router.Register("material.assign",  HandleAssignAsync);
            _bridge.Router.Register("material.get",     HandleGetAsync);
            _bridge.Router.Register("shader.list",      HandleShaderListAsync);
            _bridge.Router.Register("shader.inspect",   HandleShaderInspectAsync);
            _bridge.Router.Register("shader.checkErrors", HandleShaderCheckErrorsAsync);
        }

        private Task HandleShaderInspectAsync(string id, string json, CancellationToken token)
        {
            return HandleShaderDiagnosticsAsync(id, json, token, "shader.inspect", includeMessages: true);
        }

        private Task HandleShaderCheckErrorsAsync(string id, string json, CancellationToken token)
        {
            return HandleShaderDiagnosticsAsync(id, json, token, "shader.checkErrors", includeMessages: true);
        }

        private async Task HandleShaderDiagnosticsAsync(string id, string json, CancellationToken token, string command, bool includeMessages)
        {
            var msg = JsonUtility.FromJson<ShaderInspectMessage>(json);
            var p = msg?.payload ?? new ShaderInspectPayload();
            if (string.IsNullOrWhiteSpace(p.assetPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "assetPath is required.", token, command);
                return;
            }

            var tcs = new TaskCompletionSource<ShaderDiagnosticResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.SetResult(InspectShader(p, includeMessages));
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try { await _bridge.SendResultAsync(id, command, await tcs.Task, token); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "SHADER_DIAGNOSTICS_FAILED", ex.Message, token, command, errorDetail: null, exception: ex); }
        }

        internal static void ReadShaderMessages(Shader shader, bool includeWarnings, ShaderDiagnosticResultPayload result)
        {
            var method = typeof(ShaderUtil).GetMethod("GetShaderMessages", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Shader) }, null);
            result.messagesAvailable = method != null;
            result.messagesReadComplete = false;
            var values = method?.Invoke(null, new object[] { shader }) as IEnumerable;
            if (values == null) return;
            bool complete = true;
            foreach (var value in values)
            {
                string severity = ReadMember(value, "severity");
                if (string.IsNullOrEmpty(severity)) complete = false;
                bool warning = severity.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0;
                bool error = severity.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!warning && !error && !string.Equals(severity, "Info", StringComparison.OrdinalIgnoreCase)) complete = false;
                if (warning) result.warningCount++;
                if (error) result.errorCount++;
                if (!includeWarnings && warning) continue;
                result.messages.Add(new ShaderDiagnosticMessagePayload
                {
                    severity = severity,
                    message = ReadMember(value, "message"),
                    line = ReadIntMember(value, "line"),
                    platform = ReadMember(value, "platform"),
                    file = ReadMember(value, "file"),
                });
            }
            result.messageCount = result.messages.Count;
            result.messagesReadComplete = complete;
        }

        private static string ReadMember(object value, string name)
        {
            if (value == null) return string.Empty;
            var type = value.GetType();
            object member = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value)
                ?? type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value);
            return Convert.ToString(member) ?? string.Empty;
        }

        private static int ReadIntMember(object value, string name)
        {
            return int.TryParse(ReadMember(value, name), out int parsed) ? parsed : 0;
        }

        // ── material.create ─────────────────────────────────────────────────────

        private async Task HandleCreateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<MaterialCreateMessage>(json);
            var p   = msg?.payload ?? new MaterialCreatePayload();

            if (string.IsNullOrEmpty(p.materialPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "materialPath is required.", token, "material.create");
                return;
            }

            var tcs = new TaskCompletionSource<MaterialCreateResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var mat = CreateMaterial(p);
                    tcs.SetResult(new MaterialCreateResultPayload
                    {
                        materialPath = p.materialPath,
                        instanceId = UPilotEntityIds.ToWireId(mat),
                        shaderName = mat.shader.name,
                    });
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "material.create", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MATERIAL_CREATE_FAILED", ex.Message, token, "material.create", errorDetail: null, exception: ex);
            }
        }

        // ── material.modify ─────────────────────────────────────────────────────

        private async Task HandleModifyAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<MaterialModifyMessage>(json);
            var p   = msg?.payload ?? new MaterialModifyPayload();

            if (string.IsNullOrEmpty(p.materialPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "materialPath is required.", token, "material.modify");
                return;
            }

            var tcs = new TaskCompletionSource<bool>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var mat = AssetDatabase.LoadAssetAtPath<Material>(p.materialPath);
                    if (mat == null)
                    {
                        tcs.SetException(new Exception($"Material not found at: {p.materialPath}"));
                        return;
                    }

                    // Parse properties JSON
                    if (!string.IsNullOrEmpty(p.properties))
                    {
                        var props = UPilotComponentService.ParseSimpleJson(p.properties);
                        foreach (var kv in props)
                        {
                            ApplyMaterialProperty(mat, kv.Key, kv.Value);
                        }
                    }

                    EditorUtility.SetDirty(mat);
                    AssetDatabase.SaveAssets();
                    tcs.SetResult(true);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await tcs.Task;
                await _bridge.SendResultAsync(id, "material.modify", new GenericOkPayload { status = "ok" }, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MATERIAL_MODIFY_FAILED", ex.Message, token, "material.modify", errorDetail: null, exception: ex);
            }
        }

        // ── material.assign ─────────────────────────────────────────────────────

        private async Task HandleAssignAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<MaterialAssignMessage>(json);
            var p   = msg?.payload ?? new MaterialAssignPayload();

            if (p.targetGameObjectId == 0 || string.IsNullOrEmpty(p.materialPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "targetGameObjectId and materialPath are required.", token, "material.assign");
                return;
            }

            var tcs = new TaskCompletionSource<bool>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    AssignMaterial(p);
                    tcs.SetResult(true);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await tcs.Task;
                await _bridge.SendResultAsync(id, "material.assign", new GenericOkPayload { status = "ok" }, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MATERIAL_ASSIGN_FAILED", ex.Message, token, "material.assign", errorDetail: null, exception: ex);
            }
        }

        // ── material.get ────────────────────────────────────────────────────────

        private async Task HandleGetAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<MaterialGetMessage>(json);
            var p   = msg?.payload ?? new MaterialGetPayload();

            if (string.IsNullOrEmpty(p.materialPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "materialPath is required.", token, "material.get");
                return;
            }

            var tcs = new TaskCompletionSource<MaterialInfoPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.SetResult(ReadMaterial(p.materialPath));
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "material.get", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MATERIAL_GET_FAILED", ex.Message, token, "material.get", errorDetail: null, exception: ex);
            }
        }

        // ── shader.list ─────────────────────────────────────────────────────────

        private async Task HandleShaderListAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<ShaderListResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = new ShaderListResultPayload();

                    // Get all shader names available in the project
                    var shaderInfo = ShaderUtil.GetAllShaderInfo();
                    foreach (var si in shaderInfo)
                    {
                        if (!string.IsNullOrEmpty(si.name) && !si.name.StartsWith("Hidden/"))
                            result.shaders.Add(si.name);
                    }

                    tcs.SetResult(result);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "shader.list", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SHADER_LIST_FAILED", ex.Message, token, "shader.list", errorDetail: null, exception: ex);
            }
        }


        internal static Material CreateMaterial(MaterialCreatePayload p, bool strict = false, Action beforeMutation = null) => CreateMaterialCommitted(p, strict, beforeMutation, null);
        internal static Material CreateMaterialCommitted(MaterialCreatePayload p, bool strict, Action beforeMutation, Action guard, Action<UnityEngine.Object> onCreated = null)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            if (strict)
            {
                UPilotAssetService.ValidateStepAssetPath(p.materialPath);
                if (!p.materialPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Material creation requires an Assets/*.mat path.");
                if (string.IsNullOrWhiteSpace(p.shaderName))
                    throw new ArgumentException("An explicit shaderName is required.");
                if (UPilotAssetService.ReadStepAsset(p.materialPath, true) != null)
                    throw new InvalidOperationException("The destination material already exists.");
                string parent = p.materialPath.Substring(0, p.materialPath.LastIndexOf('/'));
                if (!AssetDatabase.IsValidFolder(parent))
                    throw new InvalidOperationException("The material destination parent must already exist.");
            }
            var shader = Shader.Find(p.shaderName);
            if (shader == null) throw new InvalidOperationException("Shader not found: " + p.shaderName);
            beforeMutation?.Invoke();
            guard?.Invoke(); var mat = new Material(shader); onCreated?.Invoke(mat);
            guard?.Invoke(); AssetDatabase.CreateAsset(mat, p.materialPath);
            guard?.Invoke();
            if (strict) AssetDatabase.SaveAssetIfDirty(mat); else AssetDatabase.SaveAssets();
            if (strict)
            {
                var actual = AssetDatabase.LoadAssetAtPath<Material>(p.materialPath);
                if (actual == null || actual != mat || actual.shader != shader
                    || string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(p.materialPath, AssetPathToGUIDOptions.OnlyExistingAssets)))
                    throw new InvalidOperationException("The created material identity or shader could not be verified.");
            }
            return mat;
        }

        internal static MaterialAssignResultPayload AssignMaterial(MaterialAssignPayload p, bool strict = false) => AssignMaterialCommitted(p, strict, null);
        internal static MaterialAssignResultPayload AssignMaterialCommitted(MaterialAssignPayload p, bool strict, Action guard)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            if (strict) UPilotAssetService.ReadStepAsset(p.materialPath);
            var go = UPilotEntityIds.GameObjectFromWireId(p.targetGameObjectId);
            if (go == null) throw new InvalidOperationException("GameObject not found: " + p.targetGameObjectId);
            var renderers = go.GetComponents<Renderer>();
            if (renderers.Length == 0) throw new InvalidOperationException("No Renderer component on: " + go.name);
            if (strict && renderers.Length != 1)
                throw new InvalidOperationException("Material assignment requires exactly one Renderer.");
            var renderer = renderers[0];
            var mat = AssetDatabase.LoadAssetAtPath<Material>(p.materialPath);
            if (mat == null) throw new InvalidOperationException("Material not found at: " + p.materialPath);
            var mats = renderer.sharedMaterials;
            if (p.materialIndex < 0 || p.materialIndex >= mats.Length)
                throw new ArgumentException("Material index is outside the existing Renderer slots.");
            bool changed = mats[p.materialIndex] != mat;
            if (!strict || changed)
            {
                guard?.Invoke(); Undo.RecordObject(renderer, "Assign Material");
                mats[p.materialIndex] = mat;
                guard?.Invoke(); renderer.sharedMaterials = mats;
            }
            var observed = renderer.sharedMaterials;
            bool verified = observed.Length == mats.Length && observed[p.materialIndex] == mat;
            if (strict && !verified) throw new InvalidOperationException("Material assignment readback did not match.");
            return new MaterialAssignResultPayload
            {
                targetGameObjectId = p.targetGameObjectId, rendererId = UPilotEntityIds.ToWireId(renderer),
                materialIndex = p.materialIndex, materialPath = p.materialPath,
                materialGuid = AssetDatabase.AssetPathToGUID(p.materialPath), changed = changed, verified = verified,
            };
        }

        internal static MaterialInfoPayload ReadMaterial(string materialPath)
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            if (mat == null)
            {
                throw new InvalidOperationException($"Material not found at: {materialPath}");
            }

            var info = new MaterialInfoPayload
            {
                materialPath = materialPath,
                shaderName   = mat.shader != null ? mat.shader.name : "Unknown",
                shaderAvailable = mat.shader != null,
                instanceId   = UPilotEntityIds.ToWireId(mat),
            };

            // Read shader properties
            if (mat.shader != null)
            {
                int propCount = mat.shader.GetPropertyCount();
                for (int i = 0; i < propCount; i++)
                {
                    string propName = mat.shader.GetPropertyName(i);
                    var propType = mat.shader.GetPropertyType(i);
                    string typeStr;
                    string valueStr;

                    switch (propType)
                    {
                        case ShaderPropertyType.Color:
                            typeStr  = "Color";
                            var c = mat.GetColor(propName);
                            valueStr = $"({c.r},{c.g},{c.b},{c.a})";
                            break;
                        case ShaderPropertyType.Vector:
                            typeStr  = "Vector";
                            var v = mat.GetVector(propName);
                            valueStr = $"({v.x},{v.y},{v.z},{v.w})";
                            break;
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range:
                            typeStr  = "Float";
                            valueStr = mat.GetFloat(propName).ToString("G");
                            break;
                        case ShaderPropertyType.Texture:
                            typeStr = "Texture";
                            var tex = mat.GetTexture(propName);
                            valueStr = tex != null ? AssetDatabase.GetAssetPath(tex) : "";
                            break;
                        default:
                            typeStr  = propType.ToString();
                            valueStr = "";
                            break;
                    }

                    info.properties.Add(new MaterialPropertyInfoPayload
                    {
                        name  = propName,
                        type  = typeStr,
                        value = valueStr,
                    });
                }
            }

            return info;
        }

        internal static ShaderDiagnosticResultPayload InspectShader(ShaderInspectPayload p, bool includeMessages = true)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.assetPath))
                throw new ArgumentException("assetPath is required.");
            string path = p.assetPath.Replace('\\', '/');
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null) throw new InvalidOperationException($"Shader asset not found: {path}");
            var result = new ShaderDiagnosticResultPayload
            {
                assetPath = path,
                shaderName = shader.name,
                instanceId = UPilotEntityIds.ToWireId(shader),
                imported = AssetImporter.GetAtPath(path) != null,
                supported = shader.isSupported,
                propertyCount = shader.GetPropertyCount(),
                dependencies = AssetDatabase.GetDependencies(path, false).Where(item => !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToList(),
            };
            if (includeMessages) ReadShaderMessages(shader, p.includeWarnings, result);
            return result;
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

        private static void ApplyMaterialProperty(Material mat, string propName, string value)
        {
            if (!mat.HasProperty(propName)) return;

            // Try to detect property type
            int propIdx = -1;
            for (int i = 0; i < mat.shader.GetPropertyCount(); i++)
            {
                if (mat.shader.GetPropertyName(i) == propName)
                {
                    propIdx = i;
                    break;
                }
            }

            if (propIdx < 0) return;

            var propType = mat.shader.GetPropertyType(propIdx);
            switch (propType)
            {
                case ShaderPropertyType.Color:
                    if (TryParseColor(value, out var color))
                        mat.SetColor(propName, color);
                    break;
                case ShaderPropertyType.Vector:
                    if (TryParseVector4(value, out var vec))
                        mat.SetVector(propName, vec);
                    break;
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out float f))
                        mat.SetFloat(propName, f);
                    break;
                case ShaderPropertyType.Texture:
                    var tex = AssetDatabase.LoadAssetAtPath<Texture>(value);
                    mat.SetTexture(propName, tex); // null clears it
                    break;
            }
        }

        private static bool TryParseColor(string s, out Color color)
        {
            color = Color.white;
            s = s.Trim().Trim('(', ')');
            var parts = s.Split(',');
            if (parts.Length < 3) return false;
            if (!float.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out float r)) return false;
            if (!float.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out float g)) return false;
            if (!float.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out float b)) return false;
            float a = 1f;
            if (parts.Length >= 4)
                float.TryParse(parts[3].Trim(), System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out a);
            color = new Color(r, g, b, a);
            return true;
        }

        private static bool TryParseVector4(string s, out Vector4 vec)
        {
            vec = Vector4.zero;
            s = s.Trim().Trim('(', ')');
            var parts = s.Split(',');
            if (parts.Length < 2) return false;
            float x = 0, y = 0, z = 0, w = 0;
            if (parts.Length > 0) float.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float,
                                                 System.Globalization.CultureInfo.InvariantCulture, out x);
            if (parts.Length > 1) float.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float,
                                                 System.Globalization.CultureInfo.InvariantCulture, out y);
            if (parts.Length > 2) float.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Float,
                                                 System.Globalization.CultureInfo.InvariantCulture, out z);
            if (parts.Length > 3) float.TryParse(parts[3].Trim(), System.Globalization.NumberStyles.Float,
                                                 System.Globalization.CultureInfo.InvariantCulture, out w);
            vec = new Vector4(x, y, z, w);
            return true;
        }
    }
}
