using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEditor;
using UnityEditor.UIElements.TestFramework;
using UnityEngine.UIElements;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    public partial class OfficialUiToolkitFixtureResources
    {
        private static readonly FieldInfo BridgeSimulator = typeof(CommonUITestFixture).GetField("m_PanelSimulator", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SimulatorFixture = typeof(PanelSimulator).GetField("m_UITestFixture", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly PropertyInfo ComponentFixture = typeof(UITestComponent).GetProperty("fixture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo DisplayedMenu = typeof(MenuSimulator).GetProperty("displayedMenu", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo MenuInitializeMethod = MenuMethod("DoInitialize", typeof(AbstractUITestFixture));
        private static readonly MethodInfo MenuBeforeMethod = MenuMethod("DoBeforeTest");
        private static readonly MethodInfo MenuAfterMethod = MenuMethod("DoAfterTest");
        private static readonly MethodInfo MenuShutdownMethod = MenuMethod("DoShutdown");
        private static readonly MethodInfo ContextManagerGetter = typeof(ContextMenuSimulator).GetMethod("GetContextualMenuManager", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo PopupFunctorGetter = typeof(PopupMenuSimulator).GetMethod("GetCreateMenuFunctor", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo ContextOriginal = typeof(ContextMenuSimulator).GetField("m_OriginalManager", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ContextInstalled = typeof(ContextMenuSimulator).GetField("m_MenuManager", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo PopupOriginal = typeof(PopupMenuSimulator).GetField("m_OriginalCreateMenuFunctor", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly Dictionary<string, MenuCell> _menus = new(StringComparer.Ordinal);
        // The SDK's only public Common fixture subclass constructor creates one EMPTY simulator.
        // It is never bound, updated or executed. No Fixture* lifecycle method is invoked.
        private sealed class MenuBridge : EditorWindowUITestFixture<EditorWindow> { }
        private sealed class MenuComponentCell
        {
            internal readonly MenuSimulator Component;
            internal bool InitializeDispatched, Initialized, SetUpDispatched, SetUp, TearDownDispatched, TornDown, ShutdownDispatched, Shutdown;
            internal object BeforePanelReference, OwnedPanelReference;
            internal VisualElement Source;
            internal DropdownMenu PopupStatusPreparedFor;
            internal MenuComponentCell(MenuSimulator component) { Component = component; }
        }
        private sealed class MenuCell
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly string Session;
            internal readonly EditorWindowPanelSimulator Simulator;
            internal readonly VisualElement Root;
            internal readonly IPanel Panel;
            internal readonly MenuBridge Bridge;
            internal readonly PanelSimulator EmptySimulator;
            internal readonly Dictionary<string, MenuComponentCell> Components;
            internal bool AssociationDispatched, Associated, DisposeDispatched;
            internal MenuCell(string session, EditorWindowPanelSimulator simulator)
            {
                Session = session; Simulator = simulator; Root = simulator.rootVisualElement; Panel = simulator.panel;
                Bridge = new MenuBridge(); EmptySimulator = Bridge.simulate;
                Components = new Dictionary<string, MenuComponentCell>(StringComparer.Ordinal) {
                    ["context"] = new((ContextMenuSimulator)Activator.CreateInstance(typeof(ContextMenuSimulator), true)),
                    ["popup"] = new((PopupMenuSimulator)Activator.CreateInstance(typeof(PopupMenuSimulator), true))
                };
            }
        }
        private static MethodInfo MenuMethod(string name, params Type[] args) => typeof(UITestComponent).GetMethod(name,
            BindingFlags.Instance | BindingFlags.NonPublic, null, args, null);
        private static object InvokeMenu(MethodInfo method, object target, params object[] arguments)
        {
            try { return method.Invoke(target, arguments); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }
        private static void RequireMenuApi()
        {
            if (BridgeSimulator?.FieldType != typeof(PanelSimulator) || SimulatorFixture?.FieldType != typeof(CommonUITestFixture)
                || ComponentFixture == null || DisplayedMenu?.PropertyType != typeof(DropdownMenu)
                || MenuInitializeMethod == null || MenuBeforeMethod == null || MenuAfterMethod == null || MenuShutdownMethod == null
                || ContextManagerGetter == null || PopupFunctorGetter == null || ContextOriginal == null || ContextInstalled == null || PopupOriginal == null)
                throw new NotSupportedException("FLOW_UI_MENU_SDK_6_4_API_UNSUPPORTED");
        }
        private static bool IsMenuOperation(FlowNativeResourceOperation operation) =>
            operation == FlowNativeResourceOperation.MenuFixtureCreate || operation == FlowNativeResourceOperation.MenuInitialize
            || operation == FlowNativeResourceOperation.MenuSetUp || operation == FlowNativeResourceOperation.MenuTearDown
            || operation == FlowNativeResourceOperation.MenuShutdown || operation == FlowNativeResourceOperation.MenuFixtureDispose;
        private static void ValidateMenuArguments(FlowNativeResourceOperation operation, XElement args)
        {
            if (operation == FlowNativeResourceOperation.MenuFixtureCreate || operation == FlowNativeResourceOperation.MenuFixtureDispose) { Fields(args); return; }
            Fields(args, "kind"); string kind = Text(args, "kind");
            if (kind != "context" && kind != "popup") throw new FormatException("FLOW_UI_MENU_EXPLICIT_KIND_REQUIRED");
        }
        private static void ValidateMenuDefinition(FlowFixtureGroup group)
        {
            var acquire = group.LifecyclePolicy.Acquire.ToList(); var release = group.LifecyclePolicy.Release.ToList();
            var selected = acquire.Concat(release).Where(item => IsMenuOperation(item.Operation)).ToArray();
            if (selected.Length == 0) return;
            RequireMenuApi();
            string Kind(FlowFixtureOperationTemplate item) => Text(Object(item.ArgumentsJson), "kind");
            bool Matches(FlowFixtureOperationTemplate item, FlowNativeResourceOperation operation, string kind = "") =>
                item.Resource == FlowNativeResourceKind.UiSession && item.Operation == operation && (kind == "" || Kind(item) == kind);
            var expectedAcquire = new[] { (FlowNativeResourceOperation.MenuFixtureCreate, ""), (FlowNativeResourceOperation.MenuInitialize, "context"),
                (FlowNativeResourceOperation.MenuInitialize, "popup"), (FlowNativeResourceOperation.MenuSetUp, "context"), (FlowNativeResourceOperation.MenuSetUp, "popup") };
            var expectedRelease = new[] { (FlowNativeResourceOperation.MenuTearDown, "popup"), (FlowNativeResourceOperation.MenuTearDown, "context"),
                (FlowNativeResourceOperation.MenuShutdown, "popup"), (FlowNativeResourceOperation.MenuShutdown, "context"), (FlowNativeResourceOperation.MenuFixtureDispose, "") };
            var mineAcquire = acquire.Where(item => IsMenuOperation(item.Operation)).ToArray();
            var mineRelease = release.Where(item => IsMenuOperation(item.Operation)).ToArray();
            int bind = acquire.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.Bind);
            int detach = release.FindIndex(item => item.Resource == FlowNativeResourceKind.UiSession && item.Operation == FlowNativeResourceOperation.Detach);
            if (mineAcquire.Length != expectedAcquire.Length || mineRelease.Length != expectedRelease.Length
                || mineAcquire.Where((item, i) => !Matches(item, expectedAcquire[i].Item1, expectedAcquire[i].Item2)).Any()
                || mineRelease.Where((item, i) => !Matches(item, expectedRelease[i].Item1, expectedRelease[i].Item2)).Any()
                || acquire.IndexOf(mineAcquire[0]) <= bind || release.IndexOf(mineRelease.Last()) >= detach)
                throw new InvalidOperationException("FLOW_UI_MENU_EXPLICIT_COMPONENT_LIFECYCLE_REQUIRED");
        }
        private static object PanelMenuReference(MenuCell cell, string kind) => InvokeMenu(kind == "context" ? ContextManagerGetter : PopupFunctorGetter, null, cell.Panel);
        private static DropdownMenu MenuContent(MenuComponentCell item) => (DropdownMenu)DisplayedMenu.GetValue(item.Component);
        private void RequireMenuCell(MenuCell cell)
        {
            if (!_simulators.TryGetValue(cell.Session, out var current) || !ReferenceEquals(current, cell.Simulator)
                || !ReferenceEquals(current.rootVisualElement, cell.Root) || !ReferenceEquals(current.panel, cell.Panel)
                || !ReferenceEquals(cell.Root.panel, cell.Panel) || !cell.Associated
                || !ReferenceEquals(BridgeSimulator.GetValue(cell.Bridge), cell.Simulator) || SimulatorFixture.GetValue(cell.Simulator) != null
                || cell.EmptySimulator.rootVisualElement != null || cell.EmptySimulator.panel != null)
                throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_SIMULATOR_ASSOCIATION_CHANGED");
        }
        private MenuCell ExactMenuCell(XElement facts)
        {
            if (!_menus.TryGetValue(Text(facts, "sessionLease"), out var cell) || Text(facts, "menuFixtureLease") != cell.Id)
                throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_FIXTURE_LEASE_MISSING");
            RequireMenuCell(cell); return cell;
        }
        private static void RequireComponent(MenuCell cell, string kind, bool ready)
        {
            var item = cell.Components[kind];
            if (item.InitializeDispatched && !item.Initialized || item.SetUpDispatched && !item.SetUp
                || item.TearDownDispatched && !item.TornDown || item.ShutdownDispatched && !item.Shutdown
                || item.Initialized && !ReferenceEquals(ComponentFixture.GetValue(item.Component), cell.Bridge))
                throw new InvalidOperationException("FLOW_UI_MENU_COMPONENT_PHASE_UNVERIFIED");
            if (item.SetUp && !ReferenceEquals(PanelMenuReference(cell, kind), item.TornDown ? item.BeforePanelReference : item.OwnedPanelReference))
                throw new InvalidOperationException("FLOW_UI_MENU_PANEL_REFERENCE_CHANGED");
            if (ready && (!item.Initialized || !item.SetUp || item.TornDown || item.Shutdown))
                throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_SETUP_REQUIRED");
        }
        private void ExecuteMenuSession(FlowCommittedResourcePhase phase, XElement payload, XElement facts, Action guard)
        {
            RequireMenuApi(); RequireContext(facts); ValidateMenuArguments(phase.Operation, Field(payload, "arguments"));
            string session = Text(facts, "sessionLease");
            if (phase.Operation == FlowNativeResourceOperation.MenuFixtureCreate)
            {
                if (_menus.ContainsKey(session) || Field(facts, "menuFixtureLease") != null
                    || !Flag(facts, "bound") || !Flag(facts, "eventSetUp") || Flag(facts, "eventTornDown")
                    || !_simulators.TryGetValue(session, out var simulator) || SimulatorFixture.GetValue(simulator) != null)
                    throw new InvalidOperationException("FLOW_UI_MENU_CREATE_REPLAY_OR_ORIGINAL_SIMULATOR_UNAVAILABLE");
                guard(); Put(facts, "menuCreateDispatched", true); var created = new MenuCell(session, simulator);
                _menus.Add(session, created); Put(facts, "menuFixtureLease", created.Id);
                if (created.EmptySimulator == null || created.EmptySimulator.rootVisualElement != null || created.EmptySimulator.panel != null)
                    throw new InvalidOperationException("FLOW_UI_MENU_EMPTY_BRIDGE_SIMULATOR_REQUIRED");
                guard(); created.AssociationDispatched = true;
                // A panel association only: preserve the original simulator's null fixture backpointer.
                // Public simulate setter would change its execution behavior; it is deliberately not called.
                BridgeSimulator.SetValue(created.Bridge, simulator); created.Associated = true;
                guard(); RequireMenuCell(created); Put(facts, "menuDisposed", false); return;
            }
            var cell = ExactMenuCell(facts);
            if (phase.Operation == FlowNativeResourceOperation.MenuFixtureDispose)
            {
                foreach (var kind in new[] { "context", "popup" })
                { RequireComponent(cell, kind, false); if (!cell.Components[kind].Shutdown) throw new InvalidOperationException("FLOW_UI_MENU_COMPONENT_SHUTDOWN_REQUIRED"); }
                if (cell.DisposeDispatched) throw new InvalidOperationException("FLOW_UI_MENU_DISPOSE_REPLAY");
                guard(); cell.DisposeDispatched = true; Put(facts, "menuDisposeDispatched", true);
                BridgeSimulator.SetValue(cell.Bridge, cell.EmptySimulator);
                guard();
                if (!ReferenceEquals(cell.Bridge.simulate, cell.EmptySimulator) || SimulatorFixture.GetValue(cell.Simulator) != null)
                    throw new InvalidOperationException("FLOW_UI_MENU_ASSOCIATION_RELEASE_UNCONFIRMED");
                _menus.Remove(session); Put(facts, "menuDisposed", true); return;
            }
            string selected = Text(Field(payload, "arguments"), "kind"); var item = cell.Components[selected];
            RequireComponent(cell, selected, false);
            switch (phase.Operation)
            {
                case FlowNativeResourceOperation.MenuInitialize:
                    if (item.InitializeDispatched) throw new InvalidOperationException("FLOW_UI_MENU_INITIALIZE_REPLAY");
                    guard(); item.InitializeDispatched = true; Put(facts, "menu_" + selected + "_initializeDispatched", true);
                    InvokeMenu(MenuInitializeMethod, item.Component, cell.Bridge); guard();
                    if (!ReferenceEquals(ComponentFixture.GetValue(item.Component), cell.Bridge)) throw new InvalidOperationException("FLOW_UI_MENU_INITIALIZE_UNCONFIRMED");
                    item.Initialized = true; break;
                case FlowNativeResourceOperation.MenuSetUp:
                    if (!item.Initialized || item.SetUpDispatched || MenuContent(item) != null) throw new InvalidOperationException("FLOW_UI_MENU_SETUP_REPLAY_OR_INVALID_BASELINE");
                    item.BeforePanelReference = PanelMenuReference(cell, selected);
                    guard(); item.SetUpDispatched = true; Put(facts, "menu_" + selected + "_setUpDispatched", true);
                    InvokeMenu(MenuBeforeMethod, item.Component); item.OwnedPanelReference = PanelMenuReference(cell, selected); guard();
                    if (item.OwnedPanelReference == null || ReferenceEquals(item.OwnedPanelReference, item.BeforePanelReference)
                        || !ReferenceEquals(selected == "context" ? ContextOriginal.GetValue(item.Component) : PopupOriginal.GetValue(item.Component), item.BeforePanelReference)
                        || selected == "context" && !ReferenceEquals(ContextInstalled.GetValue(item.Component), item.OwnedPanelReference))
                        throw new InvalidOperationException("FLOW_UI_MENU_SETUP_PANEL_READBACK_UNCONFIRMED");
                    item.SetUp = true; break;
                case FlowNativeResourceOperation.MenuTearDown:
                    if (!item.SetUp || item.TearDownDispatched) throw new InvalidOperationException("FLOW_UI_MENU_TEARDOWN_REPLAY_OR_SETUP_MISSING");
                    RequireComponent(cell, selected, true); guard(); item.TearDownDispatched = true; Put(facts, "menu_" + selected + "_tearDownDispatched", true);
                    InvokeMenu(MenuAfterMethod, item.Component); item.Source = null; item.PopupStatusPreparedFor = null; guard();
                    if (!ReferenceEquals(PanelMenuReference(cell, selected), item.BeforePanelReference) || MenuContent(item) != null)
                        throw new InvalidOperationException("FLOW_UI_MENU_RESTORE_PANEL_READBACK_UNCONFIRMED");
                    item.TornDown = true; break;
                case FlowNativeResourceOperation.MenuShutdown:
                    if (!item.TornDown || item.ShutdownDispatched) throw new InvalidOperationException("FLOW_UI_MENU_SHUTDOWN_REPLAY_OR_TEARDOWN_MISSING");
                    guard(); item.ShutdownDispatched = true; Put(facts, "menu_" + selected + "_shutdownDispatched", true);
                    InvokeMenu(MenuShutdownMethod, item.Component); guard();
                    if (MenuContent(item) != null || !ReferenceEquals(PanelMenuReference(cell, selected), item.BeforePanelReference))
                        throw new InvalidOperationException("FLOW_UI_MENU_SHUTDOWN_READBACK_UNCONFIRMED");
                    item.Shutdown = true; break;
                default: throw new InvalidOperationException("FLOW_UI_MENU_RESOURCE_OPERATION_UNSUPPORTED");
            }
            RequireMenuCell(cell); RequireComponent(cell, selected, false); Put(facts, "menu_" + selected + "_" + phase.Operation + "Returned", true);
        }
        private void ObserveMenus(XElement facts)
        {
            if (Field(facts, "menuFixtureLease") == null) return;
            if (Flag(facts, "menuDisposed"))
            { if (_menus.ContainsKey(Text(facts, "sessionLease"))) throw new InvalidOperationException("FLOW_UI_MENU_DISPOSE_UNCONFIRMED"); return; }
            var cell = ExactMenuCell(facts);
            foreach (var kind in new[] { "context", "popup" }) RequireComponent(cell, kind, false);
        }
        private void RequireMenusReleasedBeforeDetach(XElement facts)
        {
            if (Field(facts, "menuFixtureLease") == null) return;
            ObserveMenus(facts); if (!Flag(facts, "menuDisposed")) throw new InvalidOperationException("FLOW_UI_MENU_RELEASE_BEFORE_DETACH_REQUIRED");
        }
    }
}
