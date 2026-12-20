using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace CodingRiver.UPilot
{
    // Only the receiver and numeric token are observed. The original signature goes through unboxed.
    internal sealed class FlowMethodTimingProxy
    {
        private const int DomainMethodLimit = 128;
        private static readonly Dictionary<MethodInfo, FlowMethodTimingProxy> Cache = new();
        private static ModuleBuilder s_module;
        private static readonly Func<object, int> IgnoreEnter = _ => -1;
        private static readonly Action<int, bool> IgnoreExit = (_, _) => { };
        private readonly FieldInfo _enter, _exit;
        internal MethodInfo Replacement { get; }
        internal MethodInfo Original { get; }

        private FlowMethodTimingProxy(Type generatedType)
        {
            Replacement = generatedType.GetMethod("Invoke"); Original = generatedType.GetMethod("Original");
            _enter = generatedType.GetField("Enter"); _exit = generatedType.GetField("Exit");
        }

        internal static FlowMethodTimingProxy Bind(MethodInfo target, Func<object, int> enter, Action<int, bool> exit)
        {
            if (!Cache.TryGetValue(target, out var proxy))
            {
                if (Cache.Count >= DomainMethodLimit)
                    throw new InvalidOperationException("FLOW_METHOD_TIMING_DOMAIN_BINDING_LIMIT");
                s_module ??= AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("UPilot.MethodTiming.Bindings"),
                    AssemblyBuilderAccess.Run).DefineDynamicModule("UPilot.MethodTiming.Bindings");
                var type = s_module.DefineType("MethodTimingBinding" + Cache.Count, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var parameters = target.GetParameters().Select(parameter => parameter.ParameterType).ToList();
                if (!target.IsStatic) parameters.Insert(0, target.DeclaringType);
                var signature = parameters.ToArray();
                var enterField = type.DefineField("Enter", typeof(Func<object, int>), FieldAttributes.Public | FieldAttributes.Static);
                var exitField = type.DefineField("Exit", typeof(Action<int, bool>), FieldAttributes.Public | FieldAttributes.Static);
                var original = DefineMethod(type, "Original", target.ReturnType, signature);
                EmitOriginalPlaceholder(original.GetILGenerator(), target.ReturnType);
                var replacement = DefineMethod(type, "Invoke", target.ReturnType, signature);
                EmitReplacement(replacement.GetILGenerator(), target, signature.Length, original, enterField, exitField);
                proxy = new FlowMethodTimingProxy(type.CreateType());
                RuntimeHelpers.PrepareMethod(proxy.Original.MethodHandle);
                RuntimeHelpers.PrepareMethod(proxy.Replacement.MethodHandle);
                Cache.Add(target, proxy);
            }
            proxy._enter.SetValue(null, enter);
            proxy._exit.SetValue(null, exit);
            return proxy;
        }

        internal void Disable()
        {
            _enter.SetValue(null, IgnoreEnter);
            _exit.SetValue(null, IgnoreExit);
        }

        private static MethodBuilder DefineMethod(TypeBuilder type, string name, Type result, Type[] signature)
        {
            var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, result, signature);
            method.SetImplementationFlags(MethodImplAttributes.Managed | MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization);
            return method;
        }

        private static void EmitOriginalPlaceholder(ILGenerator il, Type result)
        {
            // The factory owns patching and restoring the original-call proxy. Use the same padded proxy form as Tracer.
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

        private static void EmitReplacement(ILGenerator il, MethodInfo target, int parameterCount, MethodBuilder original,
            FieldBuilder enter, FieldBuilder exit)
        {
            var token = il.DeclareLocal(typeof(int));
            var returned = il.DeclareLocal(typeof(bool));
            var result = target.ReturnType == typeof(void) ? null : il.DeclareLocal(target.ReturnType);
            il.Emit(OpCodes.Ldsfld, enter);
            if (target.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, typeof(Func<object, int>).GetMethod("Invoke"));
            il.Emit(OpCodes.Stloc, token);
            il.BeginExceptionBlock();
            for (int i = 0; i < parameterCount; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Call, original);
            if (result != null) il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, returned);
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldsfld, exit);
            il.Emit(OpCodes.Ldloc, token);
            il.Emit(OpCodes.Ldloc, returned);
            il.Emit(OpCodes.Callvirt, typeof(Action<int, bool>).GetMethod("Invoke"));
            il.EndExceptionBlock();
            if (result != null) il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
        }
    }
}
