using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Execution;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class ExecutionStringUnityFixture : ScriptableObject
    {
        public int Calls;
        public int ThreadId;
        public bool Throw;
        public override string ToString()
        {
            Calls++;
            ThreadId = Thread.CurrentThread.ManagedThreadId;
            if (Throw) throw new InvalidOperationException("string-conversion-sentinel");
            return base.ToString();
        }
    }

    public sealed class ExecutionStringClrFixture
    {
        public int Calls;
        public bool Throw;
        public override string ToString()
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("clr-conversion-sentinel");
            return "clr";
        }
    }

    public interface IExecutionEmitFixture
    {
        int Increment(int value);
    }

    public static class ExecutionReflectionFixture
    {
        public static string Choose(int value) => "int";
        public static string Choose(long value) => "long";
        public static string Numeric(long value) => "long";
        public static string Numeric(double value) => "double";
        public static string Narrow(byte value) => "byte";
        public static string NullChoice(object value) => "object";
        public static string NullChoice(string value) => "string";
        public static string NullAmbiguous(IComparable value) => "comparable";
        public static string NullAmbiguous(IFormattable value) => "formattable";
        public static string Shape(int value) => "fixed";
        public static string Shape(params int[] values) => "params";
        public static string OptionalShape(int value) => "required";
        public static string OptionalShape(int value, int optional = 0) => "optional";
        public static int Named(int first, int second = 4) => first + second;
        public static void RefOut(ref int value, out string text) { value += 2; text = value.ToString(); }
        public static T Identity<T>(T value) => value;
        public static Task<int> AsyncValue() => Task.FromResult(9);
        public static ValueTask<int> ValueTaskValue() => new ValueTask<int>(11);
        public static string Pair<TFirst, TSecond>(TFirst first, TSecond second) => typeof(TFirst).Name + ":" + typeof(TSecond).Name;
        public static int ArrayLength<T>(T[] values) => values.Length;
        public static string NullableName<T>(T? value) where T : struct => typeof(T).Name;
        public static string StructOnly<T>(T value) where T : struct => typeof(T).Name;
        public static string GenericAmbiguous<T>(IList<T> value) => "list";
        public static string GenericAmbiguous<T>(ICollection<T> value) => "collection";
        public static string NoInference<T>() => typeof(T).Name;
        public static T Apply<T>(T value, Func<T, T> transform) => transform(value);
        public static T Create<T>(Func<T> factory) => factory();
        public static int ParamsCount<T>(params T[] values) => values.Length;
        public static string FromEnumerable<T>(IEnumerable<T> values) => typeof(T).Name;
        public static async Task<TOut> InvokeAsyncDelegate<TIn, TOut>(Func<TIn, Task<TOut>> callback, TIn value) => await callback(value);
        public static void Exit() { }
        public static void ThrowNow() => throw new InvalidOperationException("fixture runtime failure");
        public static int InvocationCount { get; set; }
        public static int CountInvocation() => ++InvocationCount;
        public static ExecutionEventFixture SharedEventSource { get; } = new ExecutionEventFixture();
        public static int EventObserved { get; set; }
        public static void ObserveEvent(int value) { EventObserved += value; }
        public static void RaiseSharedEvent(int value) { SharedEventSource.Raise(value); }
        public static event Action<int> StaticChanged;
        public static void RaiseStaticEvent(int value) { StaticChanged?.Invoke(value); }
    }

    public class ExecutionInheritedStaticBaseFixture
    {
        public static int SharedValue => 17;
        public static string SharedMethod() => "inherited";
    }

    public sealed class ExecutionInheritedStaticDerivedFixture : ExecutionInheritedStaticBaseFixture { }


    public class ExecutionHiddenStaticBaseFixture
    {
        public static int BaseCalls;
        public static ExecutionHiddenStaticBaseFixture Parse(string value) { BaseCalls++; return new ExecutionHiddenStaticBaseFixture(); }
        public static string Distinct(IComparable value) => "base";
    }
    public sealed class ExecutionHiddenStaticDerivedFixture : ExecutionHiddenStaticBaseFixture
    {
        public static int DerivedCalls, ArgumentCalls;
        public static string GetText() { ArgumentCalls++; return "text"; }
        public new static ExecutionHiddenStaticDerivedFixture Parse(string value)
        {
            DerivedCalls++;
            if (value == "throw") throw new InvalidOperationException("hidden-static failure");
            return new ExecutionHiddenStaticDerivedFixture();
        }
        public static string Distinct(IFormattable value) => "derived";
    }
    public class ExecutionStringIndexFixture : ArrayList
    {
        public int Value = 4;
        public int Gets, Sets;
        public bool ThrowOnGet, ThrowOnSet, UsedDerived;
        public int this[string key]
        {
            get { Gets++; if (ThrowOnGet) throw new InvalidOperationException("index-get failure"); return Value; }
            set { Sets++; if (ThrowOnSet) throw new InvalidOperationException("index-set failure"); Value = value; }
        }
    }
    public sealed class ExecutionDerivedStringIndexFixture : ExecutionStringIndexFixture
    {
        public new int this[string key]
        {
            get { UsedDerived = true; return base[key]; }
            set { UsedDerived = true; base[key] = value; }
        }
    }
    public sealed class ExecutionStringIndexSource
    {
        public ExecutionStringIndexFixture Target;
        public int ReceiverCalls, IndexCalls;
        public ExecutionStringIndexFixture GetTarget() { ReceiverCalls++; return Target; }
        public string GetKey() { IndexCalls++; return "domain"; }
    }
    [Flags] public enum ExecutionSByteFlags : sbyte { Low = 1, High = sbyte.MinValue }
    [Flags] public enum ExecutionByteFlags : byte { Low = 1, High = 128 }
    [Flags] public enum ExecutionInt16Flags : short { Low = 1, High = short.MinValue }
    [Flags] public enum ExecutionUInt16Flags : ushort { Low = 1, High = 32768 }
    [Flags] public enum ExecutionInt32Flags : int { Low = 1, High = int.MinValue }
    [Flags] public enum ExecutionUInt32Flags : uint { Low = 1, High = 2147483648U }
    [Flags] public enum ExecutionInt64Flags : long { Low = 1, High = long.MinValue }
    [Flags] public enum ExecutionUInt64Flags : ulong { Low = 1, High = 9223372036854775808UL }

    public static class ExecutionGenericStaticFixture<T>
    {
        public static string TypeName => typeof(T).Name;
    }

    public static class ExecutionPropertyBudgetFixture
    {
        public static int GetterCallCount { get; set; }
        public static int First => Count(1);
        public static int Second => Count(2);
        public static int Third => Count(3);
        public static int Fourth => Count(4);
        public static int Slow
        {
            get
            {
                GetterCallCount++;
                Thread.Sleep(100);
                return 5;
            }
        }
        private static int Count(int value) { GetterCallCount++; return value; }
    }

    public struct ExecutionConversionSource
    {
        public int Value;
        public static int ConversionCount;
        public static implicit operator ExecutionConversionTarget(ExecutionConversionSource source)
        {
            ConversionCount++;
            return new ExecutionConversionTarget { Value = source.Value };
        }
    }

    public struct ExecutionConversionTarget { public int Value; }

    public static class ExecutionConversionFixture
    {
        public static int InvocationCount;
        public static int Accept(ExecutionConversionTarget value) { InvocationCount++; return value.Value; }
        public static string PreferIdentity(object value) { InvocationCount++; return "object"; }
        public static string PreferIdentity(ExecutionConversionTarget value) { InvocationCount++; return "converted"; }
        public static object ProduceUnsupportedResult() { InvocationCount++; return new ExecutionDisposableFixture(); }
    }

    public static class ExecutionNestedTypeFixture
    {
        public enum Mode { First, Second }
    }

    public static class ExecutionThrowingGetterFixture
    {
        public static int GetterCallCount;
        public static int Value
        {
            get
            {
                GetterCallCount++;
                throw new InvalidOperationException("getter failed");
            }
        }
    }

    public sealed class ExecutionEventFixture
    {
        public event Action<int> Changed;
        public void Raise(int value) { Changed?.Invoke(value); }
    }

    public sealed class ExecutionAssignmentFixture
    {
        public int Value;
        public ExecutionAssignmentFixture Child;
        public readonly List<int> Values = new List<int> { 4 };
        public int Add(int value) { Value += value; return Value; }
    }

    public static class ExecutionAssignmentFixtureSource
    {
        public static ExecutionAssignmentFixture Target;
        public static int ReceiverCalls;
        public static int IndexCalls;
        public static int ArgumentCalls;

        public static ExecutionAssignmentFixture GetTarget() { ReceiverCalls++; return Target; }
        public static int NextIndex() { IndexCalls++; return 0; }
        public static int CountArgument(int value) { ArgumentCalls++; return value; }
        public static void Reset(ExecutionAssignmentFixture target)
        {
            Target = target;
            ReceiverCalls = 0;
            IndexCalls = 0;
            ArgumentCalls = 0;
        }
    }

    public sealed class ExecutionUnityEventFixture : ScriptableObject
    {
        public event Action<int> Changed;
        public void Raise(int value) { Changed?.Invoke(value); }
    }

    public sealed class ExecutionFaultyEventFixture
    {
        private Action<int> _changed;
        public event Action<int> Changed
        {
            add { _changed += value; }
            remove { throw new InvalidOperationException("unsubscribe failed"); }
        }
        public void Raise(int value) { _changed?.Invoke(value); }
    }

    public sealed class ExecutionDisposableFixture : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() { Disposed = true; }
    }

    // Only this test owns these windows; no SceneView or user window is a docking target.
    public sealed class ExecutionGetWindowProbe : EditorWindow { }

    public sealed class UPilotExecutionCoreTests
    {














        private static object EvaluateD02(string code, bool emit, Dictionary<string, object> variables = null)
        {
            var context = new CSharpEvaluationContext(variables);
            return emit
                ? CSharpEmitBackend.Compile(CSharpEmitBackend.CacheKey(code, "statements", new[] { "System" }),
                    code, "statements")(context).Value
                : CSharpSubsetEngine.Evaluate(code, "statements", context).Value;
        }































































        private static string CreateLiteralArgumentJson(string typeName, string valueJson)
        {
            return JsonUtility.ToJson(new ExecutionArgumentsEnvelope
            {
                items = new[]
                {
                    new ExecutionArgumentSpec
                    {
                        value = new TypedValueSpec { kind = "literal", typeName = typeName, valueJson = valueJson },
                    },
                },
            });
        }

        private static void ClearTypeResolverCache()
        {
            var method = typeof(ExecutionTypeResolver).GetMethod(
                "ClearCacheForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            method.Invoke(null, null);
        }



























































        private static object EvaluateStringBackend(string backend, string code, CSharpEvaluationContext context)
        {
            if (backend == "emit")
                return CSharpEmitBackend.Compile(CSharpEmitBackend.CacheKey(code, "statements", context.Imports), code, "statements")(context).Value;
            if (backend == "compiled")
                return CSharpCompiledBackend.Compile(CSharpCompiledBackend.CacheKey(code, "statements", context.Imports,
                    context.SnapshotVariables()), code, "statements", context)(context).Value;
            return CSharpSubsetEngine.Evaluate(code, "statements", context).Value;
        }













        [Test]
        public void CSharpValidatePreflightsBackendsWithoutExecutingBusinessCode()
        {
            ExecutionThrowingGetterFixture.GetterCallCount = 0;
            var interpreted = UPilotExecutionService.ValidateCSharpPayload(new CSharpValidatePayload
            {
                code = "CodingRiver.UPilot.Tests.ExecutionThrowingGetterFixture.Value",
                mode = "expression",
                backend = "interpret",
            });
            Assert.That(interpreted.syntaxValid, Is.True);
            Assert.That(interpreted.backend, Is.EqualTo("interpret"));
            Assert.That(interpreted.modeUsed, Is.EqualTo("expression"));
            Assert.That(ExecutionThrowingGetterFixture.GetterCallCount, Is.Zero);

            var compiled = UPilotExecutionService.ValidateCSharpPayload(new CSharpValidatePayload
            {
                code = "value + 2",
                mode = "expression",
                backend = "compiled",
                variableTypes = new[]
                {
                    new CSharpValidationVariablePayload { name = "value", typeName = "System.Int32" },
                },
            });
            Assert.That(compiled.boundaries, Is.EqualTo(new[] { "parse", "bind", "lower", "delegate-compile" }));

            var unsupported = Assert.Throws<ExecutionContractException>(() =>
                UPilotExecutionService.ValidateCSharpPayload(new CSharpValidatePayload
                {
                    code = "new int[1, 1]",
                    mode = "expression",
                    backend = "compiled",
                    variableTypes = new[]
                    {
                        new CSharpValidationVariablePayload { name = "value", typeName = "System.Int32" },
                    },
                }));
            Assert.That(unsupported.Code, Is.EqualTo("CSHARP_COMPILED_UNSUPPORTED_NODE"));
            Assert.That(ExecutionThrowingGetterFixture.GetterCallCount, Is.Zero);
        }

























        private static DynamicTypeSpec CallbackSpec(string suffix, DynamicCallbackPolicySpec policy)
        {
            return new DynamicTypeSpec
            {
                typeName = "UPilot.Tests.DynamicCallback" + suffix + "_" + Guid.NewGuid().ToString("N"),
                interfaces = new[] { typeof(IExecutionEmitFixture).FullName },
                methods = new[]
                {
                    new DynamicMethodSpec
                    {
                        name = "Increment", returnType = "System.Int32", callbackHandle = "callback",
                        parameters = new[] { new DynamicParameterSpec { name = "value", typeName = "System.Int32" } },
                        implements = typeof(IExecutionEmitFixture).FullName + ".Increment",
                        callbackPolicy = policy,
                    },
                },
            };
        }

        private static DynamicTypeSpec MixedPropertySpec(string suffix, string getterBody, string setterBody)
        {
            return new DynamicTypeSpec
            {
                typeName = "UPilot.Tests.DynamicMixedProperty" + suffix + "_" + Guid.NewGuid().ToString("N"),
                fields = new[] { new DynamicFieldSpec { name = "_value", typeName = "System.Int32" } },
                properties = new[]
                {
                    new DynamicPropertySpec
                    {
                        name = "Value", typeName = "System.Int32", backingField = "_value",
                        getterBody = getterBody, setterBody = setterBody,
                    },
                },
            };
        }

        private static void AssertSpan(ExecutionContractException error, string stage)
        {
            Assert.That(error.Detail.ContainsKey("stage"), Is.True, error.Message);
            Assert.That(error.Detail["stage"], Is.EqualTo(stage));
            Assert.That(error.Detail.ContainsKey("sourceSpan"), Is.True, error.Message);
            Assert.That(error.Detail["sourceSpan"], Is.TypeOf<ExecutionSourceSpan>());
            var span = (ExecutionSourceSpan)error.Detail["sourceSpan"];
            Assert.That(span.start, Is.GreaterThanOrEqualTo(0));
            Assert.That(span.length, Is.GreaterThan(0));
            Assert.That(span.end, Is.EqualTo(span.start + span.length));
            Assert.That(span.line, Is.GreaterThanOrEqualTo(1));
            Assert.That(span.column, Is.GreaterThanOrEqualTo(1));
            Assert.That(span.endLine, Is.GreaterThanOrEqualTo(span.line));
            Assert.That(span.endColumn, Is.GreaterThanOrEqualTo(1));
        }
    }
}
