using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow.Editor
{
    /// <summary>Exact native credentials only. The accepted parent owns states, tickets and outcomes.</summary>
    [InitializeOnLoad]
    public class EditorWindowFixtureResources : IFlowV2NativeResources
    {
        public const string PlainProviderId = "unity.editor.ui-elements/1";
        public const string PlainUiProviderId = "unity.ui-elements/1";
        private static readonly string DomainId = Guid.NewGuid().ToString("N");
        private static readonly Dictionary<string, EditorWindow> Windows = new(StringComparer.Ordinal);
        private static ulong _nextWindowId;
        private static readonly int MainThreadId = Thread.CurrentThread.ManagedThreadId;
        static EditorWindowFixtureResources() { }
        protected readonly string EditorIdentity;
        // These tables contain exact CLR/Unity credentials, never execution phase/state or replay decisions.
        private readonly Dictionary<string, EditorWindow> _hostLeases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UnityEngine.UIElements.VisualElement> _sessionRoots = new(StringComparer.Ordinal);
        public virtual string ProviderId => PlainProviderId;
        public virtual string UiProviderId => PlainUiProviderId;
        public virtual string CapabilityError => "";
        public EditorWindowFixtureResources(string editorIdentity)
        { EditorIdentity = editorIdentity ?? throw new ArgumentNullException(nameof(editorIdentity)); }

        internal static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId) throw new InvalidOperationException("FLOW_FIXTURE_MAIN_THREAD_REQUIRED");
        }
        public static string WindowHandle(EditorWindow window)
        {
            RequireMainThread();
            if (window == null) throw new InvalidOperationException("FLOW_FIXTURE_WINDOW_MISSING");
            foreach (var stale in Windows.Where(pair => pair.Value == null).Select(pair => pair.Key).ToArray()) Windows.Remove(stale);
            foreach (var pair in Windows) if (ReferenceEquals(pair.Value, window)) return pair.Key;
            string id = "window:" + DomainId + ":" + checked(++_nextWindowId).ToString(CultureInfo.InvariantCulture);
            Windows.Add(id, window); return id;
        }
        public static string[] FindWindowHandles(string typeName)
        {
            RequireMainThread();
            Type type = ResolveType(typeName);
            return Resources.FindObjectsOfTypeAll(type).OfType<EditorWindow>().Where(w => w != null && w.GetType() == type)
                .Select(WindowHandle).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        }
        private static Type ResolveType(string name)
        {
            Type type = Type.GetType(name, false);
            if (type == null)
            {
                var types = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).Where(t => t != null).ToArray();
                if (types.Length != 1) throw new InvalidOperationException("FLOW_FIXTURE_HOST_TYPE_UNRESOLVED");
                type = types[0];
            }
            if (!typeof(EditorWindow).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters)
                throw new InvalidOperationException("FLOW_FIXTURE_HOST_TYPE_INVALID");
            return type;
        }
        protected void RequireThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId) throw new InvalidOperationException("FLOW_FIXTURE_MAIN_THREAD_REQUIRED");
            if (!string.IsNullOrEmpty(CapabilityError)) throw new InvalidOperationException(CapabilityError);
        }
        protected static XElement Object(string json)
        {
            if (json == null || json.Length > 262144) throw new FormatException("FLOW_FIXTURE_FACTS_SIZE");
            FlowJsonCodec.ValidateArtifactJson(json); return FlowJsonCodec.ParseObject(json);
        }
        protected static XElement Field(XElement root, string name) => FlowJsonSchema.Property(root, name);
        protected static string Text(XElement root, string name, string fallback = "")
        {
            var field = Field(root, name); if (field == null) return fallback;
            if ((string)field.Attribute("type") == "null") return fallback;
            if ((string)field.Attribute("type") != "string") throw new FormatException("FLOW_FIXTURE_FACT_TYPE:" + name);
            return field.Value;
        }
        protected static bool Flag(XElement root, string name) => Field(root, name)?.Value == "true";
        protected static void Put(XElement root, string name, string value) => FlowJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "string"), value ?? ""));
        protected static void Put(XElement root, string name, bool value) => FlowJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "boolean"), value ? "true" : "false"));
        protected static void Fields(XElement root, params string[] names)
        {
            if ((string)root?.Attribute("type") != "object" || root.Elements().Any(e => !names.Contains(FlowJsonSchema.Name(e), StringComparer.Ordinal)))
                throw new FormatException("FLOW_FIXTURE_ARGUMENT_FIELDS");
        }
        protected static string[] Strings(XElement root, string name)
        {
            var value = Field(root, name);
            if ((string)value?.Attribute("type") != "array" || value.Elements().Any(e => (string)e.Attribute("type") != "string"))
                throw new FormatException("FLOW_FIXTURE_STRING_ARRAY:" + name);
            return value.Elements().Select(e => e.Value).ToArray();
        }
        protected static void PutStrings(XElement root, string name, IEnumerable<string> values) => FlowJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "array"), values.Select(v => new XElement("item", new XAttribute("type", "string"), v))));
        protected static FlowNativeResourceObservation Result(FlowNativeResourceRequest request, XElement facts,
            bool verified = true, string errorCode = "", Exception error = null) =>
            new(request.ResourceId, FlowCanonicalJson.Write(facts), true, verified, errorCode, error);
        // Optional provider credential hooks. Plain UIElements keeps its original facts and semantics.
        protected virtual void RequireInvocationOrigin(FlowNativeResourceRequest request) { }
        protected virtual void StampInvocationOrigin(FlowNativeResourceRequest request, XElement facts) { }
        protected virtual void ValidateInvocationOrigin(string runId, string activationId, XElement facts) { }
        protected XElement Identity(FlowNativeResourceRequest request, string json)
        {
            var facts = Object(json);
            if (Text(facts, "runId") != request.RunId || Text(facts, "activationId") != request.InstanceId
                || Text(facts, "resourceId") != request.ResourceId || Text(facts, "editorIdentity") != EditorIdentity
                || Text(facts, "domainId") != DomainId || Text(facts, "providerId") != ProviderId)
                throw new InvalidOperationException("FLOW_FIXTURE_NATIVE_IDENTITY_STALE");
            ValidateInvocationOrigin(request.RunId, request.InstanceId, facts);
            return facts;
        }
        protected XElement NewFacts(FlowNativeResourceRequest request)
        {
            var facts = Object("{}"); Put(facts, "runId", request.RunId); Put(facts, "activationId", request.InstanceId);
            Put(facts, "resourceId", request.ResourceId); Put(facts, "editorIdentity", EditorIdentity); Put(facts, "domainId", DomainId);
            Put(facts, "providerId", ProviderId); StampInvocationOrigin(request, facts); return facts;
        }
        protected XElement Payload(FlowNativeResourceRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.RunId) || string.IsNullOrWhiteSpace(request.InstanceId)
                || (request.Kind != FlowNativeResourceKind.Host && request.Kind != FlowNativeResourceKind.UiSession))
                throw new InvalidOperationException("FLOW_FIXTURE_REQUEST_INVALID");
            var root = Object(request.PayloadJson);
            Fields(root, "providerId", "uiSessionProviderId", "templateKey", "arguments", "host", "hostFacts", "uiSessionFacts", "closeFrozenHandles");
            if (Text(root, "providerId") != ProviderId || Text(root, "uiSessionProviderId") != UiProviderId)
                throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_ID_MISMATCH");
            return root;
        }
        public virtual void ValidateDefinition(FlowFixtureGroup group)
        {
            RequireThread();
            if (group.DefinitionContractVersion != FlowFixtureGroup.RuntimeContractVersion || group.LifecyclePolicy?.ProviderId != ProviderId
                || group.UiSessionProviderId != UiProviderId || group.LifecyclePolicy.Acquire.Count == 0
                || group.LifecyclePolicy.Acquire[0].Resource != FlowNativeResourceKind.Host
                || group.LifecyclePolicy.Acquire[0].Operation != FlowNativeResourceOperation.Prepare)
                throw new InvalidOperationException("FLOW_FIXTURE_EXPLICIT_BASELINE_REQUIRED");
            ResolveType(group.Host.TypeName);
            foreach (var template in group.LifecyclePolicy.Acquire.Concat(group.LifecyclePolicy.Release))
            {
                if (template.Resource == FlowNativeResourceKind.UiSession && !SupportsSession(template.Operation))
                    throw new InvalidOperationException("FLOW_FIXTURE_SESSION_OPERATION_UNSUPPORTED:" + template.Operation);
                var args = Object(template.ArgumentsJson);
                ValidateOperationArguments(template, args);
            }
        }
        protected virtual void ValidateOperationArguments(FlowFixtureOperationTemplate template, XElement arguments)
        {
            if (template.Operation == FlowNativeResourceOperation.CloseFrozen) Fields(arguments, "windowHandle");
            else Fields(arguments);
        }
        protected virtual bool SupportsSession(FlowNativeResourceOperation operation) => SupportsPlainSessionOperation(operation);
        internal static bool SupportsPlainSessionOperation(FlowNativeResourceOperation operation) =>
            operation == FlowNativeResourceOperation.Create || operation == FlowNativeResourceOperation.Bind
            || operation == FlowNativeResourceOperation.Detach || operation == FlowNativeResourceOperation.Dispose
            || operation == FlowNativeResourceOperation.Observe || operation == FlowNativeResourceOperation.Verify;

        // Read-only preflight. It never constructs a window/session or sets up a test SDK.
        public FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request)
        {
            RequireThread(); RequireInvocationOrigin(request); var payload = Payload(request); var host = Field(payload, "host");
            Fields(host, "typeName", "acquisitionPolicy", "closePolicy", "windowHandle"); ResolveType(Text(host, "typeName"));
            return Result(request, NewFacts(request));
        }
        public virtual FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson)
        {
            RequireThread(); RequireInvocationOrigin(request); Payload(request); var facts = Identity(request, ownedFactsJson);
            if (request.Kind == FlowNativeResourceKind.Host)
            {
                if (Flag(facts, "closed"))
                { if (ExactHostReference(facts) != null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_CLOSE_CHANGED"); }
                else if (!string.IsNullOrEmpty(Text(facts, "windowHandle"))) ExactHost(facts);
            }
            else
            {
                ObservePlainSession(facts);
                if (Flag(facts, "bound") && !ReferenceEquals(_sessionRoots[Text(facts, "sessionLease")], HostFromPayload(request, Payload(request)).rootVisualElement))
                    throw new InvalidOperationException("FLOW_FIXTURE_SESSION_ROOT_REPLACED");
            }
            return Result(request, facts);
        }
        /// <summary>Read-only lookup of the same provider's exact live credentials. Never acquires or focuses a host.</summary>
        public virtual IFlowNativeActionBinding<UnityEngine.UIElements.VisualElement> BindReadyAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            RequireThread();
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner();
            throw new NotSupportedException("FLOW_FIXTURE_NATIVE_ACTION_CAPABILITY_UNAVAILABLE");
        }
        public virtual UnityEngine.UIElements.VisualElement ResolveReadyRoot(string runId, string activationId,
            string hostFactsJson, string uiFactsJson)
        {
            RequireThread();
            // SDK providers have their own simulator credentials and must explicitly implement this port.
            if (ProviderId != PlainProviderId || UiProviderId != PlainUiProviderId)
                throw new NotSupportedException("FLOW_UI_READY_ROOT_PROVIDER_UNSUPPORTED");
            return ResolveReadyPlainRoot(runId, activationId, hostFactsJson, uiFactsJson);
        }
        /// <summary>Read-only exact Host lookup after the concrete provider revalidates its original ready root.</summary>
        public EditorWindow ResolveReadyHost(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            RequireThread();
            var root = ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
            var host = Object(hostFactsJson); var session = Object(uiFactsJson);
            ValidateReadyRootFacts(runId, activationId, host, session);
            var window = ExactHost(host);
            if (root == null || root.panel == null || !ReferenceEquals(root, window.rootVisualElement)
                || !ReferenceEquals(root.panel, window.rootVisualElement.panel))
                throw new InvalidOperationException("FLOW_UI_READY_HOST_ROOT_REPLACED");
            return window;
        }
        /// <summary>Same retained plain-session credentials for an explicitly registered SDK decorator.</summary>
        protected UnityEngine.UIElements.VisualElement ResolveReadyPlainRoot(string runId, string activationId,
            string hostFactsJson, string uiFactsJson)
        {
            RequireThread();
            if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(activationId))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_IDENTITY_REQUIRED");
            var host = Object(hostFactsJson); var session = Object(uiFactsJson);
            ValidateReadyRootFacts(runId, activationId, host, session);
            var window = ExactHost(host); ObservePlainSession(session);
            if (!_sessionRoots.TryGetValue(Text(session, "sessionLease"), out var root)
                || root == null || root.panel == null || !ReferenceEquals(root, window.rootVisualElement))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_REPLACED");
            return root;
        }
        protected void ValidateReadyRootFacts(string runId, string activationId, XElement host, XElement session)
        {
            if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(activationId))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_IDENTITY_REQUIRED");
            if ((string)Field(host, "closed")?.Attribute("type") != "boolean"
                || (string)Field(session, "bound")?.Attribute("type") != "boolean"
                || (string)Field(session, "disposed")?.Attribute("type") != "boolean")
                throw new FormatException("FLOW_UI_READY_ROOT_FLAG_TYPE");
            foreach (var facts in new[] { host, session })
                if (Text(facts, "runId") != runId || Text(facts, "activationId") != activationId
                    || Text(facts, "editorIdentity") != EditorIdentity || Text(facts, "domainId") != DomainId
                    || Text(facts, "providerId") != ProviderId)
                    throw new InvalidOperationException("FLOW_UI_READY_ROOT_IDENTITY_STALE");
            string prefix = runId + "/fixture/" + activationId + "/resource/";
            if (Text(host, "resourceId") != prefix + "Host/main" || Text(session, "resourceId") != prefix + "UiSession/main"
                || Flag(host, "closed") || !Flag(session, "bound") || Flag(session, "disposed"))
                throw new InvalidOperationException("FLOW_UI_READY_ROOT_NOT_BOUND");
            ValidateInvocationOrigin(runId, activationId, host);
            ValidateInvocationOrigin(runId, activationId, session);
        }
        protected EditorWindow ExactHostReference(XElement facts)
        {
            string lease = Text(facts, "hostLease");
            if (!_hostLeases.TryGetValue(lease, out var window) || Text(facts, "domainId") != DomainId)
                throw new InvalidOperationException("FLOW_FIXTURE_HOST_LEASE_MISSING");
            return window;
        }
        protected EditorWindow ExactHost(XElement facts)
        {
            var window = ExactHostReference(facts);
            if (window == null || !Windows.TryGetValue(Text(facts, "windowHandle"), out var bound) || !ReferenceEquals(window, bound)
                || window.GetType().AssemblyQualifiedName != Text(facts, "typeIdentity"))
                throw new InvalidOperationException("FLOW_FIXTURE_HOST_LEASE_STALE");
            return window;
        }
        protected EditorWindow HostFromPayload(FlowNativeResourceRequest request, XElement payload)
        {
            var host = Field(payload, "hostFacts");
            string expectedId = request.RunId + "/fixture/" + request.InstanceId + "/resource/Host/main";
            if (Text(host, "runId") != request.RunId || Text(host, "activationId") != request.InstanceId
                || Text(host, "resourceId") != expectedId || Text(host, "domainId") != DomainId
                || Text(host, "editorIdentity") != EditorIdentity || Text(host, "providerId") != ProviderId)
                throw new InvalidOperationException("FLOW_FIXTURE_HOST_FACTS_MISMATCH");
            ValidateInvocationOrigin(request.RunId, request.InstanceId, host);
            return ExactHost(host);
        }
        public FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action checkOriginalOwner)
        {
            RequireThread(); if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            var request = phase.Resource; RequireInvocationOrigin(request);
            checkOriginalOwner(); RequireInvocationOrigin(request); var payload = Payload(request);
            if (string.IsNullOrWhiteSpace(phase.TicketId)) throw new InvalidOperationException("FLOW_FIXTURE_COMMITTED_TICKET_REQUIRED");
            var facts = phase.OwnedFactsJson == "{}" ? NewFacts(request) : Identity(request, phase.OwnedFactsJson);
            void Guard()
            {
                ValidateInvocationOrigin(request.RunId, request.InstanceId, facts);
                checkOriginalOwner();
                ValidateInvocationOrigin(request.RunId, request.InstanceId, facts);
            }
            try
            {
                if (request.Kind == FlowNativeResourceKind.Host) ExecuteHost(phase, payload, facts, Guard);
                else ExecuteSession(phase, payload, facts, Guard);
                // A post-call guard failure does not erase the returned native facts.
                Guard(); return Result(request, facts);
            }
            catch (Exception error)
            {
                Put(facts, "nativeErrorType", error.GetType().FullName); Put(facts, "nativeErrorStack", error.ToString());
                // The original observation is reported once by the executor with its native call context.
                var failure = new InvalidOperationException("Flow fixture native call is unverified: " + phase.Operation + " " + request.ResourceId, error);
                return Result(request, facts, false, "FLOW_FIXTURE_NATIVE_UNVERIFIED", failure);
            }
        }
        private void ExecuteHost(FlowCommittedResourcePhase phase, XElement payload, XElement facts, Action guard)
        {
            var host = Field(payload, "host"); var args = Field(payload, "arguments"); string acquisition = Text(host, "acquisitionPolicy");
            string close = Text(host, "closePolicy"); Type type = ResolveType(Text(host, "typeName"));
            if (phase.Operation != FlowNativeResourceOperation.CloseFrozen) Fields(args);
            if (phase.Operation == FlowNativeResourceOperation.Prepare && string.IsNullOrEmpty(Text(facts, "typeIdentity")))
            {
                var baseline = FindWindowHandles(type.AssemblyQualifiedName); var frozenClose = Strings(payload, "closeFrozenHandles");
                if (acquisition == "ReopenFrozenMatches" && !baseline.OrderBy(v => v, StringComparer.Ordinal).SequenceEqual(frozenClose.OrderBy(v => v, StringComparer.Ordinal)))
                    throw new InvalidOperationException("FLOW_FIXTURE_FROZEN_SET_CHANGED");
                Put(facts, "typeIdentity", type.AssemblyQualifiedName); Put(facts, "acquisitionPolicy", acquisition); Put(facts, "closePolicy", close);
                PutStrings(facts, "baselineHandles", baseline); PutStrings(facts, "closedFrozenHandles", Array.Empty<string>());
                if (acquisition == "BorrowExact")
                {
                    string handle = Text(host, "windowHandle");
                    if (!baseline.Contains(handle, StringComparer.Ordinal) || !Windows.TryGetValue(handle, out var window) || window == null)
                        throw new InvalidOperationException("FLOW_FIXTURE_BORROW_EXACT_MISSING");
                    BindHost(facts, window, false);
                }
                return;
            }
            if (Text(facts, "typeIdentity") != type.AssemblyQualifiedName || Text(facts, "acquisitionPolicy") != acquisition || Text(facts, "closePolicy") != close)
                throw new InvalidOperationException("FLOW_FIXTURE_HOST_BASELINE_REQUIRED");
            if (phase.Operation == FlowNativeResourceOperation.CloseFrozen)
            {
                Fields(args, "windowHandle"); string handle = Text(args, "windowHandle"); var closed = Strings(facts, "closedFrozenHandles");
                if (acquisition != "ReopenFrozenMatches" || !Strings(facts, "baselineHandles").Contains(handle, StringComparer.Ordinal)
                    || closed.Contains(handle, StringComparer.Ordinal) || !Windows.TryGetValue(handle, out var target) || target == null || target.GetType() != type)
                    throw new InvalidOperationException("FLOW_FIXTURE_CLOSE_FROZEN_NOT_AUTHORIZED");
                guard(); target.Close();
                if (target != null) throw new InvalidOperationException("FLOW_FIXTURE_CLOSE_FROZEN_UNCONFIRMED");
                PutStrings(facts, "closedFrozenHandles", closed.Concat(new[] { handle })); return;
            }
            if (phase.Operation == FlowNativeResourceOperation.Create)
            {
                if (acquisition == "BorrowExact" || !string.IsNullOrEmpty(Text(facts, "hostLease")))
                    throw new InvalidOperationException("FLOW_FIXTURE_HOST_CREATE_NOT_AUTHORIZED");
                if (acquisition == "ReopenFrozenMatches" && (FindWindowHandles(type.AssemblyQualifiedName).Length != 0
                    || !Strings(facts, "baselineHandles").OrderBy(v => v).SequenceEqual(Strings(facts, "closedFrozenHandles").OrderBy(v => v))))
                    throw new InvalidOperationException("FLOW_FIXTURE_REOPEN_BASELINE_UNRESOLVED");
                guard(); var window = (EditorWindow)ScriptableObject.CreateInstance(type);
                if (window == null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_CREATE_UNCONFIRMED");
                BindHost(facts, window, true); return;
            }
            if (Flag(facts, "closed") && (phase.Operation == FlowNativeResourceOperation.Observe || phase.Operation == FlowNativeResourceOperation.Verify))
            {
                if (ExactHostReference(facts) != null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_CLOSE_CHANGED");
                return;
            }
            var exact = ExactHost(facts);
            switch (phase.Operation)
            {
                case FlowNativeResourceOperation.Show:
                    bool placeOnOpen = Flag(facts, "owned") && exact.rootVisualElement.panel == null;
                    guard(); exact.Show();
                    if (placeOnOpen && !exact.docked)
                    {
                        guard();
                        exact.position = FlowFixtureWindowPlacement.CenteredRect(Vector2.Max(exact.position.size, exact.minSize));
                    }
                    break;
                case FlowNativeResourceOperation.Focus:
                    // This provider establishes internal host focus only. Input bindings verify
                    // their desktop and receiving-control preconditions before dispatch.
                    if (!ReferenceEquals(EditorWindow.focusedWindow, exact)) { guard(); exact.Focus(); }
                    if (!ReferenceEquals(EditorWindow.focusedWindow, exact)) throw new InvalidOperationException("FLOW_FIXTURE_HOST_FOCUS_UNCONFIRMED");
                    Put(facts, "focusScope", "unity-editor-window-only"); break;
                case FlowNativeResourceOperation.Prepare:
                case FlowNativeResourceOperation.Observe:
                case FlowNativeResourceOperation.Verify:
                    if (exact.rootVisualElement?.panel == null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_PANEL_NOT_READY"); break;
                case FlowNativeResourceOperation.Detach:
                    if (close != "Detach" || acquisition != "BorrowExact") throw new InvalidOperationException("FLOW_FIXTURE_HOST_DETACH_FORBIDDEN");
                    Put(facts, "detached", true); break;
                case FlowNativeResourceOperation.CloseOwned:
                    if (close != "CloseOwned" || acquisition == "BorrowExact" || !Flag(facts, "owned")) throw new InvalidOperationException("FLOW_FIXTURE_HOST_CLOSE_FORBIDDEN");
                    guard(); exact.Close(); if (exact != null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_CLOSE_UNCONFIRMED");
                    Put(facts, "closed", true); break;
                default: throw new InvalidOperationException("FLOW_FIXTURE_HOST_OPERATION_UNSUPPORTED");
            }
        }
        private void BindHost(XElement facts, EditorWindow window, bool owned)
        {
            string lease = Guid.NewGuid().ToString("N"); _hostLeases.Add(lease, window);
            Put(facts, "hostLease", lease); Put(facts, "windowHandle", WindowHandle(window)); Put(facts, "owned", owned); Put(facts, "closed", false);
        }
        protected virtual void ExecuteSession(FlowCommittedResourcePhase phase, XElement payload, XElement facts, Action guard)
        {
            Fields(Field(payload, "arguments")); string lease = Text(facts, "sessionLease");
            if (phase.Operation == FlowNativeResourceOperation.Create)
            {
                if (!string.IsNullOrEmpty(lease)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_CREATE_REPLAY");
                HostFromPayload(phase.Resource, payload); lease = Guid.NewGuid().ToString("N"); _sessionRoots.Add(lease, null);
                Put(facts, "sessionLease", lease); Put(facts, "bound", false); Put(facts, "disposed", false); return;
            }
            if (phase.Operation == FlowNativeResourceOperation.Observe || phase.Operation == FlowNativeResourceOperation.Verify)
            { ObservePlainSession(facts); return; }
            if (!_sessionRoots.ContainsKey(lease)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_LEASE_MISSING");
            if (phase.Operation == FlowNativeResourceOperation.Bind)
            {
                if (_sessionRoots[lease] != null) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_BIND_REPLAY");
                var host = HostFromPayload(phase.Resource, payload);
                if (host.rootVisualElement?.panel == null) throw new InvalidOperationException("FLOW_FIXTURE_HOST_PANEL_NOT_READY");
                guard(); _sessionRoots[lease] = host.rootVisualElement; Put(facts, "bound", true);
            }
            else if (phase.Operation == FlowNativeResourceOperation.Detach)
            { guard(); _sessionRoots[lease] = null; Put(facts, "bound", false); }
            else if (phase.Operation == FlowNativeResourceOperation.Dispose)
            {
                if (_sessionRoots[lease] != null || Flag(facts, "bound")) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_DETACH_REQUIRED");
                guard(); _sessionRoots.Remove(lease); Put(facts, "disposed", true);
            }
            else throw new InvalidOperationException("FLOW_FIXTURE_SESSION_OPERATION_UNSUPPORTED");
        }
        private void ObservePlainSession(XElement facts)
        {
            string lease = Text(facts, "sessionLease");
            if (string.IsNullOrEmpty(lease)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_LEASE_MISSING");
            if (Flag(facts, "disposed"))
            { if (_sessionRoots.ContainsKey(lease)) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_DISPOSE_UNCONFIRMED"); return; }
            if (!_sessionRoots.TryGetValue(lease, out var root) || Flag(facts, "bound") != (root != null)
                || root != null && root.panel == null) throw new InvalidOperationException("FLOW_FIXTURE_SESSION_BINDING_STALE");
        }
    }
}
