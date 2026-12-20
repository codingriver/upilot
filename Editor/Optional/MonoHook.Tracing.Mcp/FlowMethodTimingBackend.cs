using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    internal sealed partial class FlowTracerMethodTimingBackend : IFlowMethodTimingBackend
    {
        private static readonly string Domain = Guid.NewGuid().ToString("N");

        static FlowTracerMethodTimingBackend()
        {
            if (!AssetDatabase.IsAssetImportWorkerProcess())
                FlowMethodTimingBackend.Register(new FlowTracerMethodTimingBackend());
        }

        public IFlowMethodTimingBinding Prepare(FlowMethodTimingSpec spec)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor || IntPtr.Size != 8 || Type.GetType("Mono.Runtime") == null)
                throw new FlowStepException("FLOW_METHOD_TIMING_BACKEND_UNSUPPORTED", "首版仅支持 Windows x64 Mono Editor。");
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new FlowStepException("FLOW_METHOD_TIMING_MODE", "只支持稳定 EditMode。");
            var projectAssemblies = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .Where(assembly => assembly.sourceFiles.Any(IsProjectAssetScript)).Select(assembly => assembly.name), StringComparer.Ordinal);
            var methods = spec.Methods.Select(method => ResolveMethod(method, projectAssemblies)).ToArray();
            if (methods.Distinct().Count() != methods.Length)
                throw new FlowStepException("FLOW_METHOD_TIMING_DUPLICATE_METHOD", "同一个方法不能绑定多个监控 ID。");
            EditorWindow window = null;
            if (spec.WindowHandle.Length != 0)
            {
                window = UPilotWindowInputRegistry.ResolveHandle(spec.WindowHandle);
                var root = methods[spec.RootIndex];
                if (window == null || root.IsStatic || !root.DeclaringType.IsInstanceOfType(window)
                    || !typeof(EditorWindow).IsAssignableFrom(root.DeclaringType))
                    throw new FlowStepException("FLOW_METHOD_TIMING_WINDOW_MISMATCH", "原窗口句柄已失效或与根方法不匹配。");
            }
            return new Binding(spec, methods, window);
        }

        private static bool IsProjectAssetScript(string source)
        {
            string path = source.Replace('\\', '/');
            return path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(Application.dataPath.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static MethodInfo ResolveMethod(FlowMethodTimingSpec.Method spec, HashSet<string> projectAssemblies)
        {
            var type = ResolveType(spec.TypeName);
            if (!projectAssemblies.Contains(type.Assembly.GetName().Name))
                throw new FlowStepException("FLOW_METHOD_TIMING_TARGET_NOT_PROJECT_SCRIPT", "只允许监控当前项目 Assets 脚本程序集的方法：" + spec.Id);
            var parameters = spec.ParameterTypeNames.Select(ResolveType).ToArray();
            var targets = type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Static | BindingFlags.Instance).Where(method => method.Name == spec.MethodName
                && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters)).ToArray();
            if (targets.Length != 1)
                throw new FlowStepException("FLOW_METHOD_TIMING_METHOD_NOT_UNIQUE", "无法唯一解析方法：" + spec.Id);
            var target = targets[0];
            if (HasTraceHold(target) || UPilotMonoHookFactory.HasReservation(target))
                throw new FlowStepException("FLOW_METHOD_TIMING_HOOK_OCCUPIED", "目标方法已被占用或原 Hook 状态未验证：" + spec.Id);
            if (!UPilotTraceMethodPointBase.Validate(target, out var reason))
                throw new FlowStepException("FLOW_METHOD_TIMING_SIGNATURE_UNSUPPORTED", spec.Id + ": " + reason);
            CheckProxySignature(target, spec.Id);
            return target;
        }

        private static void CheckProxySignature(MethodInfo target, string id)
        {
            var type = target.DeclaringType;
            var parameters = target.GetParameters().Select(p=>p.ParameterType).ToArray();
            if (type.IsGenericType || target.IsDefined(typeof(AsyncStateMachineAttribute),false)
                || target.IsDefined(typeof(IteratorStateMachineAttribute),false)
                || typeof(Task).IsAssignableFrom(target.ReturnType) || typeof(IEnumerator).IsAssignableFrom(target.ReturnType)
                || target.ReturnType == typeof(ValueTask) || target.ReturnType.IsGenericType
                    && target.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>)
                || target.ReturnType.IsByRefLike || parameters.Any(p => p.IsByRefLike)
                || (target.CallingConvention & CallingConventions.VarArgs) != 0)
                throw new FlowStepException("FLOW_METHOD_TIMING_SIGNATURE_UNSUPPORTED", "不支持此方法签名：" + id);
        }

        private static Type ResolveType(string name)
        {
            // Resolve from the current AppDomain only. No assembly load and no wildcard binding.
            int comma = name.IndexOf(',');
            string fullName = (comma < 0 ? name : name.Substring(0, comma)).Trim();
            string assembly = comma < 0 ? null : name.Substring(comma + 1).Trim();
            if (fullName.Length == 0 || fullName.Contains("[") && !fullName.EndsWith("[]", StringComparison.Ordinal))
                throw new FlowStepException("FLOW_METHOD_TIMING_TYPE_UNSUPPORTED", "不支持该类型格式：" + name);
            var matches = AppDomain.CurrentDomain.GetAssemblies().Where(item => !item.IsDynamic
                && (assembly == null || item.GetName().Name == assembly || item.FullName == assembly))
                .Select(item => item.GetType(fullName, false)).Where(type => type != null).Distinct().ToArray();
            if (matches.Length != 1) throw new FlowStepException("FLOW_METHOD_TIMING_TYPE_NOT_UNIQUE", "无法唯一解析已加载类型：" + name);
            return matches[0];
        }

        private sealed class Binding : IFlowMethodTimingBinding
        {
            private readonly FlowMethodTimingSpec _spec;
            private readonly MethodInfo[] _methods;
            private readonly EditorWindow _window;
            public string Identity { get; }
            public int RequiredCount => _methods.Length;

            internal Binding(FlowMethodTimingSpec spec, MethodInfo[] methods, EditorWindow window)
            {
                _spec = spec; _methods = methods; _window = window;
                Identity = Domain + "|" + spec.WindowHandle + "|" + string.Join("|", methods.Select(m => m.Module.ModuleVersionId + ":" + m.MetadataToken));
            }

            public IFlowMethodTimingLease Reserve(string runId, string resourceId) => new Lease(runId, resourceId, _spec, _methods, _window);
        }

        private sealed class Lease : IFlowMethodTimingLease
        {
            private struct Frame { internal int Row, Method; internal bool Root; internal long Started; }
            private struct Sample { internal int EventType; internal long Started, Ended; }
            private const int NoFrame = -1, Suppressed = -2, ForeignThread = -3;
            private readonly string _runId, _resourceId;
            private readonly FlowMethodTimingSpec _spec;
            private readonly MethodInfo[] _methods;
            private readonly EditorWindow _window;
            private readonly bool _isWindowGui;
            private readonly IUPilotMonoHookHandle[] _handles;
            private readonly FlowMethodTimingProxy[] _proxies;
            private readonly Frame[] _stack = new Frame[128];
            private readonly Sample[] _samples;
            private readonly long[] _ticks;
            private readonly int[] _calls, _exceptions;
            private readonly int _mainThread = Thread.CurrentThread.ManagedThreadId;
            private int _depth, _suppressed, _count, _foreignActive, _foreignHits, _observeErrors;
            private long _dropped;
            private volatile bool _enabled;
            private Exception _releaseError;
            private bool _released, _installUncertain, _interrupted, _modeSubscribed;
            private long _captureStart, _captureEnd;
            public int InstalledMethodCount { get; private set; }

            internal Lease(string runId, string resourceId, FlowMethodTimingSpec spec, MethodInfo[] methods, EditorWindow window)
            {
                _runId = runId; _resourceId = resourceId; _spec = spec; _methods = methods; _window = window;
                _isWindowGui = !ReferenceEquals(window, null) && methods[spec.RootIndex].Name == "OnGUI";
                _handles = new IUPilotMonoHookHandle[methods.Length];
                _proxies = new FlowMethodTimingProxy[methods.Length];
                _samples = new Sample[spec.MaxSamples];
                _ticks = new long[spec.MaxSamples * methods.Length];
                _calls = new int[_ticks.Length]; _exceptions = new int[_ticks.Length];
            }

            public void Install(Action checkOriginalOwner)
            {
                var factory = new UPilotMonoHookFactory();
                FlowProbeOwnership.Acquire(() =>
                {
                    for (int i = 0; i < _methods.Length; i++)
                    {
                        checkOriginalOwner();
                        var method = _methods[i];
                        if (HasTraceHold(method) || UPilotMonoHookFactory.HasReservation(method))
                            throw new FlowStepException("FLOW_METHOD_TIMING_HOOK_OCCUPIED", "目标在安装前已被占用：" + _spec.Methods[i].Id);
                        if (_spec.CountOnly) SessionState.SetString(HoldKey(method),_resourceId);
                        int index = i;
                        var proxy = FlowMethodTimingProxy.Bind(method, receiver => Enter(index, receiver), Exit);
                        _proxies[i] = proxy;
                        try { _handles[i] = factory.Install(method, proxy.Replacement, proxy.Original, _resourceId); }
                        catch { _installUncertain |= UPilotMonoHookFactory.HasReservation(method); throw; }
                        if (!_handles[i].IsInstalled) throw new InvalidOperationException("原句柄未确认已安装。");
                        InstalledMethodCount++;
                    }
                    checkOriginalOwner();
                    EditorApplication.playModeStateChanged += OnPlayModeChange;
                    _modeSubscribed = true;
                    _captureStart = Stopwatch.GetTimestamp();
                    _enabled = true;
                }, Release, (original, cleanup) => new FlowStepException("FLOW_METHOD_TIMING_INSTALL_ROLLBACK_UNVERIFIED",
                    "安装失败且回滚未核验。", new AggregateException(original, cleanup)));
            }

            private long _traceHits;
            private int _activeTrace;
            public long TraceCount(out string coverage)
            {
                coverage = _released && !_interrupted && Volatile.Read(ref _foreignHits)==0 ? "Complete" : "Incomplete";
                return Interlocked.Read(ref _traceHits);
            }
            private int Enter(int method, object receiver)
            {
                if (_spec.CountOnly)
                {
                    Interlocked.Increment(ref _activeTrace);
                    if (_enabled) { Interlocked.Increment(ref _traceHits); if (Thread.CurrentThread.ManagedThreadId != _mainThread) Interlocked.Increment(ref _foreignHits); }
                    return int.MinValue;
                }
                if (Thread.CurrentThread.ManagedThreadId != _mainThread)
                {
                    Interlocked.Increment(ref _foreignActive);
                    if (_enabled) Interlocked.Increment(ref _foreignHits);
                    return ForeignThread;
                }
                if (!_enabled) return NoFrame;
                try
                {
                    bool root = _spec.RootIndex < 0 || method == _spec.RootIndex;
                    if (_suppressed != 0 || _depth == _stack.Length)
                    {
                        if (_suppressed++ == 0) _dropped++;
                        return Suppressed;
                    }
                    int row, kind = -1;
                    if (root)
                    {
                        bool targetMatched = ReferenceEquals(_window, null) || ReferenceEquals(_window, receiver) && _window != null;
                        if (_isWindowGui && targetMatched)
                        {
                            var evt = Event.current;
                            if (evt == null) targetMatched = false;
                            else
                            {
                                var type = evt.type;
                                targetMatched = type == EventType.Layout || type == EventType.Repaint || type == EventType.ScrollWheel;
                                kind = (int)type;
                            }
                        }
                        row = targetMatched ? _count : -1;
                        if (row == _samples.Length) { row = -1; _dropped++; }
                    }
                    else
                    {
                        if (_depth == 0 || _stack[_depth - 1].Row < 0 || !ReferenceEquals(_window, null)
                            && receiver is EditorWindow && !ReferenceEquals(receiver, _window)) return NoFrame;
                        row = _stack[_depth - 1].Row;
                    }
                    // Sentinel root frames prevent nested calls for another window from inheriting this window's row.
                    long now = row < 0 ? 0 : Stopwatch.GetTimestamp();
                    if (root && row >= 0) { _samples[row] = new Sample { EventType = kind, Started = now }; _count++; }
                    _stack[_depth] = new Frame { Row = row, Root = root, Method = method, Started = now };
                    return _depth++;
                }
                catch (Exception) { _observeErrors++; return NoFrame; }
            }

            private void Exit(int token, bool returned)
            {
                if (token == int.MinValue) { Interlocked.Decrement(ref _activeTrace); return; }
                if (token == NoFrame) return;
                if (token == ForeignThread) { Interlocked.Decrement(ref _foreignActive); return; }
                if (token == Suppressed) { _suppressed--; return; }
                _depth = token;
                var frame = _stack[token];
                if (frame.Row < 0) return;
                long now = Stopwatch.GetTimestamp();
                int index = frame.Row * _methods.Length + frame.Method;
                _ticks[index] += now - frame.Started;
                _calls[index]++;
                if (!returned) _exceptions[index]++;
                if (frame.Root) _samples[frame.Row].Ended = now;
            }

            private void OnPlayModeChange(PlayModeStateChange change)
            {
                if (change == PlayModeStateChange.ExitingEditMode) Disarm();
            }

            public void Disarm()
            {
                _enabled = false;
                _interrupted = true;
            }

            public void Release()
            {
                if (_released) return;
                _enabled = false;
                if (_modeSubscribed)
                {
                    EditorApplication.playModeStateChanged -= OnPlayModeChange;
                    _modeSubscribed = false;
                }
                if (_releaseError != null) throw _releaseError;
                if (_depth != 0 || Volatile.Read(ref _foreignActive) != 0 || Volatile.Read(ref _activeTrace) != 0)
                    throw new FlowStepException("FLOW_METHOD_TIMING_CALL_IN_FLIGHT", "探针调用尚未退出，不能在原方法执行期间卸载。");
                _captureEnd = Stopwatch.GetTimestamp();
                var failures = FlowProbeOwnership.ReleaseReverse(_handles, i => {
                    if (!UPilotMonoHookFactory.HasReservation(_methods[i])) _proxies[i]?.Disable();
                });
                if (_installUncertain) failures.Add(new InvalidOperationException("安装异常后仍存在原方法的物理 Hook 保留项。"));
                if (failures.Count != 0) throw _releaseError = new AggregateException("FLOW_METHOD_TIMING_RELEASE_UNVERIFIED", failures);
                if (_spec.CountOnly) foreach (var method in _methods)
                {
                    var key=HoldKey(method);
                    if (SessionState.GetString(key, "") == _resourceId) SessionState.EraseString(key);
                }
                _released = true;
            }

            [Serializable] private sealed class Row
            {
                public int sequence;
                public string eventKind;
                public long startedAt, endedAt;
                public long[] ticks;
                public int[] calls, exceptions;
            }
            [Serializable] private sealed class MethodRow { public string id, signature, coverage; }
            [Serializable] private sealed class Summary
            {
                public string id, eventKind;
                public int samples;
                public long calls, exceptions;
                public double totalMs, p50Ms, p95Ms, maxMs;
                public int maxSequence;
            }
            [Serializable] private sealed class Report
            {
                public int schemaVersion = 1;
                public string runId, sessionId, windowHandle, measurement, samplingStatus;
                public string unityVersion, rootId, clock = "Stopwatch";
                public long captureStart, captureEnd, ticksPerSecond, droppedSamples;
                public int foreignThreadHits, observerErrors;
                public bool released;
                public MethodRow[] methods;
                public Row[] samples;
                public Summary[] summary;
            }

            public string FreezeReport(out int sampleCount, out string samplingStatus)
            {
                if (!_released) throw new InvalidOperationException("卸载未核验，不能封存计时报告。");
                int width = _methods.Length;
                var rows = new Row[_count];
                for (int i = 0; i < _count; i++)
                {
                    var s = _samples[i];
                    var row = new Row { sequence = i + 1, startedAt = s.Started, endedAt = s.Ended,
                        eventKind = EventName(s.EventType), ticks = new long[width], calls = new int[width], exceptions = new int[width] };
                    Array.Copy(_ticks, i * width, row.ticks, 0, width);
                    Array.Copy(_calls, i * width, row.calls, 0, width);
                    Array.Copy(_exceptions, i * width, row.exceptions, 0, width);
                    rows[i] = row;
                }
                double toMs = 1000.0 / Stopwatch.Frequency;
                var summary = new List<Summary>();
                var methods = new MethodRow[width];
                for (int m = 0; m < width; m++)
                {
                    int index = m;
                    var hits = rows.Where(row => row.calls[index] != 0).ToArray();
                    string id = _spec.Methods[index].Id;
                    methods[index] = new MethodRow { id = id, signature = _spec.Methods[index].TypeName + "::" + _methods[index],
                        coverage = hits.Length == 0 ? "NoHits" : "Observed" };
                    foreach (var group in hits.GroupBy(row => row.eventKind))
                    {
                        var sorted = group.OrderBy(row => row.ticks[index]).ToArray();
                        var max = sorted[sorted.Length - 1];
                        summary.Add(new Summary { id = id, eventKind = group.Key, samples = sorted.Length,
                            calls = sorted.Sum(row => (long)row.calls[index]), exceptions = sorted.Sum(row => (long)row.exceptions[index]),
                            totalMs = sorted.Sum(row => row.ticks[index]) * toMs, maxMs = max.ticks[index] * toMs, maxSequence = max.sequence,
                            p50Ms = sorted[(int)Math.Ceiling(sorted.Length * 0.50) - 1].ticks[index] * toMs,
                            p95Ms = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1].ticks[index] * toMs });
                    }
                }
                sampleCount = _count;
                samplingStatus = _interrupted ? "Interrupted" : _dropped != 0 ? "Truncated" : _count == 0 ? "NoHits"
                    : _observeErrors != 0 || _foreignHits != 0 || methods.Any(m => m.coverage == "NoHits") ? "Partial" : "Complete";
                return JsonUtility.ToJson(new Report { runId = _runId, sessionId = _resourceId, windowHandle = _spec.WindowHandle,
                    rootId = _spec.RootIndex < 0 ? "" : _spec.Methods[_spec.RootIndex].Id,
                    measurement = _spec.RootIndex < 0 ? "inclusivePerMethodCall" : "inclusivePerRootInvocation",
                    unityVersion = Application.unityVersion, captureStart = _captureStart, captureEnd = _captureEnd,
                    samplingStatus = samplingStatus, ticksPerSecond = Stopwatch.Frequency, droppedSamples = _dropped,
                    released = _released, foreignThreadHits = _foreignHits, observerErrors = _observeErrors,
                    methods = methods, samples = rows, summary = summary.ToArray() });
            }

            private static string EventName(int kind) => kind == (int)EventType.Layout ? "Layout" : kind == (int)EventType.Repaint ? "Repaint"
                : kind == (int)EventType.ScrollWheel ? "ScrollWheel" : "Method";
        }
    }
}
