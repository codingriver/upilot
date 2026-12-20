// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Execution;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class ReflectionFindMessage  { public ReflectionFindPayload payload; }
    [Serializable] public class TypeExistsMessage { public TypeExistsPayload payload; }
    [Serializable] public class TypeExistsPayload { public string typeName = ""; }
    [Serializable]
    public class ReflectionFindPayload
    {
        public string typeName   = "";
        public string methodName = "";
    }

    [Serializable] public class ReflectionCallMessage  { public ReflectionCallPayload payload; }
    [Serializable]
    public class ReflectionCallPayload
    {
        public string typeName          = "";
        public string methodName        = "";
        public string argumentsJson = "";
        public string[] parameterTypeNames = Array.Empty<string>();
        public string[] genericTypeArguments = Array.Empty<string>();
        public string targetHandle = "";
        public string sessionId = "";
        public string awaitMode = "auto";
        public int awaitTimeoutMs = 3000;
        public string resultMode = "auto";
    }

    [Serializable]
    public class ReflectionMethodInfoPayload
    {
        public string typeName;
        public string methodName;
        public string returnType;
        public bool   isStatic;
        public List<ReflectionParamInfoPayload> parameters = new();
    }

    [Serializable]
    public class ReflectionParamInfoPayload
    {
        public string name;
        public string type;
    }

    [Serializable]
    public class ReflectionFindResultPayload
    {
        public List<ReflectionMethodInfoPayload> methods = new();
    }

    [Serializable]
    public class TypeExistsResultPayload
    {
        public bool exists;
        public string requestedTypeName;
        public string fullName;
        public string assembly;
        public bool isPublic;
        public bool ambiguous;
        public List<string> candidates = new();
    }

    [Serializable]
    public class ReflectionCallResultPayload
    {
        public string typeName;
        public string methodName;
        public string invokedSignature;
        public TypedValueResult resultValue;
        public List<ReflectionRefOutResultPayload> refOutArguments = new();
        public bool wasAwaitable;
        public string awaitableStatus;
    }

    [Serializable]
    public class ReflectionRefOutResultPayload
    {
        public string name;
        public string direction;
        public TypedValueResult value;
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotReflectionService
    {
        private readonly UPilotBridge _bridge;
        private readonly UPilotExecutionService _execution;

        public UPilotReflectionService(UPilotBridge bridge, UPilotExecutionService execution)
        {
            _bridge = bridge;
            _execution = execution ?? throw new ArgumentNullException(nameof(execution));
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("reflection.find", HandleFindAsync);
            _bridge.Router.Register("reflection.call", HandleCallAsync);
            _bridge.Router.Register("reflection.typeExists", HandleTypeExistsAsync);
        }

        private async Task HandleTypeExistsAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<TypeExistsMessage>(json)?.payload ?? new TypeExistsPayload();
            if (string.IsNullOrWhiteSpace(payload.typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "typeName is required.", token, "reflection.typeExists");
                return;
            }

            var tcs = new TaskCompletionSource<TypeExistsResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var candidates = ReflectionCache.FindTypes(payload.typeName);
                    var result = new TypeExistsResultPayload
                    {
                        requestedTypeName = payload.typeName,
                        exists = candidates.Count == 1,
                        ambiguous = candidates.Count > 1,
                        candidates = candidates
                            .Select(type => $"{type.FullName}, {type.Assembly.GetName().Name}")
                            .OrderBy(value => value, StringComparer.Ordinal)
                            .ToList(),
                    };
                    if (candidates.Count == 1)
                    {
                        var type = candidates[0];
                        result.fullName = type.FullName ?? type.Name;
                        result.assembly = type.Assembly.GetName().Name;
                        result.isPublic = type.IsPublic || type.IsNestedPublic;
                    }
                    tcs.SetResult(result);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await _bridge.SendResultAsync(id, "reflection.typeExists", await tcs.Task, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "TYPE_QUERY_FAILED", ex.Message, token, "reflection.typeExists", errorDetail: null, exception: ex);
            }
        }

        // ── reflection.find ─────────────────────────────────────────────────────

        private async Task HandleFindAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ReflectionFindMessage>(json);
            var p   = msg?.payload ?? new ReflectionFindPayload();

            if (string.IsNullOrEmpty(p.typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "typeName is required.", token, "reflection.find");
                return;
            }

            var tcs = new TaskCompletionSource<ReflectionFindResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var type = ReflectionCache.FindType(p.typeName);
                    if (type == null)
                    {
                        tcs.SetException(new Exception($"Type not found: {p.typeName}"));
                        return;
                    }

                    var result = new ReflectionFindResultPayload();
                    var flags = BindingFlags.Public | BindingFlags.NonPublic |
                                BindingFlags.Static | BindingFlags.Instance;

                    MethodInfo[] methods;
                    if (!string.IsNullOrEmpty(p.methodName))
                    {
                        // Find specific method(s) by name
                        methods = Array.FindAll(type.GetMethods(flags), m => m.Name == p.methodName);
                    }
                    else
                    {
                        methods = type.GetMethods(flags);
                    }

                    foreach (var m in methods)
                    {
                        // Skip compiler-generated and property accessors for cleaner output
                        if (m.IsSpecialName) continue;

                        var info = new ReflectionMethodInfoPayload
                        {
                            typeName   = type.FullName,
                            methodName = m.Name,
                            returnType = m.ReturnType.FullName ?? m.ReturnType.Name,
                            isStatic   = m.IsStatic,
                        };

                        foreach (var param in m.GetParameters())
                        {
                            info.parameters.Add(new ReflectionParamInfoPayload
                            {
                                name = param.Name,
                                type = param.ParameterType.FullName ?? param.ParameterType.Name,
                            });
                        }

                        result.methods.Add(info);
                    }

                    tcs.SetResult(result);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "reflection.find", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "REFLECTION_FIND_FAILED", ex.Message, token, "reflection.find", errorDetail: null, exception: ex);
            }
        }

        // ── reflection.call ─────────────────────────────────────────────────────

        private Task HandleCallAsync(string id, string json, CancellationToken token) =>
            HandleCallAsync(id, json, token, action => _bridge.EnqueueTracked(id, action),
                result => _bridge.SendResultAsync(id, "reflection.call", result, token),
                error => _execution.SendContractErrorAsync(id, "reflection.call", error, token));

        internal async Task HandleCallAsync(string id, string json, CancellationToken token,
            Action<Action> enqueue, Func<ReflectionCallResultPayload, Task> sendResult,
            Func<ExecutionContractException, Task> sendError)
        {
            var boundary = new CallExecutionBoundary();
            try
            {
                var definitions = Flow.FlowEditorModules.Current.Definitions;
                var root = definitions.ParseObject(json);
                var payload = definitions.SchemaProperty(root, "payload");
                definitions.RequireType(payload, "object");
                var allowed = new HashSet<string>(typeof(ReflectionCallPayload).GetFields().Select(field => field.Name), StringComparer.Ordinal);
                foreach (var field in payload.Elements())
                    if (!allowed.Contains(definitions.SchemaName(field)))
                        throw new ExecutionContractException("INVALID_PARAMS", "Unknown reflection field: " + definitions.SchemaName(field));
                var msg = JsonUtility.FromJson<ReflectionCallMessage>(json);
                var result = await ExecuteCallAsync(msg?.payload ?? new ReflectionCallPayload(),
                    token, enqueue, boundary);
                await sendResult(result);
            }
            catch (Exception ex)
            {
                await sendError(CallError(ex, boundary.SideEffectsMayHaveOccurred));
            }
        }

        internal sealed class CallExecutionBoundary
        {
            private int _entered;
            internal bool SideEffectsMayHaveOccurred => Volatile.Read(ref _entered) != 0;
            internal void Enter() => Interlocked.Exchange(ref _entered, 1);
        }

        internal static void ValidateCall(ReflectionCallPayload p)
        {
            p.awaitMode = string.IsNullOrWhiteSpace(p.awaitMode) ? "auto" : p.awaitMode.Trim().ToLowerInvariant();
            p.resultMode = string.IsNullOrWhiteSpace(p.resultMode) ? "auto" : p.resultMode.Trim().ToLowerInvariant();
            if (p.awaitMode != "auto" && p.awaitMode != "always" && p.awaitMode != "never")
                throw new ExecutionContractException("INVALID_AWAIT_MODE", "awaitMode must be auto, always or never.");
            if (p.resultMode != "auto" && p.resultMode != "inline" && p.resultMode != "handle")
                throw new ExecutionContractException("INVALID_RESULT_MODE", "resultMode must be auto, inline or handle.");
            if (p.resultMode == "handle" && string.IsNullOrWhiteSpace(p.sessionId))
                throw new ExecutionContractException("SESSION_REQUIRED", "resultMode=handle requires a persistent session.");
            if (string.IsNullOrWhiteSpace(p.methodName) ||
                (string.IsNullOrEmpty(p.typeName) && string.IsNullOrEmpty(p.targetHandle)))
                throw new ExecutionContractException("INVALID_PARAMS", "methodName and either typeName or targetHandle are required.");
            UPilotExecutionService.ValidateArgumentStructure(p.argumentsJson);
        }

        internal static ExecutionContractException CallError(Exception ex, bool sideEffects)
        {
            var original = UPilotExecutionService.UnwrapInvocationException(ex);
            var contract = ex as ExecutionContractException ?? original as ExecutionContractException;
            var detail = new Dictionary<string, object>(contract?.Detail ?? new Dictionary<string, object>());
            UPilotExecutionService.PreserveExceptionEvidence(detail, ex);
            bool priorSideEffects = detail.TryGetValue("sideEffectsMayHaveOccurred", out var prior)
                && prior is bool occurred && occurred;
            sideEffects = sideEffects || priorSideEffects;
            detail["sideEffectsMayHaveOccurred"] = sideEffects;
            if (!detail.ContainsKey("stage"))
                detail["stage"] = original is OperationCanceledException ? "cancelled" : sideEffects ? "runtime" : "bind";
            detail["nextAction"] = sideEffects
                ? "Inspect the original request and actual state; do not replay the target."
                : "Correct the request and call once; the target has not executed.";
            return new ExecutionContractException(contract?.Code ??
                (original is OperationCanceledException ? "EXECUTION_CANCELLED" : "REFLECTION_CALL_FAILED"),
                contract?.Message ?? original.Message, detail);
        }

        internal async Task<ReflectionCallResultPayload> ExecuteCallAsync(
            ReflectionCallPayload p, CancellationToken token, Action<Action> enqueue,
            CallExecutionBoundary boundary = null)
        {
            boundary = boundary ?? new CallExecutionBoundary();
            try
            {
                ValidateCall(p);
                var completion = new TaskCompletionSource<ReflectionCallResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancellation = token.Register(() => completion.TrySetCanceled(token));
                enqueue(() => { if (!completion.Task.IsCompleted) _ = InvokeAndEncodeAsync(); });
                return await completion.Task;

                async Task InvokeAndEncodeAsync()
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!string.IsNullOrWhiteSpace(p.sessionId)) _execution.Sessions.Get(p.sessionId);
                        object target = null;
                        bool isStatic = string.IsNullOrWhiteSpace(p.targetHandle);
                        if (!string.IsNullOrWhiteSpace(p.targetHandle))
                        {
                            target = p.targetHandle.StartsWith("window:", StringComparison.Ordinal)
                                ? UPilotWindowInputRegistry.ResolveHandle(p.targetHandle)
                                : _execution.Sessions.Resolve(p.sessionId, p.targetHandle);
                            if (target == null)
                                throw new ExecutionContractException("HANDLE_TARGET_INVALID", "targetHandle resolved to null.");
                            isStatic = false;
                        }

                        var type = target?.GetType() ?? ReflectionCache.FindType(p.typeName);
                        if (type == null)
                            throw new ExecutionContractException("TYPE_NOT_FOUND", $"Type not found: {p.typeName}");

                        var exactTypes = p.parameterTypeNames ?? Array.Empty<string>();
                        foreach (var name in exactTypes)
                            if (ExecutionTypeResolver.Resolve(name) == null)
                                throw new ExecutionContractException("TYPE_NOT_FOUND", "Parameter type not found: " + name);
                        var genericTypes = (p.genericTypeArguments ?? Array.Empty<string>())
                            .Select(name => ExecutionTypeResolver.Resolve(name) ?? throw new ExecutionContractException("TYPE_NOT_FOUND", "Generic type argument not found: " + name))
                            .ToArray();
                        var parsedArguments = UPilotExecutionService.ParseArguments(p.argumentsJson);
                        _execution.ValidateArgumentBindings(parsedArguments, p.sessionId);
                        var argumentShape = parsedArguments.items
                            .Select(item => new ExecutionValue { Name = item.name, Direction = item.direction }).ToList();
                        MethodBinder.ValidateShape(type, p.methodName, isStatic, argumentShape, exactTypes, genericTypes);
                        var supplied = _execution.DecodeArguments(parsedArguments, p.sessionId, boundary.Enter);
                        // Binding may convert a user-defined value through IConvertible.
                        if (supplied.Any(value => value.Value != null && !value.Value.GetType().IsPrimitive
                            && !value.Value.GetType().IsEnum && !(value.Value is string) && !(value.Value is decimal)))
                            boundary.Enter();
                        var bound = MethodBinder.Bind(type, p.methodName, isStatic, supplied, exactTypes, genericTypes);

                        var state = InvokeBoundMethod(type, bound, target, boundary);
                        // Keep result/ref-out encoding on the same Unity context after an actual await.
                        var awaited = await AwaitableAdapter.AwaitAsync(state.Result, p.awaitMode, p.awaitTimeoutMs, token);
                        token.ThrowIfCancellationRequested();
                        completion.TrySetResult(BuildCallResult(state, awaited.Value, awaited.WasAwaitable, awaited.Status, p));
                    }
                    catch (TargetInvocationException error) { completion.TrySetException(error.InnerException ?? error); }
                    catch (Exception error) { completion.TrySetException(error); }
                }
            }
            catch (Exception error)
            {
                throw CallError(error, boundary.SideEffectsMayHaveOccurred);
            }
        }

        private static ReflectionInvocationState InvokeBoundMethod(Type type, BoundInvocation bound,
            object target, CallExecutionBoundary boundary)
        {
            boundary.Enter();
            return new ReflectionInvocationState { Type = type, Bound = bound,
                Result = bound.Method.Invoke(target, bound.Arguments) };
        }

        private ReflectionCallResultPayload BuildCallResult(ReflectionInvocationState state,
            object value, bool wasAwaitable, string awaitableStatus, ReflectionCallPayload p)
        {
            var typed = _execution.EncodeResult(value, p.sessionId, p.resultMode);
            var resultPayload = new ReflectionCallResultPayload
            {
                typeName = state.Type.FullName ?? p.typeName,
                methodName = p.methodName,
                invokedSignature = state.Bound.Signature,
                resultValue = typed,
                wasAwaitable = wasAwaitable,
                awaitableStatus = awaitableStatus,
            };
            foreach (var pair in state.Bound.SourceArguments)
            {
                var parameter = state.Bound.Parameters[pair.Key];
                if (!parameter.ParameterType.IsByRef && !parameter.IsOut) continue;
                resultPayload.refOutArguments.Add(new ReflectionRefOutResultPayload
                {
                    name = parameter.Name,
                    direction = parameter.IsOut ? "out" : "ref",
                    value = _execution.EncodeResult(state.Bound.Arguments[pair.Key], p.sessionId, p.resultMode),
                });
            }
            return resultPayload;
        }

        /// <summary>A pure exact binding; preparation does not invoke target methods or type initializers.</summary>
        internal sealed class PreparedSynchronousCall
        {
            internal readonly BoundInvocation Bound;
            internal readonly Type DeclaringType;
            internal readonly string ArgumentsJson;
            internal MethodInfo Method => Bound.Method;
            internal string Signature => Bound.Signature;
            internal string TypeIdentity => DeclaringType.AssemblyQualifiedName;
            internal string[] ParameterTypeNames => Bound.Parameters.Select(parameter => parameter.ParameterType.FullName).ToArray();
            internal object[] Arguments => (object[])Bound.Arguments.Clone();
            internal Type ReturnType => Method.ReturnType;
            internal string ReturnTypeName => ReturnType.FullName;

            internal PreparedSynchronousCall(Type type, BoundInvocation bound, string argumentsJson)
            { DeclaringType = type; Bound = bound; ArgumentsJson = argumentsJson; }
        }

        internal static PreparedSynchronousCall PrepareSynchronousCall(string typeName, string methodName,
            string[] parameterTypeNames, string argumentsJson)
            => PrepareFlowMethod(typeName, methodName, parameterTypeNames, argumentsJson, signatureOnly: false);

        // Resolve and validate the real signature even if parameter values are not available until dispatch.
        // The validation-only bound object never escapes as an invocable preparation.
        internal static Type SynchronousReturnType(string typeName, string methodName, string[] parameterTypeNames)
            => PrepareFlowMethod(typeName, methodName, parameterTypeNames, null, signatureOnly: true).ReturnType;

        private static PreparedSynchronousCall PrepareFlowMethod(string typeName, string methodName,
            string[] parameterTypeNames, string argumentsJson, bool signatureOnly)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(typeName) || typeName != typeName.Trim()
                    || string.IsNullOrWhiteSpace(methodName) || methodName != methodName.Trim()
                    || parameterTypeNames == null)
                    throw new ExecutionContractException("METHOD_CALL_ARGUMENT_INVALID", "Exact type, method and parameterTypeNames are required.");
                // An exact full CLR name needs one metadata lookup per loaded assembly, not a scan of every type
                // per selection. Do not cache ambiguity across dynamically added types or load new assemblies.
                int separator = typeName.IndexOf(',');
                string fullName = separator < 0 ? typeName : typeName.Substring(0, separator);
                var types = fullName.IndexOfAny(new[] { '[', ']', '\\' }) >= 0 ? ReflectionCache.FindTypes(typeName)
                    : AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(fullName, false, false))
                        .Where(t => t != null && (t.FullName == typeName || t.AssemblyQualifiedName == typeName)).Distinct().ToList();
                if (types.Count == 0 && !fullName.Contains(".")) types = ReflectionCache.FindTypes(typeName);
                if (types.Count != 1)
                    throw new ExecutionContractException(types.Count == 0 ? "TYPE_NOT_FOUND" : "TYPE_AMBIGUOUS", "Expected one loaded type: " + typeName);
                var type = types[0];
                if ((type.FullName != typeName && type.AssemblyQualifiedName != typeName) || type.IsGenericType)
                    throw new ExecutionContractException("METHOD_CALL_UNSUPPORTED", "Use the full name of a non-generic type.");
                var parameterTypes = parameterTypeNames.Select(SynchronousParameterType).ToArray();
                System.Xml.Linq.XElement[] values = null;
                if (!signatureOnly)
                {
                    var codec = Flow.FlowEditorModules.Current.Definitions;
                    codec.ValidateArtifactJson(argumentsJson);
                    var root = codec.ParseJson(argumentsJson); codec.RequireType(root, "array");
                    values = root.Elements().ToArray();
                    if (values.Length != parameterTypes.Length) throw InvalidFlowParameter("parameters", "Count must exactly match parameterTypeNames.");
                }
                var supplied = new List<ExecutionValue>(parameterTypes.Length);
                int remainingElements = 1024;
                for (int i = 0; i < parameterTypes.Length; i++)
                {
                    Type declared = parameterTypes[i];
                    object value = signatureOnly ? (declared.IsValueType ? Activator.CreateInstance(declared) : null)
                        : ReadFlowParameter(values[i], declared, "parameters[" + i + "]", ref remainingElements);
                    supplied.Add(new ExecutionValue { DeclaredType = declared, Value = value });
                }
                var bound = MethodBinder.Bind(type, methodName, true, supplied, parameterTypeNames,
                    Array.Empty<Type>(), allowNonPublic: false, requireExactParameterTypes: true);
                var method = bound.Method;
                var parameters = bound.Parameters;
                if (!method.IsPublic || !method.IsStatic || method.IsGenericMethod || method.ContainsGenericParameters
                    || method.IsSpecialName || method.IsAbstract || (method.Attributes & MethodAttributes.PinvokeImpl) != 0
                    || method.IsDefined(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false)
                    || method.IsDefined(typeof(System.Runtime.CompilerServices.IteratorStateMachineAttribute), false)
                    || parameters.Length != parameterTypes.Length
                    || parameters.Where((parameter, index) => parameter.ParameterType != parameterTypes[index]
                        || parameter.IsOptional || parameter.IsOut || parameter.ParameterType.IsByRef
                        || parameter.IsDefined(typeof(ParamArrayAttribute), false)).Any()
                    || method.ReturnType != typeof(void) && method.ReturnType != typeof(string[]) && !IsSynchronousValueType(method.ReturnType))
                    throw new ExecutionContractException("METHOD_CALL_UNSUPPORTED", "Expected a public static synchronous method with an exact simple signature; optional, params, ref/out, generic and asynchronous methods are unsupported.");
                return new PreparedSynchronousCall(type, bound, argumentsJson);
            }
            catch (Exception ex) { throw CallError(ex, false); }
        }

        internal ReflectionCallResultPayload InvokePreparedSynchronousCall(PreparedSynchronousCall prepared,
            CallExecutionBoundary boundary)
        {
            boundary = boundary ?? new CallExecutionBoundary();
            try
            {
                if (prepared == null) throw new ArgumentNullException(nameof(prepared));
                var state = InvokeBoundMethod(prepared.DeclaringType, prepared.Bound, null, boundary);
                if (state.Result is float single && (float.IsNaN(single) || float.IsInfinity(single))
                    || state.Result is double number && (double.IsNaN(number) || double.IsInfinity(number)))
                    throw new ExecutionContractException("METHOD_CALL_RESULT_INVALID", "The method returned a non-finite number.");
                return BuildCallResult(state, state.Result, false, "NotAwaitable", new ReflectionCallPayload
                    { typeName = prepared.DeclaringType.FullName, methodName = prepared.Method.Name, resultMode = "inline" });
            }
            catch (Exception ex) { throw CallError(ex, boundary.SideEffectsMayHaveOccurred); }
        }

        private static bool IsSynchronousValueType(Type type) => type == typeof(bool) || type == typeof(int)
            || type == typeof(long) || type == typeof(float) || type == typeof(double) || type == typeof(string);

        private static Type SynchronousParameterType(string name)
        {
            bool array = name != null && name.EndsWith("[]", StringComparison.Ordinal);
            string original = name;
            if (array) name = name.Substring(0, name.Length - 2);
            var type = name == "System.Boolean" ? typeof(bool) : name == "System.Int32" ? typeof(int)
                : name == "System.Int64" ? typeof(long) : name == "System.Single" ? typeof(float)
                : name == "System.Double" ? typeof(double) : name == "System.String" ? typeof(string) : null;
            if (type == null) throw new ExecutionContractException("METHOD_CALL_ARGUMENT_INVALID", "Unsupported parameter type: " + original);
            return array ? type.MakeArrayType() : type;
        }

        private static ExecutionContractException InvalidFlowParameter(string path, string reason) =>
            new ExecutionContractException("METHOD_CALL_ARGUMENT_INVALID", path + ": " + reason,
                new Dictionary<string, object> { ["argumentPath"] = path });

        private static object ReadFlowParameter(System.Xml.Linq.XElement value, Type declared, string path, ref int remaining)
        {
            string kind = (string)value.Attribute("type");
            if (declared.IsArray)
            {
                if (kind != "array") throw InvalidFlowParameter(path, "Expected a one-dimensional JSON array.");
                int count = value.Elements().Count();
                if (count > remaining) throw InvalidFlowParameter(path, "Array parameters exceed 1024 elements in total.");
                remaining -= count;
                var element = declared.GetElementType(); var array = Array.CreateInstance(element, count); int i = 0;
                foreach (var child in value.Elements())
                {
                    array.SetValue(ReadFlowParameter(child, element, path + "[" + i + "]", ref remaining), i);
                    i++;
                }
                return array;
            }
            if (declared == typeof(string) && (kind == "string" || kind == "null")) return kind == "null" ? null : value.Value;
            if (declared == typeof(bool) ? kind != "boolean" : declared == typeof(string) || kind != "number")
                throw InvalidFlowParameter(path, "Expected " + declared.FullName + ", got JSON " + kind + ".");
            try { return UPilotExecutionService.ParseLiteral(value.Value, declared); }
            catch (Exception error) when (error is FormatException || error is OverflowException || error is ExecutionContractException)
            { throw InvalidFlowParameter(path, error.Message); }
        }

        private sealed class ReflectionInvocationState
        {
            public Type Type;
            public BoundInvocation Bound;
            public object Result;
        }

    }
}
