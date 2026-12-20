using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Manual test-project client. All admission, execution, deadlines and reporting belong to FlowClient/Core.</summary>
    [InitializeOnLoad]
    public static class FlowYamlExpansionSmoke
    {
        private static Task _task;
        private static string _state = "{}", _error = "";
        static FlowYamlExpansionSmoke() => UPilotStatusWindow.DrawFlowYamlExpansionSmoke = DrawGui;
        private static void DrawGui()
        {
            bool running = _task != null && !_task.IsCompleted;
            using (new EditorGUI.DisabledScope(running))
                if (GUILayout.Button("Run YAML Expansion Smoke")) Start();
            EditorGUILayout.HelpBox(running ? "YAML 冒烟测试运行中；在 Flow Runner 查看原始任务进度和报告。"
                : _error.Length > 0 ? "YAML 冒烟测试调用失败：" + _error
                : _task == null ? "点击后提交完整测试计划；此操作会实际执行测试。"
                : "本次调用已结束；请在 Flow Runner 核对测试结果、清理和报告。",
                _error.Length > 0 ? MessageType.Error : MessageType.Info);
        }
        public static string Start()
        {
            if (_task != null && !_task.IsCompleted) throw new InvalidOperationException("The original smoke invocation is still being observed.");
            _state = "{}"; _error = ""; _task = RunAsync();
            return "{\"submitted\":true,\"stateIsCoreProjection\":true}";
        }
        public static string Status() => string.IsNullOrEmpty(_error) ? _state : "{\"clientError\":" + FlowValue.String(_error).valueJson + ",\"originalState\":" + _state + "}";
        private static async Task RunAsync()
        {
            try
            {
                string path = FlowSourcePaths.Capture().Resolve("Packages/io.github.codingriver.upilot.tests/Tests/Flow/Suites/NativeSmoke.flow.yaml");
                string request = await Task.Run(() => {
                    byte[] raw = File.ReadAllBytes(path); using var sha = SHA256.Create();
                    string hash = string.Concat(sha.ComputeHash(raw).Select(b => b.ToString("x2")));
                    return new FlowYamlCodec().SerializeJsonCompatible(new Dictionary<string, object> {
                        ["contract"] = "upilot.flow.yaml-import/3", ["sourceFormat"] = "native-yaml", ["source"] = new Dictionary<string, object> {
                            ["sourcePath"] = path, ["rawBase64"] = Convert.ToBase64String(raw), ["expectedSha256"] = hash } });
                });
                _state = await FlowClient.RunFlowYamlPlanJsonAsync(request, stateObserved: value => _state = value);
                var result = FlowStepJsonCodec.ParseObject(_state);
                bool verified = FlowCapabilityJson.Boolean(result, "terminal") && FlowCapabilityJson.Boolean(result, "cleanupSucceeded");
                string status = FlowCapabilityJson.String(result, "status");
                if (!verified || status != "Succeeded" && status != "SucceededWithWarnings")
                    Debug.LogError("Flow YAML smoke requires review: " + _state);
                else Debug.Log("Flow YAML smoke completed; inspect the original Flow report and expected-failure/cleanup/evidence dimensions. " + _state);
            }
            catch (Exception error) { _error = error.Message; Debug.LogException(error); }
        }
    }
}
