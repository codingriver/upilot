using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Reads compiled source declarations without invoking factories or creating their owning types.</summary>
    public sealed class FlowPlanSourceDiscovery
    {
        private sealed class Entry
        {
            internal MethodInfo Method;
            internal MethodInfo Capture;
            internal FlowCSharpPlanSource Source;
        }
        private readonly Entry[] _entries;

        public FlowPlanSourceDiscovery() : this(TypeCache.GetMethodsWithAttribute<FlowPlanSourceAttribute>()
            .Select(method => new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(method,
                method.GetCustomAttribute<FlowPlanSourceAttribute>(false)))) { }

        internal FlowPlanSourceDiscovery(IEnumerable<KeyValuePair<MethodInfo, FlowPlanSourceAttribute>> candidates)
        {
            _entries = candidates.Where(pair => pair.Value != null).Select(pair => Describe(pair.Key, pair.Value))
                .OrderBy(entry => entry.Source.sourceKey, StringComparer.Ordinal).ToArray();
            foreach (var group in _entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Source.id))
                .GroupBy(entry => entry.Source.id, StringComparer.Ordinal).Where(group => group.Count() > 1))
                foreach (var entry in group)
                    Reject(entry.Source, "FLOW_CSHARP_SOURCE_DUPLICATE", "id", "C# Flow source ID is duplicated: " + group.Key);
        }

        private static Entry Describe(MethodInfo method, FlowPlanSourceAttribute attribute)
        {
            var type = method.DeclaringType;
            string signature = method.Name + "`" + method.GetGenericArguments().Length + "("
                + string.Join(",", method.GetParameters().Select(parameter => parameter.ParameterType.AssemblyQualifiedName)) + ")";
            var source = new FlowCSharpPlanSource {
                sourceKey = "csharp:" + type.Assembly.GetName().Name + "/" + type.FullName + "/" + signature,
                id = attribute.Id, displayName = string.IsNullOrWhiteSpace(attribute.DisplayName) ? attribute.Id : attribute.DisplayName,
                typeName = type.FullName, methodName = method.Name, assemblyName = type.Assembly.GetName().Name,
                implementationRevision = method.Module.ModuleVersionId.ToString("D"), valid = true,
                backgroundSafe = attribute.BackgroundSafe, captureMethod = attribute.CaptureMethod ?? ""
            };
            if (string.IsNullOrWhiteSpace(source.id) || source.id != source.id.Trim()
                || source.id.Any(char.IsControl))
                Reject(source, "FLOW_CSHARP_SOURCE_ID_INVALID", "id", "A nonblank stable ID without surrounding whitespace or control characters is required.");
            bool captures = !string.IsNullOrEmpty(source.captureMethod);
            var parameters = method.GetParameters();
            if (!method.IsPublic || !method.IsStatic || method.IsGenericMethod || method.ContainsGenericParameters
                || method.IsSpecialName || type.IsGenericType || type.ContainsGenericParameters || !type.IsVisible
                || (captures ? parameters.Length != 1 || parameters[0].ParameterType != typeof(string) : parameters.Length != 0)
                || method.ReturnType != typeof(string))
                Reject(source, "FLOW_CSHARP_SOURCE_SIGNATURE_INVALID", "method",
                    "Expected a public static nongeneric string method; CaptureMethod requires exactly one string parameter, otherwise no parameters.");
            MethodInfo capture = null;
            if (captures)
            {
                var candidates = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(item => item.Name == source.captureMethod && !item.IsGenericMethod && !item.IsSpecialName
                        && item.GetParameters().Length == 0 && item.ReturnType == typeof(string)).ToArray();
                if (candidates.Length != 1)
                    Reject(source, "FLOW_CSHARP_CAPTURE_SIGNATURE_INVALID", "captureMethod",
                        "CaptureMethod must name one public static nongeneric parameterless string method declared on the source type.");
                else capture = candidates[0];
            }
            return new Entry { Method = method, Capture = capture, Source = source };
        }

        private static void Reject(FlowCSharpPlanSource source, string code, string field, string message)
        {
            source.valid = false;
            source.diagnostics = source.diagnostics.Concat(new[] { new FlowSourceDiagnostic {
                code = code, path = field, message = message, severity = "error", stage = "discovery", sourcePath = source.sourceKey
            } }).ToArray();
        }

        public FlowCSharpPlanSource[] Catalog() => _entries.Select(entry => FlowJson.Copy(entry.Source)).ToArray();

        public bool IsCurrent(string sourceKey, string revision) => _entries.Any(entry => entry.Source.valid
            && entry.Source.sourceKey == sourceKey && entry.Source.implementationRevision == revision);

        // Runner selections identify a source, not the version of its old presentation preview.
        // Resolve once at preparation; Capture and Build then use this same discovery snapshot.
        internal FlowCSharpPlanSource ResolveCurrent(string sourceKey)
        {
            var entry = _entries.SingleOrDefault(candidate => candidate.Source.sourceKey == sourceKey);
            if (entry == null)
                throw new FlowArgumentValidationException("FLOW_CSHARP_SOURCE_MISSING", "sourceKey",
                    "The selected C# source no longer exists: " + sourceKey);
            if (!entry.Source.valid)
                throw new FlowArgumentValidationException("FLOW_CSHARP_SOURCE_INVALID", "sourceKey",
                    "The current C# source declaration is invalid: " + sourceKey + "; "
                    + string.Join("; ", entry.Source.diagnostics.Select(item => item.code + " " + item.message)));
            return FlowJson.Copy(entry.Source);
        }

        /// <summary>Explicitly constructs once. It never validates, starts, retries or caches a run.</summary>
        private Entry Find(string sourceKey, string revision, bool requireValid = true)
        {
            var entry = _entries.SingleOrDefault(candidate => candidate.Source.sourceKey == sourceKey);
            if (entry == null || requireValid && !entry.Source.valid || entry.Source.implementationRevision != revision)
                throw new FlowArgumentValidationException("FLOW_CSHARP_SOURCE_STALE", "sourceKey",
                    "The C# source is missing, invalid or recompiled; scan the catalog again.");
            return entry;
        }

        internal FlowCSharpPlanSource DescribeSource(string sourceKey, string revision) =>
            FlowJson.Copy(Find(sourceKey, revision, false).Source);

        // The caller captures on the main thread before dispatching any BackgroundSafe builder.
        internal string Capture(string sourceKey, string revision)
        {
            var capture = Find(sourceKey, revision).Capture;
            return capture == null ? null : Invoke(capture, null);
        }

        internal string Build(string sourceKey, string revision) => Build(sourceKey, revision, null);

        internal string Build(string sourceKey, string revision, string captured)
        {
            var entry = Find(sourceKey, revision);
            return Invoke(entry.Method, entry.Capture == null ? null : new object[] { captured });
        }

        private static string Invoke(MethodInfo method, object[] arguments)
        {
            try { return (string)method.Invoke(null, arguments); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }
    }
}
