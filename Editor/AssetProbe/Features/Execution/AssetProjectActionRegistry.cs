// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    public sealed class AssetProjectActionInfo
    {
        public string id, version, label, parameterSchema, inputScope, outputScope, cancellation;
        public string effects, knownIndirectEffects, outputs;
        public string[] modes;
        public int executionTimeoutSeconds;
        public bool triggersImport, triggersCompilation, callsExternal;
        public bool supportsPreview;
    }

    /// <summary>Explicit registration only. Implementations must declare effects, validate typed parameters and verify normal results.</summary>
    public interface IAssetProjectAction
    {
        AssetProjectActionInfo Describe();
        object Prepare(string parametersJson);
        IEnumerator Preview(AssetOperationContext context, object frozenParameters);
        IEnumerator Execute(AssetOperationContext context, object frozenParameters);
        IEnumerator Verify(AssetOperationContext context, object frozenParameters);
    }

    public abstract class AssetProjectAction<T> : IAssetProjectAction where T : new()
    {
        public abstract AssetProjectActionInfo Describe();
        protected abstract void Validate(T parameters);
        protected abstract IEnumerator Preview(AssetOperationContext context, T parameters);
        protected abstract IEnumerator Execute(AssetOperationContext context, T parameters);
        protected abstract IEnumerator Verify(AssetOperationContext context, T parameters);
        public object Prepare(string parametersJson) { var value = AssetExecutionJson.Read<T>(parametersJson); Validate(value); return value; }
        IEnumerator IAssetProjectAction.Preview(AssetOperationContext context, object parameters) => Preview(context, (T)parameters);
        IEnumerator IAssetProjectAction.Execute(AssetOperationContext context, object parameters) => Execute(context, (T)parameters);
        IEnumerator IAssetProjectAction.Verify(AssetOperationContext context, object parameters) => Verify(context, (T)parameters);
    }

    public static class AssetProjectActions
    {
        private sealed class Registration { internal IAssetProjectAction Action; internal string FrozenInfo; }
        private static readonly Dictionary<string, Registration> Actions = new Dictionary<string, Registration>(StringComparer.Ordinal);
        public static void Register(IAssetProjectAction action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            var info = action.Describe();
            if (info == null || string.IsNullOrWhiteSpace(info.id) || string.IsNullOrWhiteSpace(info.version) ||
                string.IsNullOrWhiteSpace(info.parameterSchema) || string.IsNullOrWhiteSpace(info.inputScope) ||
                string.IsNullOrWhiteSpace(info.outputScope) || string.IsNullOrWhiteSpace(info.cancellation) ||
                string.IsNullOrWhiteSpace(info.effects) || string.IsNullOrWhiteSpace(info.knownIndirectEffects) || string.IsNullOrWhiteSpace(info.outputs) ||
                info.executionTimeoutSeconds < 1 || info.executionTimeoutSeconds > 600 ||
                info.modes == null || info.modes.Length != 1 || info.modes[0] != "EditMode")
                throw new ArgumentException("Project actions require frozen identity/schema, scopes, effects/indirect effects/outputs, cancellation, a 1..600 second execution budget, and modes=[EditMode].");
            if (Actions.ContainsKey(info.id)) throw new InvalidOperationException("Project action already registered: " + info.id);
            Actions.Add(info.id, new Registration { Action = action, FrozenInfo = AssetExecutionJson.Write(info) });
        }
        public static AssetProjectActionInfo[] Catalog() => Actions.Values.Select(a => AssetExecutionJson.Read<AssetProjectActionInfo>(a.FrozenInfo)).OrderBy(a => a.id, StringComparer.Ordinal).ToArray();
        internal static IAssetProjectAction Resolve(string id, string version)
        {
            if (id == null || !Actions.TryGetValue(id, out var registration) || AssetExecutionJson.Read<AssetProjectActionInfo>(registration.FrozenInfo).version != version)
                throw new ArgumentException("Unknown registered project action/version: " + id);
            if (AssetExecutionJson.Write(registration.Action.Describe()) != registration.FrozenInfo)
                throw new InvalidOperationException("project_action_declaration_changed: register a new version/ID; the original frozen declaration cannot drift.");
            return registration.Action;
        }
        internal static AssetProjectActionInfo Description(string id, string version)
        { Resolve(id, version); return AssetExecutionJson.Read<AssetProjectActionInfo>(Actions[id].FrozenInfo); }
    }

    internal sealed class AssetProjectActionAdapter : IAssetOperationAdapter
    {
        private sealed class Plan { internal string Id, Version; internal IAssetProjectAction Action; internal object Parameters; internal AssetProjectActionInfo Info; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "project_action", version = "1", label = "已注册项目动作", kind = "execute",
            schema = AssetExecutionJson.Schema<AssetProjectActionParameters>(),
            parameterType = typeof(AssetProjectActionParameters).AssemblyQualifiedName,
            available = true, previewRequired = true, previewKind = "per_registered_action", targets = "Explicit registered action input/output scope", effects = "Frozen per-action declaration; see projectActions catalog",
            limitation = "No automatic MenuItem/method discovery. Parameter preflight is not a preview of unknown outputs. No replay, retry or compensation." };
        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<AssetProjectActionParameters>(parametersJson);
            var action = AssetProjectActions.Resolve(request.actionId, request.actionVersion);
            context.Boundary();
            var plan = new Plan { Id = request.actionId, Version = request.actionVersion, Action = action, Info = AssetProjectActions.Description(request.actionId, request.actionVersion), Parameters = action.Prepare(request.parametersJson) };
            if (plan.Info.supportsPreview)
            {
                var preview = action.Preview(context, plan.Parameters);
                try { while (preview != null) { RequireDeclaration(plan); context.Boundary(); if (!preview.MoveNext()) break; yield return preview.Current; } }
                finally { context.ReleaseOwned(() => (preview as IDisposable)?.Dispose()); }
            }
            else context.AddItem(new AssetOperationItem { itemId = Guid.NewGuid().ToString("N"), kind = "effect", assetPath = plan.Info.outputScope,
                reason = "parameter_preflight_only: actual outputs cannot be previewed", beforeJson = request.parametersJson, status = "preflight_only" });
            context.AddItem(new AssetOperationItem { itemId = Guid.NewGuid().ToString("N"), kind = "declaration", selected = false,
                status = "frozen_declaration", afterJson = AssetExecutionJson.Write(plan.Info), reason = plan.Info.supportsPreview ? "Registered action preview; see declared effects and coverage." : "Parameter preflight only; actual outputs cannot be previewed." });
            context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            RequireDeclaration(plan);
            context.RestrictExecutionBudget(plan.Info.executionTimeoutSeconds);
            context.Boundary(); context.MarkEffectDispatched();
            bool transition = plan.Info.triggersImport || plan.Info.triggersCompilation;
            if (transition) context.BeginOwnedEditorTransition();
            var execute = plan.Action.Execute(context, plan.Parameters);
            try
            {
                while (execute != null)
                {
                    RequireDeclaration(plan);
                    if (transition) context.TransitionOwnerBoundary(); else context.Boundary();
                    bool more = execute.MoveNext();
                    if (transition) { var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current; }
                    if (!more) break;
                    yield return execute.Current;
                }
            }
            finally { context.ReleaseOwned(() => (execute as IDisposable)?.Dispose()); }
            if (transition)
            {
                if (execute == null) { var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current; }
                context.EndOwnedEditorTransition();
            }
            context.MarkSaved(); context.Boundary();
            var verify = plan.Action.Verify(context, plan.Parameters);
            try { while (verify != null) { RequireDeclaration(plan); context.Boundary(); if (!verify.MoveNext()) break; yield return verify.Current; } }
            finally { context.ReleaseOwned(() => (verify as IDisposable)?.Dispose()); }
            context.MarkVerified(); context.MarkEffectsVerified();
            foreach (var row in context.Items.Where(row => row.kind != "declaration")) row.status = "verified";
        }
        private static void RequireDeclaration(Plan plan)
        { if (!ReferenceEquals(plan.Action, AssetProjectActions.Resolve(plan.Id, plan.Version))) throw new InvalidOperationException("Registered action changed since preview."); }
    }
}
