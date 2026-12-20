using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
using NUnit.Framework.Internal;
using UnityEditor;
using Unity.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using NativeInput = UnityEngine.InputSystem.InputSystem;

namespace CodingRiver.UPilot.Flow.Providers.InputSystem
{
    /// <summary>Native CLR credentials for one retained resource provider. No runner, timer or service state.</summary>
    public sealed partial class InputSystemNativeFixture
    {
        private static readonly FieldInfo ManagerField = typeof(NativeInput).GetField("s_Manager", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo RuntimeField = ManagerField?.FieldType.GetField("m_Runtime", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly PropertyInfo FixtureRuntime = typeof(InputTestFixture).GetProperty("runtime", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FixtureInitialized = typeof(InputTestFixture).GetField("m_Initialized", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly Dictionary<string, Cell> _cells = new(StringComparer.Ordinal);
        public static string CapabilityError => ManagerField == null || RuntimeField == null || FixtureRuntime == null
            || FixtureInitialized?.FieldType != typeof(bool) ? "FLOW_INPUT_TEST_FIXTURE_1_19_API_UNSUPPORTED"
            : Application.isPlaying && TestContext.CurrentTestExecutionContext?.CurrentTest is not TestMethod
                ? "FLOW_INPUT_PLAYMODE_REAL_NUNIT_CONTEXT_REQUIRED" : "";
        internal sealed class Cell
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly string SessionLease, RunId, ActivationId;
            internal readonly OwnedFixture Fixture;
            internal readonly object BeforeManager;
            internal readonly ITestExecutionContext Context;
            internal readonly TestMethod Method;
            internal readonly TestResult Result;
            internal object OwnedManager, OwnedRuntime;
            internal readonly NativeLeakDetectionMode BeforeLeakMode = NativeLeakDetection.Mode;
            internal PropertyInfo RuntimeUpdatePredicate;
            internal Func<InputUpdateType, bool> OriginalUpdatePredicate, OwnedUpdatePredicate;
            internal bool UpdateAuthorized, UpdateGateConsumed;
            internal bool SetupReturned, TornDown, AutomaticTearDownBlocked;
            internal Keyboard Keyboard;
            internal Mouse Mouse;

            internal long TextRevision;
            internal char LastText;
            internal string PendingOwner;
            internal bool PendingUpdateFailed;
            internal readonly Action<char> TextObserver;
            internal Cell(string sessionLease, string runId, string activationId)
            {
                SessionLease = sessionLease; RunId = runId; ActivationId = activationId; BeforeManager = ManagerField.GetValue(null);
                var context = TestContext.CurrentTestExecutionContext;
                if (context?.CurrentTest is TestMethod method && context.CurrentResult != null)
                { Context = context; Method = method; Result = context.CurrentResult; }
                Fixture = new OwnedFixture(() => { AutomaticTearDownBlocked = true;
                    FlowStepDiagnostics.Capture().Error("[UPilot Flow] InputTestFixture requested teardown outside its original committed resource phase. Native teardown was blocked; the original owner must verify and release the resource."); });
                TextObserver = value => { TextRevision++; LastText = value; };
            }
            internal void RequireContext()
            {
                if (Context != null && (!ReferenceEquals(TestContext.CurrentTestExecutionContext, Context)
                    || !ReferenceEquals(Context.CurrentTest, Method) || !ReferenceEquals(Context.CurrentResult, Result)
                    || Context.ExecutionStatus != TestExecutionStatus.Running))
                    throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_NUNIT_CONTEXT_CHANGED");
                if (Application.isPlaying && Context == null) throw new InvalidOperationException("FLOW_INPUT_PLAYMODE_REAL_NUNIT_CONTEXT_REQUIRED");
            }
        }
        internal sealed class OwnedFixture : InputTestFixture
        {
            private bool _setupAuthorized, _teardownAuthorized;
            private readonly Action _blocked;
            internal OwnedFixture(Action blocked) { _blocked = blocked; }
            public override void Setup()
            {
                if (!_setupAuthorized) throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_SETUP_PHASE_REQUIRED");
                base.Setup();
            }
            public override void TearDown()
            {
                // InputTestFixture 1.19's private ExitingPlayMode callback invokes this virtual method.
                // It cannot dispatch resource release outside the original owner's committed phase.
                if (!_teardownAuthorized) { _blocked(); return; }
                base.TearDown();
            }
            internal void SetupOwned(Action guard)
            { guard(); _setupAuthorized = true; try { Setup(); } finally { _setupAuthorized = false; } }
            internal void TearDownOwned(Action guard)
            { guard(); _teardownAuthorized = true; try { TearDown(); } finally { _teardownAuthorized = false; } }
        }
        private static XElement Field(XElement root, string name) => FlowJsonSchema.Property(root, name);
        private static string Text(XElement root, string name)
        {
            var value = Field(root, name);
            if ((string)value?.Attribute("type") != "string") throw new FormatException("FLOW_INPUT_FACT_STRING_REQUIRED:" + name);
            return value.Value;
        }
        private static bool Flag(XElement root, string name) => Field(root, name)?.Value == "true";
        private static void Put(XElement root, string name, string value) => FlowJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "string"), value));
        private static void Put(XElement root, string name, bool value) => FlowJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "boolean"), value ? "true" : "false"));
        private static void Fields(XElement root, params string[] allowed)
        {
            if ((string)root?.Attribute("type") != "object" || root.Elements().Any(e => !allowed.Contains(FlowJsonSchema.Name(e), StringComparer.Ordinal)))
                throw new FormatException("FLOW_INPUT_RESOURCE_ARGUMENTS_INVALID");
        }
        public static bool IsOperation(FlowNativeResourceOperation operation) => operation == FlowNativeResourceOperation.InputSetUp
            || operation == FlowNativeResourceOperation.InputTearDown || operation == FlowNativeResourceOperation.CreateDevices
            || operation == FlowNativeResourceOperation.DestroyDevices;
        public static void ValidateArguments(FlowNativeResourceOperation operation, XElement arguments)
        {
            if (operation == FlowNativeResourceOperation.CreateDevices || operation == FlowNativeResourceOperation.DestroyDevices)
            {
                Fields(arguments, "device"); string device = Text(arguments, "device");
                if (device != "keyboard" && device != "mouse") throw new FormatException("FLOW_INPUT_EXACT_DEVICE_KIND_REQUIRED");
            }
            else Fields(arguments);
        }
        public static void ValidateDefinition(FlowFixtureGroup group)
        {
            var acquire = group.LifecyclePolicy.Acquire.ToList(); var release = group.LifecyclePolicy.Release.ToList();
            int setup = acquire.FindIndex(p => p.Operation == FlowNativeResourceOperation.InputSetUp);
            int bind = acquire.FindIndex(p => p.Operation == FlowNativeResourceOperation.Bind);
            int detach = release.FindIndex(p => p.Operation == FlowNativeResourceOperation.Detach);
            int teardown = release.FindIndex(p => p.Operation == FlowNativeResourceOperation.InputTearDown);
            int dispose = release.FindIndex(p => p.Operation == FlowNativeResourceOperation.Dispose);
            var creates = acquire.Select((p, i) => (Template: p, Index: i)).Where(p => p.Template.Operation == FlowNativeResourceOperation.CreateDevices).ToArray();
            var destroys = release.Select((p, i) => (Template: p, Index: i)).Where(p => p.Template.Operation == FlowNativeResourceOperation.DestroyDevices).ToArray();
            string Device(FlowFixtureOperationTemplate template) => Text(FlowJsonCodec.ParseObject(template.ArgumentsJson), "device");
            if (setup < 1 || setup >= bind || teardown <= detach || teardown >= dispose
                || acquire.Count(p => p.Operation == FlowNativeResourceOperation.InputSetUp) != 1
                || release.Count(p => p.Operation == FlowNativeResourceOperation.InputTearDown) != 1
                || creates.Length != 2 || destroys.Length != 2
                || creates.Any(p => p.Index <= setup || p.Index >= bind || p.Template.Resource != FlowNativeResourceKind.UiSession)
                || destroys.Any(p => p.Index <= detach || p.Index >= teardown || p.Template.Resource != FlowNativeResourceKind.UiSession)
                || Device(creates[0].Template) != "keyboard" || Device(creates[1].Template) != "mouse"
                || Device(destroys[0].Template) != "mouse" || Device(destroys[1].Template) != "keyboard"
                || acquire.Any(p => p.Operation == FlowNativeResourceOperation.EventSetUp)
                    && acquire.FindIndex(p => p.Operation == FlowNativeResourceOperation.EventSetUp) <= creates[1].Index
                || release.Any(p => p.Operation == FlowNativeResourceOperation.EventTearDown)
                    && release.FindIndex(p => p.Operation == FlowNativeResourceOperation.EventTearDown) >= destroys[0].Index)
                throw new InvalidOperationException("FLOW_INPUT_EXPLICIT_DEVICE_LIFECYCLE_REQUIRED");
        }
        private Cell CellFor(XElement facts)
        {
            string session = Text(facts, "sessionLease");
            if (!_cells.TryGetValue(session, out var cell) || Text(facts, "inputFixtureLease") != cell.Id
                || Text(facts, "runId") != cell.RunId || Text(facts, "activationId") != cell.ActivationId)
                throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_FIXTURE_LEASE_MISSING");
            return cell;
        }
        private static void RequireOwner(Cell cell, bool allowBlocked = false)
        {
            cell.RequireContext();
            if (!cell.SetupReturned || cell.TornDown || !(bool)FixtureInitialized.GetValue(cell.Fixture)
                || !ReferenceEquals(ManagerField.GetValue(null), cell.OwnedManager)
                || !ReferenceEquals(RuntimeField.GetValue(cell.OwnedManager), cell.OwnedRuntime)
                || !ReferenceEquals(FixtureRuntime.GetValue(cell.Fixture), cell.OwnedRuntime)
                || cell.RuntimeUpdatePredicate == null || !ReferenceEquals(cell.RuntimeUpdatePredicate.GetValue(cell.OwnedRuntime), cell.OwnedUpdatePredicate)
                || !allowBlocked && cell.AutomaticTearDownBlocked)
                throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_MANAGER_RUNTIME_CHANGED_OR_UNVERIFIED");
        }
        private static void RequireDevices(Cell cell)
        {
            RequireOwner(cell);
            if (cell.Keyboard == null || cell.Mouse == null || !cell.Keyboard.added || !cell.Mouse.added
                || !ReferenceEquals(NativeInput.GetDeviceById(cell.Keyboard.deviceId), cell.Keyboard)
                || !ReferenceEquals(NativeInput.GetDeviceById(cell.Mouse.deviceId), cell.Mouse))
                throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_DEVICES_CHANGED");
        }
        public void Execute(FlowCommittedResourcePhase phase, XElement arguments, XElement facts, Action guard)
        {
            ValidateArguments(phase.Operation, arguments); guard();
            string session = Text(facts, "sessionLease");
            if (phase.Operation == FlowNativeResourceOperation.InputSetUp)
            {
                if (_cells.ContainsKey(session) || Field(facts, "inputFixtureLease") != null) throw new InvalidOperationException("FLOW_INPUT_SETUP_REPLAY_FORBIDDEN");
                if (!string.IsNullOrEmpty(CapabilityError)) throw new NotSupportedException(CapabilityError);
                var created = new Cell(session, Text(facts, "runId"), Text(facts, "activationId"));
                _cells.Add(session, created); Put(facts, "inputFixtureLease", created.Id); Put(facts, "inputSetUpDispatched", true);
                created.RequireContext(); guard(); created.Fixture.SetupOwned(guard); created.SetupReturned = true;
                created.OwnedManager = ManagerField.GetValue(null); created.OwnedRuntime = FixtureRuntime.GetValue(created.Fixture);
                created.RuntimeUpdatePredicate = created.OwnedRuntime.GetType().GetProperty("onShouldRunUpdate", BindingFlags.Instance | BindingFlags.Public);
                if (created.RuntimeUpdatePredicate?.PropertyType != typeof(Func<InputUpdateType, bool>)
                    || created.RuntimeUpdatePredicate.GetValue(created.OwnedRuntime) is not Func<InputUpdateType, bool> predicate)
                    throw new NotSupportedException("FLOW_INPUT_RUNTIME_UPDATE_PREDICATE_UNSUPPORTED");
                created.OriginalUpdatePredicate = predicate;
                created.OwnedUpdatePredicate = type => {
                    if (!created.UpdateAuthorized || created.UpdateGateConsumed || !predicate(type)) return false;
                    created.UpdateGateConsumed = true; return true;
                };
                guard(); created.RuntimeUpdatePredicate.SetValue(created.OwnedRuntime, created.OwnedUpdatePredicate);
                RequireOwner(created); guard();
                if (ReferenceEquals(created.BeforeManager, created.OwnedManager) || NativeInput.devices.Count != 0)
                    throw new InvalidOperationException("FLOW_INPUT_SETUP_NATIVE_READBACK_UNCONFIRMED");
                Put(facts, "inputSetUp", true); Put(facts, "inputTornDown", false); return;
            }
            var cell = CellFor(facts); RequireOwner(cell, allowBlocked: true);
            if (phase.Operation == FlowNativeResourceOperation.CreateDevices)
            {
                string device = Text(arguments, "device");
                if (device == "keyboard")
                {
                    if (cell.Keyboard != null || Flag(facts, "inputKeyboardCreateDispatched")) throw new InvalidOperationException("FLOW_INPUT_KEYBOARD_CREATE_REPLAY");
                    guard(); Put(facts, "inputKeyboardCreateDispatched", true); cell.Keyboard = NativeInput.AddDevice<Keyboard>();
                    guard(); if (cell.Keyboard == null || !cell.Keyboard.added) throw new InvalidOperationException("FLOW_INPUT_KEYBOARD_CREATE_UNCONFIRMED");
                    cell.Keyboard.onTextInput += cell.TextObserver;
                    Put(facts, "inputKeyboardDeviceId", cell.Keyboard.deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    if (cell.Mouse != null || Flag(facts, "inputMouseCreateDispatched")) throw new InvalidOperationException("FLOW_INPUT_MOUSE_CREATE_REPLAY");
                    guard(); Put(facts, "inputMouseCreateDispatched", true); cell.Mouse = NativeInput.AddDevice<Mouse>();
                    guard(); if (cell.Mouse == null || !cell.Mouse.added) throw new InvalidOperationException("FLOW_INPUT_MOUSE_CREATE_UNCONFIRMED");
                    Put(facts, "inputMouseDeviceId", cell.Mouse.deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                guard(); return;
            }
            if (phase.Operation == FlowNativeResourceOperation.DestroyDevices)
            {
                string device = Text(arguments, "device");
                if (device == "keyboard")
                {
                    var keyboard = cell.Keyboard;
                    if (keyboard == null || Flag(facts, "inputKeyboardDestroyDispatched")) throw new InvalidOperationException("FLOW_INPUT_KEYBOARD_DESTROY_REPLAY_OR_MISSING");
                    int deviceId = keyboard.deviceId;
                    guard(); Put(facts, "inputKeyboardDestroyDispatched", true); keyboard.onTextInput -= cell.TextObserver; NativeInput.RemoveDevice(keyboard);
                    guard(); if (keyboard.added || ReferenceEquals(NativeInput.GetDeviceById(deviceId), keyboard)) throw new InvalidOperationException("FLOW_INPUT_KEYBOARD_REMOVE_UNCONFIRMED");
                    cell.Keyboard = null; Put(facts, "inputKeyboardDestroyed", true);
                }
                else
                {
                    var mouse = cell.Mouse;
                    if (mouse == null || Flag(facts, "inputMouseDestroyDispatched")) throw new InvalidOperationException("FLOW_INPUT_MOUSE_DESTROY_REPLAY_OR_MISSING");
                    int deviceId = mouse.deviceId;
                    guard(); Put(facts, "inputMouseDestroyDispatched", true); NativeInput.RemoveDevice(mouse);
                    guard(); if (mouse.added || ReferenceEquals(NativeInput.GetDeviceById(deviceId), mouse)) throw new InvalidOperationException("FLOW_INPUT_MOUSE_REMOVE_UNCONFIRMED");
                    cell.Mouse = null; Put(facts, "inputMouseDestroyed", true);
                }
                return;
            }
            if (phase.Operation == FlowNativeResourceOperation.InputTearDown)
            {
                if (cell.Keyboard != null || cell.Mouse != null || Flag(facts, "inputTearDownDispatched")) throw new InvalidOperationException("FLOW_INPUT_EXPLICIT_DEVICE_RELEASE_REQUIRED");
                guard(); Put(facts, "inputTearDownDispatched", true); cell.Fixture.TearDownOwned(guard);
                cell.TornDown = true; guard();
                NativeLeakDetection.Mode = cell.BeforeLeakMode; guard();
                if ((bool)FixtureInitialized.GetValue(cell.Fixture) || !ReferenceEquals(ManagerField.GetValue(null), cell.BeforeManager) || NativeLeakDetection.Mode != cell.BeforeLeakMode)
                    throw new InvalidOperationException("FLOW_INPUT_RESTORE_NATIVE_READBACK_UNCONFIRMED");
                Put(facts, "inputTornDown", true); Put(facts, "inputAutomaticTearDownBlocked", cell.AutomaticTearDownBlocked); return;
            }
            throw new InvalidOperationException("FLOW_INPUT_NATIVE_OPERATION_UNSUPPORTED");
        }
        public void Observe(XElement facts)
        {
            if (Field(facts, "inputFixtureLease") == null) return;
            if (Flag(facts, "inputDisposed"))
            { if (_cells.ContainsKey(Text(facts, "sessionLease"))) throw new InvalidOperationException("FLOW_INPUT_DISPOSE_UNCONFIRMED"); return; }
            var cell = CellFor(facts);
            if (Flag(facts, "inputTornDown"))
            {
                if (!cell.TornDown || (bool)FixtureInitialized.GetValue(cell.Fixture) || !ReferenceEquals(ManagerField.GetValue(null), cell.BeforeManager) || NativeLeakDetection.Mode != cell.BeforeLeakMode)
                    throw new InvalidOperationException("FLOW_INPUT_RESTORED_MANAGER_CHANGED");
                return;
            }
            // Read-only ownership observation remains available after an unsolicited SDK teardown request.
            // RequireReady still rejects business input; original committed release remains possible.
            RequireOwner(cell, allowBlocked: true);
            if (cell.Keyboard != null && (!cell.Keyboard.added || !ReferenceEquals(NativeInput.GetDeviceById(cell.Keyboard.deviceId), cell.Keyboard))
                || cell.Mouse != null && (!cell.Mouse.added || !ReferenceEquals(NativeInput.GetDeviceById(cell.Mouse.deviceId), cell.Mouse)))
                throw new InvalidOperationException("FLOW_INPUT_NATIVE_DEVICE_CHANGED");
        }
        public void RequireReleaseBeforeDispose(XElement facts)
        { Observe(facts); if (!Flag(facts, "inputTornDown")) throw new InvalidOperationException("FLOW_INPUT_TEARDOWN_BEFORE_DISPOSE_REQUIRED"); }
        public void CompleteDispose(XElement facts)
        { var cell = CellFor(facts); if (!cell.TornDown) throw new InvalidOperationException("FLOW_INPUT_DISPOSE_BEFORE_TEARDOWN"); _cells.Remove(cell.SessionLease); Put(facts, "inputDisposed", true); }
    }
}
