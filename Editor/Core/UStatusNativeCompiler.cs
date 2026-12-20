// SPDX-License-Identifier: MIT
using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Read-only Unity observations, sampled only by UStatusService on the Editor thread.
    // Unity exposes these facts in EditorCompilationInterface (UnityCsReference); no requests or effects.
    internal static class UStatusNativeCompiler
    {
        internal readonly struct Facts
        {
            internal readonly bool Available, Requested, Running, CompiledSinceReload;
            internal Facts(bool requested, bool running, bool compiledSinceReload)
            { Available = true; Requested = requested; Running = running; CompiledSinceReload = compiledSinceReload; }
        }

        private static readonly Func<bool> Requested = Bind("IsCompilationPending");
        private static readonly Func<bool> Running = Bind("IsCompilationInProgress");
        private static readonly Func<bool> Compiled = Bind("HaveScriptsForEditorBeenCompiledSinceLastDomainReload");
        private static bool _warned;
        private static Func<bool> Bind(string name)
        {
            try
            {
                var type = typeof(EditorApplication).Assembly.GetType("UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface");
                var method = type?.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                return method?.ReturnType == typeof(bool) ? (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), method) : null;
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("USTATUS", "绑定 Unity 编译观测接口失败; method=" + name, ex);
                return null;
            }
        }

        internal static Facts Read()
        {
            if (Requested == null || Running == null || Compiled == null)
            {
                if (!_warned) Logger.ReportWarning("COMPILE", "[UPilot][USTATUS] Unity 编译细分接口不可用；使用原生编译标志及程序集事件，不推断延期原因。");
                _warned = true;
                return default;
            }
            try { return new Facts(Requested(), Running(), Compiled()); }
            catch (Exception ex)
            {
                Logger.ReportFailure("USTATUS", "读取 Unity 编译细分事实失败", ex, fingerprint: "native_compiler_facts");
                return default;
            }
        }
    }
}
