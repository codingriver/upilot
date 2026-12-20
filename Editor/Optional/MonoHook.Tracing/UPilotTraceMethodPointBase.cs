// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using MonoHook;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotTraceInvocation
    {
        public string PointId { get; }
        public MethodInfo Method { get; }
        public object Target { get; }
        public object[] Arguments { get; }

        internal UPilotTraceInvocation(string pointId, MethodInfo method, object target, object[] arguments)
        {
            PointId = pointId;
            Method = method;
            Target = target;
            Arguments = arguments ?? Array.Empty<object>();
        }
    }

    /// <summary>Small adapter for observation-only typed method bindings.</summary>
    internal abstract class UPilotTraceMethodPointBase : UPilotMonoHookPointBase,
        IUPilotMonoHookCoverageProvider, IUPilotMonoHookExecutionPolicyProvider
    {
        private readonly List<IUPilotMonoHookHandle> _handles = new List<IUPilotMonoHookHandle>();
        private object _installation;
        protected abstract string PointId { get; }
        protected abstract IEnumerable<MethodInfo> GetTargets();
        protected virtual IEnumerable<string> CoverageGaps => Array.Empty<string>();
        public UPilotMonoHookCoverage Coverage { get; private set; }
        public override bool IsInstalled => _handles.Count > 0 && _handles.All(handle => handle.IsInstalled);
        public bool GuaranteesPassThrough => true;
        public bool SupportsInterception => false;
        public UPilotMonoHookExecutionMode ExecutionMode { get; set; }

        protected virtual UPilotTraceScope OnEnter(UPilotTraceInvocation invocation) => UPilotTraceScope.Begin(invocation);
        protected virtual void OnExit(UPilotTraceScope scope, UPilotTraceInvocation invocation, object result, Exception error)
            => scope?.Complete(result, error);

        public override UPilotMonoHookSupport CheckSupport(UPilotMonoHookContext context)
        {
            if (IsInstalled) return UPilotMonoHookSupport.Supported();
            var candidates = Targets();
            var entries = new List<UPilotMonoHookInstallEntry>();
            int safe = 0;
            foreach (var target in candidates)
            {
                if (Validate(target, out var reason)) safe++;
                else entries.Add(Entry(target, "Skipped", reason));
            }
            foreach (var gap in CoverageGaps ?? Array.Empty<string>())
                entries.Add(new UPilotMonoHookInstallEntry("", "", "", "", "Skipped", gap));
            if (!IsInstalled)
                Coverage = new UPilotMonoHookCoverage(candidates.Count + entries.Count(entry => entry.TargetMethodId.Length == 0),
                    0, entries.Count, 0, entries.Select(entry => entry.Reason).Take(5), entries);
            return safe > 0 ? UPilotMonoHookSupport.Supported()
                : UPilotMonoHookSupport.Unsupported(string.Join("；", entries.Select(entry => entry.Reason).DefaultIfEmpty("未找到当前 Unity 版本的安全托管入口")));
        }

        protected override void InstallCore(UPilotMonoHookContext context)
        {
            var installation = new object();
            Interlocked.Exchange(ref _installation, installation);
            var entries = new List<UPilotMonoHookInstallEntry>();
            var targets = Targets();
            int skipped = 0, failed = 0;
            foreach (var target in targets)
            {
                if (!Validate(target, out var reason))
                {
                    entries.Add(Entry(target, "Skipped", reason));
                    skipped++;
                    continue;
                }
                try
                {
                    var binding = UPilotTraceTypedBinding.Create(target,
                        (receiver, arguments) =>
                        {
                            if (!ReferenceEquals(Volatile.Read(ref _installation), installation)) return null;
                            UPilotTraceScope scope = null;
                            var previous = UPilotTraceScope.Current;
                            var invocation = new UPilotTraceInvocation(PointId, target, receiver, arguments);
                            try
                            {
                                scope = OnEnter(invocation);
                                scope?.SetAdmission(() => ReferenceEquals(Volatile.Read(ref _installation), installation));
                            }
                            catch (Exception ex)
                            {
                                UPilotTraceScope.Restore(previous);
                                UPilotTraceScope.ReportFailure("enter " + PointId, ex);
                            }
                            return new Observation(this, invocation, scope, installation);
                        },
                        (state, result, error) =>
                        {
                            var observation = state as Observation;
                            if (observation == null) return;
                            observation.Complete(result, error);
                        });
                    _handles.Add(context.HookFactory.Install(target, binding.Replacement, binding.Proxy, "UPilot.Trace." + PointId));
                    entries.Add(Entry(target, "Installed", "", binding.Key));
                }
                catch (Exception ex)
                {
                    failed++;
                    entries.Add(Entry(target, "Failed", ex.GetType().Name + ": " + ex.Message));
                    UPilotTraceScope.ReportFailure("install " + PointId, ex);
                }
            }
            foreach (var gap in CoverageGaps ?? Array.Empty<string>())
            {
                skipped++;
                entries.Add(new UPilotMonoHookInstallEntry("", "", "", "", "Skipped", gap));
            }
            Coverage = new UPilotMonoHookCoverage(entries.Count, _handles.Count, skipped, failed,
                entries.Where(entry => entry.Status != "Installed").Select(entry => entry.Reason).Take(5), entries);
            if (_handles.Count == 0) throw new InvalidOperationException(Coverage.BuildSummary());
        }

        protected override void UninstallCore(UPilotMonoHookContext context)
        {
            Interlocked.Exchange(ref _installation, null);
            UPilotTraceAsyncObserver.Cancel(PointId);
            var failures = new List<Exception>();
            for (int i = _handles.Count - 1; i >= 0; i--)
            {
                try { _handles[i].Uninstall(); }
                catch (Exception ex) { failures.Add(ex); }
            }
            _handles.RemoveAll(handle => !handle.IsInstalled);
            if (failures.Count > 0) throw new AggregateException(failures);
        }

        internal MethodInfo[] DescribeRequiredTargets()
        {
            var gaps=(CoverageGaps ?? Array.Empty<string>()).ToArray();
            if (gaps.Length!=0) throw new NotSupportedException(string.Join("; ",gaps));
            return Targets().ToArray();
        }
        private List<MethodInfo> Targets() => (GetTargets() ?? Array.Empty<MethodInfo>()).Distinct().ToList();

        internal static bool Validate(MethodInfo target, out string reason)
        {
            if (!UPilotMonoHookInstallationService.TryValidateHookTarget(target, false, out reason)) return false;
            if (target.IsGenericMethod || (!target.IsStatic && target.DeclaringType.IsValueType) ||
                UnsafeType(target.ReturnType) || target.GetParameters().Any(parameter => UnsafeType(parameter.ParameterType)))
            {
                reason = "不支持泛型共享代码、值类型接收者或 by-ref/pointer 签名";
                return false;
            }
            var existing = HookPool.GetHook(target);
            if (existing != null && existing.isHooked) { reason = "目标已被 Hook 占用"; return false; }
            return true;
        }

        private static bool UnsafeType(Type type) => type.IsByRef || type.IsPointer || type == typeof(TypedReference);
        private static UPilotMonoHookInstallEntry Entry(MethodInfo target, string status, string reason, string trampoline = "")
            => new UPilotMonoHookInstallEntry(target?.DeclaringType?.FullName, target?.DeclaringType?.FullName,
                target?.ToString(), target == null ? "" : target.Module.ModuleVersionId + ":" + target.MetadataToken,
                status, reason, trampoline);

        private sealed class Observation
        {
            private readonly UPilotTraceMethodPointBase _owner;
            private readonly object _installation;
            internal readonly UPilotTraceInvocation Invocation;
            internal readonly UPilotTraceScope Scope;
            internal Observation(UPilotTraceMethodPointBase owner, UPilotTraceInvocation invocation, UPilotTraceScope scope, object installation)
            { _owner = owner; Invocation = invocation; Scope = scope; _installation = installation; }
            internal void Complete(object result, Exception error)
            {
                Scope?.StopTiming();
                try
                {
                    if (ReferenceEquals(Volatile.Read(ref _owner._installation), _installation))
                        _owner.OnExit(Scope, Invocation, result, error);
                }
                catch (Exception ex) { UPilotTraceScope.ReportFailure("exit " + _owner.PointId, ex); }
                finally { Scope?.Complete(result, error); }
            }
        }
    }

    /// <summary>Original calls are emitted with their exact signature, never MethodInfo.Invoke.</summary>
    internal sealed class UPilotTraceTypedBinding
    {
        private static readonly Dictionary<MethodInfo, UPilotTraceTypedBinding> Cache = new Dictionary<MethodInfo, UPilotTraceTypedBinding>();
        private static ModuleBuilder _module;
        private readonly Type _type;
        internal MethodInfo Replacement { get; }
        internal MethodInfo Proxy { get; }
        internal string Key => _type.FullName;

        private UPilotTraceTypedBinding(Type type)
        {
            _type = type;
            Replacement = type.GetMethod("Invoke");
            Proxy = type.GetMethod("Original");
        }

        internal static UPilotTraceTypedBinding Create(MethodInfo target, Func<object, object[], object> enter,
            Action<object, object, Exception> exit)
        {
            if (!Cache.TryGetValue(target, out var binding))
            {
                if (_module == null)
                {
                    var assemblyName = new AssemblyName("UPilot.Tracer.ObservationBindings");
                    _module = AppDomain.CurrentDomain.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run).DefineDynamicModule(assemblyName.Name);
                }
                var type = _module.DefineType("TraceBinding" + Cache.Count, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var parameters = target.GetParameters().Select(parameter => parameter.ParameterType).ToList();
                if (!target.IsStatic) parameters.Insert(0, target.DeclaringType);
                var entryField = type.DefineField("Enter", typeof(Func<object, object[], object>), FieldAttributes.Public | FieldAttributes.Static);
                var exitField = type.DefineField("Exit", typeof(Action<object, object, Exception>), FieldAttributes.Public | FieldAttributes.Static);
                var failureField = type.DefineField("Failure", typeof(Action<Exception>), FieldAttributes.Public | FieldAttributes.Static);
                var proxy = DefineMethod(type, "Original", target.ReturnType, parameters.ToArray());
                EmitPlaceholder(proxy.GetILGenerator(), target.ReturnType);
                var replacement = DefineMethod(type, "Invoke", target.ReturnType, parameters.ToArray());
                EmitReplacement(replacement.GetILGenerator(), target, parameters.ToArray(), proxy, entryField, exitField, failureField);
                binding = new UPilotTraceTypedBinding(type.CreateType());
                Cache.Add(target, binding);
                RuntimeHelpers.PrepareMethod(binding.Proxy.MethodHandle);
                RuntimeHelpers.PrepareMethod(binding.Replacement.MethodHandle);
            }
            binding._type.GetField("Enter").SetValue(null, enter);
            binding._type.GetField("Exit").SetValue(null, exit);
            binding._type.GetField("Failure").SetValue(null, new Action<Exception>(error =>
                UPilotTraceScope.ReportFailure("typed observation " + target.DeclaringType?.FullName + "." + target.Name, error)));
            return binding;
        }

        private static MethodBuilder DefineMethod(TypeBuilder type, string name, Type result, Type[] parameters)
        {
            var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, result, parameters);
            method.SetImplementationFlags(MethodImplAttributes.Managed | MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization);
            return method;
        }

        private static void EmitPlaceholder(ILGenerator il, Type result)
        {
            for (int i = 0; i < 32; i++) il.Emit(OpCodes.Nop);
            if (result != typeof(void))
            {
                var local = il.DeclareLocal(result);
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, result);
                il.Emit(OpCodes.Ldloc, local);
            }
            il.Emit(OpCodes.Ret);
        }

        private static void EmitReplacement(ILGenerator il, MethodInfo target, Type[] parameters,
            MethodInfo proxy, FieldInfo enter, FieldInfo exit, FieldInfo failure)
        {
            var state = il.DeclareLocal(typeof(object));
            var error = il.DeclareLocal(typeof(Exception));
            var observerError = il.DeclareLocal(typeof(Exception));
            LocalBuilder result = target.ReturnType == typeof(void) ? null : il.DeclareLocal(target.ReturnType);
            // Argument boxing and all observer work are outside the original-call failure boundary.
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldsfld, enter);
            if (target.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldarg_0);
            int offset = target.IsStatic ? 0 : 1;
            il.Emit(OpCodes.Ldc_I4, parameters.Length - offset);
            il.Emit(OpCodes.Newarr, typeof(object));
            for (int i = offset; i < parameters.Length; i++)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i - offset);
                il.Emit(OpCodes.Ldarg, i);
                if (parameters[i].IsValueType) il.Emit(OpCodes.Box, parameters[i]);
                il.Emit(OpCodes.Stelem_Ref);
            }
            il.Emit(OpCodes.Callvirt, typeof(Func<object, object[], object>).GetMethod("Invoke"));
            il.Emit(OpCodes.Stloc, state);
            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Stloc, observerError);
            il.Emit(OpCodes.Ldsfld, failure);
            il.Emit(OpCodes.Ldloc, observerError);
            il.Emit(OpCodes.Callvirt, typeof(Action<Exception>).GetMethod("Invoke"));
            il.EndExceptionBlock();

            il.BeginExceptionBlock();
            for (int i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Call, proxy);
            if (result != null) il.Emit(OpCodes.Stloc, result);
            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Stloc, error);
            il.Emit(OpCodes.Rethrow);
            il.BeginFinallyBlock();
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldsfld, exit);
            il.Emit(OpCodes.Ldloc, state);
            if (result == null) il.Emit(OpCodes.Ldnull);
            else
            {
                il.Emit(OpCodes.Ldloc, result);
                if (target.ReturnType.IsValueType) il.Emit(OpCodes.Box, target.ReturnType);
            }
            il.Emit(OpCodes.Ldloc, error);
            il.Emit(OpCodes.Callvirt, typeof(Action<object, object, Exception>).GetMethod("Invoke"));
            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Stloc, observerError);
            il.Emit(OpCodes.Ldsfld, failure);
            il.Emit(OpCodes.Ldloc, observerError);
            il.Emit(OpCodes.Callvirt, typeof(Action<Exception>).GetMethod("Invoke"));
            il.EndExceptionBlock();
            il.EndExceptionBlock();
            if (result != null) il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
        }
    }
}
