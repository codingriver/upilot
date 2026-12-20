// SPDX-License-Identifier: MIT
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotRuntimeToolObservation
    {
        public string version;
        public string path;
        public string baseInterpreterPath;
        public string virtualEnvironment;
        public PythonEnvironmentSource source;
        public UvPythonInstallation[] uvPythonInstallations;
        public bool uvPythonListComplete;
        public long observedAtUtcMs;
    }

    // Local display history only. The current interpreter still belongs to the verified Bridge receipt.
    internal static class UPilotRuntimeToolHistory
    {
        internal static string PythonKey => UPilotPreferences.ProjectKey("upilot.RuntimeDetails.Python");
        internal static string UvKey => UPilotPreferences.ProjectKey("upilot.RuntimeDetails.Uv");

        private static string _loadedProject;
        private static UPilotRuntimeToolObservation _lastPython;
        private static UPilotRuntimeToolObservation _lastUv;

        internal static UPilotRuntimeToolObservation LastPython { get { LoadProject(); return _lastPython; } }
        internal static UPilotRuntimeToolObservation LastUv { get { LoadProject(); return _lastUv; } }

        internal static UPilotRuntimeToolObservation FromServerHello(HelloAckPayload hello)
        {
            if (hello == null || !Version.TryParse(hello.python_version, out _) || !IsAbsolute(hello.python_executable))
                return null;
            return new UPilotRuntimeToolObservation {
                version = hello.python_version,
                path = hello.python_executable,
                baseInterpreterPath = IsAbsolute(hello.python_base_executable) ? hello.python_base_executable
                    : string.IsNullOrEmpty(hello.python_venv_path) ? hello.python_executable : "",
                virtualEnvironment = IsAbsolute(hello.python_venv_path) ? hello.python_venv_path : "",
                observedAtUtcMs = hello.server_started_at_ms,
            };
        }

        internal static void RememberPython(UPilotRuntimeToolObservation python)
        {
            if (python == null) return;
            LoadProject();
            if (_lastPython?.version == python.version && _lastPython.path == python.path &&
                _lastPython.baseInterpreterPath == python.baseInterpreterPath &&
                _lastPython.virtualEnvironment == python.virtualEnvironment &&
                _lastPython.observedAtUtcMs == python.observedAtUtcMs) return;
            _lastPython = python;
            Persist(PythonKey, python);
        }

        internal static void RememberUv(PythonEnvironmentResult result)
        {
            var detected = IsAbsolute(result.UvPath) && !string.IsNullOrWhiteSpace(result.UvVersion);
            var uv = new UPilotRuntimeToolObservation {
                version = detected ? result.UvVersion : "",
                path = detected ? result.UvPath : "",
                source = detected ? result.UvSource : PythonEnvironmentSource.None,
                uvPythonInstallations = result.UvPythonInstallations,
                uvPythonListComplete = result.UvPythonListComplete,
                observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            LoadProject();
            _lastUv = uv;
            Persist(UvKey, uv);
        }

        internal static void Invalidate() => _loadedProject = null;

        private static void LoadProject()
        {
            var project = UPilotPreferences.ProjectSuffix;
            if (_loadedProject == project) return;
            _loadedProject = project;
            _lastPython = Read(PythonKey);
            _lastUv = Read(UvKey);
        }

        private static UPilotRuntimeToolObservation Read(string key)
        {
            try
            {
                var saved = EditorPrefs.GetString(key, "");
                if (string.IsNullOrEmpty(saved)) return null;
                var record = JsonUtility.FromJson<UPilotRuntimeToolObservation>(saved);
                if (record == null || record.observedAtUtcMs <= 0 ||
                    record.observedAtUtcMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
                if (string.IsNullOrEmpty(record.version)) return key == UvKey ? record : null;
                if (!IsAbsolute(record.baseInterpreterPath)) record.baseInterpreterPath = "";
                return IsAbsolute(record.path) ? record : null;
            }
            catch (Exception error)
            {
                Logger.ReportFailure("RUNTIME", "读取 Python 工具历史失败", error);
                return null;
            }
        }

        private static void Persist(string key, UPilotRuntimeToolObservation observation)
        {
            try { EditorPrefs.SetString(key, JsonUtility.ToJson(observation)); }
            catch (Exception error) { Logger.ReportFailure("RUNTIME", "保存 Python 工具历史失败", error); }
        }

        private static bool IsAbsolute(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);
    }
}
