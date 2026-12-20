using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MonoHook;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached facts from a successful, naturally invoked exact EditorWindow.OnGUI callback.</summary>
    public sealed class FlowImguiNativeSnapshot
    {
        public readonly EditorWindow Window;
        public readonly long Revision;
        public readonly EventType EventType;
        public readonly bool Consumed;
        public readonly int KeyboardControl, HotControl;
        public readonly string FocusedControlName;
        public readonly string EventSignature;
        public readonly IReadOnlyList<FlowImguiNativeEntry> Entries;
        internal FlowImguiNativeSnapshot(EditorWindow window, long revision, EventType eventType, bool consumed,
            int keyboardControl, int hotControl, string focusedControlName, string eventSignature, FlowImguiNativeEntry[] entries)
        { Window = window; Revision = revision; EventType = eventType; Consumed = consumed;
            KeyboardControl = keyboardControl; HotControl = hotControl; FocusedControlName = focusedControlName;
            EventSignature = eventSignature; Entries = Array.AsReadOnly(entries); }
    }
    public sealed class FlowImguiNativeEntry
    {
        public readonly int Index;
        public readonly string Type, Text, Value, Api;
        public readonly Rect WindowRect;
        public readonly bool Activated;
        public readonly int SelectedIndex;
        public readonly int ControlId;
        public readonly int AssignedKeyboardControl;
        public readonly IReadOnlyList<string> Options;
        internal FlowImguiNativeEntry(int index, string type, string text, string value, string api,
            Rect rect, bool activated, int selectedIndex, string[] options, int assignedKeyboardControl, int controlId)
        { Index = index; Type = type; Text = text; Value = value; Api = api; WindowRect = rect;
            Activated = activated; SelectedIndex = selectedIndex; AssignedKeyboardControl = assignedKeyboardControl; ControlId = controlId;
            Options = Array.AsReadOnly(options ?? Array.Empty<string>()); }
    }

    /// <summary>
    /// One Step owns all installed hooks. No update callback, dispatch queue, user Tracer integration,
    /// private OnGUI invocation, or permanent physical hook. Generated trampolines are distinct per target.
    /// </summary>
    public sealed class FlowImguiNativeCapture
    {
        private sealed class Trampoline { internal MethodInfo Replacement, Proxy; }
        private sealed class Scope
        {
            internal FlowImguiNativeCapture Owner;
            internal Scope Parent;
            internal EventType EventType;
            internal string EventSignature;
            internal readonly List<FlowImguiNativeEntry> Entries = new();
            internal bool Overflow;
        }
        private sealed class ControlScope { internal Scope Scope; internal int Kind, KeyboardBefore; internal object[] Args; }
        private static readonly Dictionary<MethodInfo, Trampoline> Trampolines = new();
        private static ModuleBuilder _module;
        private static int _typeCount;
        [ThreadStatic] private static Scope _scope;
        private static FlowImguiNativeCapture _active;
        private readonly List<MethodHook> _hooks = new();
        private readonly EditorWindow _window;
        private readonly FlowStepDiagnostics _diagnostics;
        private Action _installationGuard;
        private PropertyInfo _currentView, _actualView;
        private bool _disposed;
        private long _revision;
        public FlowImguiNativeSnapshot Latest { get; private set; }
        public FlowImguiNativeSnapshot LatestRepaint { get; private set; }
        public bool ReleaseVerified { get; private set; }
        public bool DomainDestructionObserved { get; private set; }
        public bool ObservationFailed { get; private set; }

        private FlowImguiNativeCapture(EditorWindow window) { _window = window; _diagnostics = FlowStepDiagnostics.Capture(); }
        public static FlowImguiNativeCapture Acquire(EditorWindow exactWindow, Action<FlowImguiNativeCapture> retainOwnership, Action checkOriginalOwner)
        {
            if (exactWindow == null || retainOwnership == null || checkOriginalOwner == null) throw new ArgumentNullException("exact capture owner");
            checkOriginalOwner();
            if (_active != null) throw new InvalidOperationException("FLOW_IMGUI_CAPTURE_ALREADY_OWNED");
            var capture = new FlowImguiNativeCapture(exactWindow) { _installationGuard = checkOriginalOwner }; _active = capture;
            try { retainOwnership(capture); capture.Install(); return capture; }
            catch (Exception original)
            {
                capture._diagnostics.Rethrowing(original, "Flow IMGUI technical capture installation failed.");
                // Preserve the retained partial lease. Only the original Step Cleanup may release it.
                throw;
            }
        }
        private void Install()
        {
            _installationGuard();
            AssemblyReloadEvents.beforeAssemblyReload += BeforeDomainUnload;
            EditorApplication.quitting += BeforeDomainUnload;
            var editorAssembly = typeof(EditorWindow).Assembly;
            var guiView = editorAssembly.GetType("UnityEditor.GUIView");
            var hostView = editorAssembly.GetType("UnityEditor.HostView");
            _currentView = guiView?.GetProperty("current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            _actualView = hostView?.GetProperty("actualView", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_currentView == null || _actualView == null) throw new NotSupportedException("FLOW_IMGUI_NATIVE_VIEW_IDENTITY_API_MISSING");
            MethodInfo onGui = null;
            for (var type = _window.GetType(); type != null && typeof(EditorWindow).IsAssignableFrom(type); type = type.BaseType)
            {
                onGui = type.GetMethod("OnGUI", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
                if (onGui != null) break;
            }
            if (onGui == null || onGui.ReturnType != typeof(void) || onGui.IsAbstract || onGui.ContainsGenericParameters)
                throw new NotSupportedException("FLOW_IMGUI_EXACT_ONGUI_METHOD_REQUIRED");
            Add(onGui, 0);
            AddStatic(typeof(GUI), "DoButton", 1, typeof(Rect), typeof(int), typeof(GUIContent), typeof(GUIStyle));
            AddStatic(typeof(GUI), "DoLabel", 2, typeof(Rect), typeof(GUIContent), typeof(GUIStyle));
            AddStatic(typeof(GUI), "DoToggle", 3, typeof(Rect), typeof(int), typeof(bool), typeof(GUIContent), typeof(GUIStyle));
            AddStatic(typeof(GUI), "DoTextField", 4, typeof(Rect), typeof(int), typeof(GUIContent), typeof(bool), typeof(int), typeof(GUIStyle), typeof(string), typeof(char));
            AddStatic(typeof(EditorGUI), "DoPopup", 6, typeof(Rect), typeof(int), typeof(int), typeof(GUIContent[]), typeof(Func<int, bool>), typeof(GUIStyle));
            AddStatic(typeof(GUI), "Slider", 7, typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(float), typeof(GUIStyle), typeof(GUIStyle), typeof(bool), typeof(int), typeof(GUIStyle));
        }
        private void AddStatic(Type type, string name, int kind, params Type[] arguments)
        {
            var target = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, arguments, null);
            if (target == null || target.GetMethodBody() == null) throw new NotSupportedException("FLOW_IMGUI_AUDITED_CONTROL_API_MISSING:" + name);
            Add(target, kind);
        }
        private void Add(MethodInfo target, int kind)
        {
            if (HookPool.GetHook(target) != null) throw new InvalidOperationException("FLOW_IMGUI_PHYSICAL_HOOK_ALREADY_OWNED:" + target.Name);
            if (!Trampolines.TryGetValue(target, out var trampoline))
            { trampoline = Emit(target, kind); Trampolines.Add(target, trampoline); }
            var hook = new MethodHook(target, trampoline.Replacement, trampoline.Proxy, "UPilot.Flow.IMGUI.Capture");
            _hooks.Add(hook); // Retain ownership even if native installation fails partway through.
            _installationGuard();
            hook.Install();
            if (!hook.isHooked) throw new InvalidOperationException("FLOW_IMGUI_PHYSICAL_HOOK_NOT_INSTALLED");
        }
        public void Release(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_disposed && ReleaseVerified) return;
            _disposed = true;
            Exception first = null;
            for (int i = _hooks.Count - 1; i >= 0; i--)
            {
                var hook = _hooks[i];
                try { checkOriginalOwner(); }
                catch (Exception error) { first ??= error; break; } // No new release is dispatched after the original budget/authority ends.
                try
                {
                    var actualOwner = HookPool.GetHook(hook.targetMethod);
                    if (actualOwner != null && !ReferenceEquals(actualOwner, hook))
                        throw new InvalidOperationException("FLOW_IMGUI_PHYSICAL_HOOK_OWNER_CHANGED");
                    if (ReferenceEquals(actualOwner, hook)) hook.Uninstall();
                    if (hook.isHooked || ReferenceEquals(HookPool.GetHook(hook.targetMethod), hook))
                        throw new InvalidOperationException("FLOW_IMGUI_PHYSICAL_HOOK_RELEASE_UNVERIFIED");
                }
                catch (Exception error)
                {
                    if (first == null) { first = error; _diagnostics.Rethrowing(error, "Flow IMGUI owned hook release failed."); }
                    else _diagnostics.Exception(error, "Flow IMGUI additional owned hook release failed.");
                }
            }
            ReleaseVerified = first == null;
            if (ReleaseVerified)
            {
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeDomainUnload;
                EditorApplication.quitting -= BeforeDomainUnload;
                if (ReferenceEquals(_active, this)) _active = null;
            }
            if (first != null) throw new InvalidOperationException("FLOW_IMGUI_CAPTURE_RELEASE_UNVERIFIED", first);
        }
        private void BeforeDomainUnload()
        {
            // Necessary physical-detour destructor: Unity must not retain jumps into an unloading domain.
            // This is NOT Flow Cleanup permission/proof. No run, deadline, Host, business callback or result changes.
            _disposed = true; DomainDestructionObserved = true;
            try
            {
                for (int i = _hooks.Count - 1; i >= 0; i--)
                {
                    var hook = _hooks[i];
                    try
                    {
                        var actualOwner = HookPool.GetHook(hook.targetMethod);
                        if (actualOwner != null && !ReferenceEquals(actualOwner, hook))
                            throw new InvalidOperationException("FLOW_IMGUI_DOMAIN_DESTRUCTOR_HOOK_OWNER_CHANGED");
                        if (ReferenceEquals(actualOwner, hook)) hook.Uninstall();
                        if (hook.isHooked || ReferenceEquals(HookPool.GetHook(hook.targetMethod), hook))
                            throw new InvalidOperationException("FLOW_IMGUI_DOMAIN_DESTRUCTOR_RELEASE_UNVERIFIED");
                    }
                    catch (Exception error)
                    { _diagnostics.Exception(error, "Flow IMGUI physical detour destruction failed; Flow cleanup remains unverified."); }
                }
            }
            finally
            {
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeDomainUnload;
                EditorApplication.quitting -= BeforeDomainUnload;
                // Intentionally do not set ReleaseVerified or publish success/evidence to an interrupted run.
            }
        }
        // Public only because generated managed trampolines live in a separate dynamic assembly.
        public static object Before(int kind, object receiver, object[] args)
        {
            try
            {
                if (kind != 0) return _scope == null ? null : new ControlScope { Scope = _scope, Kind = kind, Args = args,
                    KeyboardBefore = GUIUtility.keyboardControl };
                var owner = _active;
                if (owner == null || owner._disposed || owner.ObservationFailed || !ReferenceEquals(receiver, owner._window)) return null;
                owner.RequireActualView();
                var next = new Scope { Owner = owner, Parent = _scope, EventType = Event.current?.rawType ?? EventType.Ignore,
                    EventSignature = Signature(Event.current, Event.current == null ? Vector2.zero :
                        GUIUtility.GUIToScreenPoint(Event.current.mousePosition) - owner._window.position.position) };
                _scope = next; return next;
            }
            catch (Exception error) { ObservationFailure(error); return null; }
        }
        public static void After(object token, object result, bool originalCompleted)
        {
            try
            {
                if (token is Scope scope)
                {
                    try
                    {
                        if (originalCompleted && !scope.Overflow && !scope.Owner._disposed && !scope.Owner.ObservationFailed)
                        {
                            var owner = scope.Owner;
                            owner.Latest = new FlowImguiNativeSnapshot(owner._window, checked(++owner._revision), scope.EventType,
                                Event.current?.type == EventType.Used, GUIUtility.keyboardControl, GUIUtility.hotControl,
                                GUI.GetNameOfFocusedControl(), scope.EventSignature, scope.Entries.ToArray());
                            if (scope.EventType == EventType.Repaint) owner.LatestRepaint = owner.Latest;
                        }
                    }
                    finally { _scope = scope.Parent; }
                }
                else if (originalCompleted && token is ControlScope control && ReferenceEquals(_scope, control.Scope)) Record(control, result);
            }
            catch (Exception error) { ObservationFailure(error); }
        }
        private static void ObservationFailure(Exception error)
        {
            // Observation must never prevent, replace, repeat or swallow the original GUI call/exception.
            if (_scope != null) { if (_scope.Overflow) return; _scope.Overflow = true; }
            var owner = _scope?.Owner ?? _active;
            if (owner != null) { if (owner.ObservationFailed) return; owner.ObservationFailed = true; }
            try { (owner?._diagnostics ?? FlowStepDiagnostics.Capture()).Exception(error, "Flow IMGUI observation failed; no verified snapshot is produced."); }
            catch { }
        }
        public static string Signature(Event value) => Signature(value, value?.mousePosition ?? Vector2.zero);
        private static string Signature(Event value, Vector2 windowMouse) => value == null ? "" : string.Join("|", value.rawType,
            value.button, value.keyCode, (int)value.character, value.clickCount, value.modifiers,
            windowMouse.x.ToString("R", CultureInfo.InvariantCulture), windowMouse.y.ToString("R", CultureInfo.InvariantCulture),
            value.delta.x.ToString("R", CultureInfo.InvariantCulture), value.delta.y.ToString("R", CultureInfo.InvariantCulture));
        private void RequireActualView()
        {
            var current = _currentView.GetValue(null);
            if (current == null || !_actualView.DeclaringType.IsInstanceOfType(current) || !ReferenceEquals(_actualView.GetValue(current), _window))
                throw new InvalidOperationException("FLOW_IMGUI_NATIVE_VIEW_NOT_EXACT_HOST");
        }
        private static void Record(ControlScope control, object result)
        {
            var scope = control.Scope;
            scope.Owner.RequireActualView();
            if (scope.Entries.Count >= 4096) { ObservationFailure(new InvalidOperationException("FLOW_IMGUI_SNAPSHOT_CONTROL_CAPACITY")); return; }
            object[] args = control.Args; var rect = (Rect)args[0];
            if (control.Kind == 4 && (args[6] != null || (char)args[7] != '\0')) return; // Password fields have no readable-value capability.
            Vector2 screen = GUIUtility.GUIToScreenPoint(rect.position);
            rect.position = screen - scope.Owner._window.position.position;
            string type, text = "", value = ""; bool activated = false; int selected = -1, controlId = 0; string[] options = null;
            switch (control.Kind)
            {
                case 1: type = "button"; controlId = (int)args[1]; text = ((GUIContent)args[2])?.text ?? ""; value = text; activated = (bool)result; break;
                case 2: type = "label"; text = ((GUIContent)args[1])?.text ?? ""; value = text; break;
                case 3: type = "toggle"; controlId = (int)args[1]; text = ((GUIContent)args[3])?.text ?? ""; value = (bool)result ? "true" : "false"; break;
                case 4: type = (bool)args[3] ? "textarea" : "textfield"; controlId = (int)args[1]; value = text = ((GUIContent)args[2])?.text ?? ""; break;
                case 6:
                    type = "dropdown"; controlId = (int)args[1]; selected = (int)result;
                    var nativeOptions = (GUIContent[])args[3];
                    if (nativeOptions != null && (nativeOptions.Length > 4096 || nativeOptions.Sum(v => (long)(v?.text?.Length ?? 0)) > 262144))
                        throw new InvalidOperationException("FLOW_IMGUI_POPUP_OPTIONS_CAPACITY");
                    options = nativeOptions?.Select(v => v?.text ?? "").ToArray() ?? Array.Empty<string>();
                    value = selected.ToString(CultureInfo.InvariantCulture);
                    text = selected >= 0 && selected < options.Length ? options[selected] : ""; break;
                case 7: type = "slider"; controlId = (int)args[8]; value = ((float)result).ToString("R", CultureInfo.InvariantCulture); break;
                default: throw new InvalidOperationException("FLOW_IMGUI_CONTROL_KIND_UNKNOWN");
            }
            if (text.Length > 16384 || value.Length > 16384) throw new InvalidOperationException("FLOW_IMGUI_NATIVE_VALUE_CAPACITY");
            scope.Entries.Add(new FlowImguiNativeEntry(scope.Entries.Count, type, text, value,
                "unity.native-control/" + control.Kind.ToString(CultureInfo.InvariantCulture), rect, activated, selected, options,
                controlId != 0 && GUIUtility.keyboardControl == controlId ? controlId : 0, controlId));
        }
        private static Trampoline Emit(MethodInfo target, int kind)
        {
            if (_typeCount >= 128) throw new InvalidOperationException("FLOW_IMGUI_TRAMPOLINE_CAPACITY");
            if (_module == null)
            {
                var name = new AssemblyName("UPilot.Flow.IMGUI.TechnicalTrampolines");
                _module = AppDomain.CurrentDomain.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run).DefineDynamicModule(name.Name);
            }
            var types = target.GetParameters().Select(v => v.ParameterType).ToList();
            if (!target.IsStatic) types.Insert(0, typeof(object));
            var builder = _module.DefineType("FlowImguiTrampoline" + checked(++_typeCount), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            MethodBuilder Method(string name) { var method = builder.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static,
                target.ReturnType, types.ToArray()); method.SetImplementationFlags(MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization); return method; }
            var proxy = Method("Original"); var proxyIl = proxy.GetILGenerator();
            for (int i = 0; i < 32; i++) proxyIl.Emit(OpCodes.Nop);
            if (target.ReturnType != typeof(void))
            { var empty = proxyIl.DeclareLocal(target.ReturnType); proxyIl.Emit(OpCodes.Ldloca, empty); proxyIl.Emit(OpCodes.Initobj, target.ReturnType); proxyIl.Emit(OpCodes.Ldloc, empty); }
            proxyIl.Emit(OpCodes.Ret);
            var replacement = Method("PassThrough"); var il = replacement.GetILGenerator();
            var token = il.DeclareLocal(typeof(object)); var completed = il.DeclareLocal(typeof(bool));
            LocalBuilder returned = target.ReturnType == typeof(void) ? null : il.DeclareLocal(target.ReturnType);
            il.Emit(OpCodes.Ldc_I4, kind);
            if (target.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldarg_0);
            int offset = target.IsStatic ? 0 : 1;
            il.Emit(OpCodes.Ldc_I4, types.Count - offset); il.Emit(OpCodes.Newarr, typeof(object));
            for (int i = offset; i < types.Count; i++)
            { il.Emit(OpCodes.Dup); il.Emit(OpCodes.Ldc_I4, i - offset); il.Emit(OpCodes.Ldarg, (short)i); if (types[i].IsValueType) il.Emit(OpCodes.Box, types[i]); il.Emit(OpCodes.Stelem_Ref); }
            il.Emit(OpCodes.Call, typeof(FlowImguiNativeCapture).GetMethod(nameof(Before))); il.Emit(OpCodes.Stloc, token);
            il.BeginExceptionBlock();
            for (int i = 0; i < types.Count; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, proxy); if (returned != null) il.Emit(OpCodes.Stloc, returned);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, completed);
            il.BeginFinallyBlock(); il.Emit(OpCodes.Ldloc, token);
            if (returned == null) il.Emit(OpCodes.Ldnull);
            else { il.Emit(OpCodes.Ldloc, returned); if (target.ReturnType.IsValueType) il.Emit(OpCodes.Box, target.ReturnType); }
            il.Emit(OpCodes.Ldloc, completed); il.Emit(OpCodes.Call, typeof(FlowImguiNativeCapture).GetMethod(nameof(After)));
            il.EndExceptionBlock(); if (returned != null) il.Emit(OpCodes.Ldloc, returned); il.Emit(OpCodes.Ret);
            var created = builder.CreateType();
            var result = new Trampoline { Replacement = created.GetMethod("PassThrough"), Proxy = created.GetMethod("Original") };
            RuntimeHelpers.PrepareMethod(result.Proxy.MethodHandle); RuntimeHelpers.PrepareMethod(result.Replacement.MethodHandle); return result;
        }
    }
}
