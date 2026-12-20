using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    public partial class OfficialUiToolkitFixtureResources
    {
        private IFlowNativeActionBinding<VisualElement> BindReadyMenuAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action originalOwner)
        {
            originalOwner(); var request = FlowMenuActionRequest.Parse(action, argumentsJson);
            var root = ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson); var facts = Object(uiFactsJson); var cell = ExactMenuCell(facts);
            foreach (var kind in new[] { "context", "popup" }) RequireComponent(cell, kind, true);
            void Credentials()
            {
                originalOwner();
                if (!ReferenceEquals(root, ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson)) || !ReferenceEquals(ExactMenuCell(facts), cell))
                    throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_BINDING_CHANGED");
                foreach (var kind in new[] { "context", "popup" }) RequireComponent(cell, kind, true);
            }
            var events = new OfficialEvents(cell.Simulator, root, Credentials, action);
            return new MenuActionBinding(root, cell, request, events, Credentials);
        }
        private sealed class MenuActionBinding : IFlowNativeActionBinding<VisualElement>
        {
            private sealed class Call
            {
                internal readonly string Kind; internal readonly bool Effect; internal readonly Func<Action, bool> Run;
                internal Call(string kind, bool effect, Func<Action, bool> run) { Kind = kind; Effect = effect; Run = run; }
            }
            private readonly MenuCell _cell;
            private readonly FlowMenuActionRequest _request;
            private readonly Action _credentials;
            private readonly FlowUiRootBinding _root;
            private readonly VisualElement _target, _trigger;
            private readonly string _kind;
            private readonly List<Call> _calls = new();
            private readonly HashSet<string> _tickets = new(StringComparer.Ordinal);
            private MenuComponentCell _selected;
            private DropdownMenu _menu;
            private DropdownMenuItem[] _items;
            private string[] _names;
            private DropdownMenuAction.Status[] _statuses;
            private DropdownMenuAction _action;
            private int _selectedIndex = -1, _next, _pointerReceipts;
            private bool _faulted, _callbackReturned, _discarded;
            public VisualElement Root { get; }
            public string DriverName => FlowOfficialUiToolkit.EditorDriver;
            public string NextKind => _next < _calls.Count ? _calls[_next].Kind : "observe";
            public bool ReadyForNext => true;
            public bool Dispatched { get; private set; }
            public bool ReadbackVerified { get; private set; }
            public bool MutationUnverified => Dispatched && !ReadbackVerified;
            public int CompletedCalls => _next;
            [Serializable] private sealed class Receipt
            {
                public string contract = "upilot.flow.official-sdk-menu/1", driver = FlowOfficialUiToolkit.EditorDriver, action, menuKind, item, readbackScope;
                public int callsCompleted, pointerReceipts;
                public bool effectDispatched, readbackVerified, mutationUnverified, callbackReturned, menuDiscarded;
            }
            public string ReceiptJson => JsonUtility.ToJson(new Receipt { action = _request.Action, menuKind = _kind, item = _request.Item,
                callsCompleted = CompletedCalls, pointerReceipts = _pointerReceipts, effectDispatched = Dispatched,
                readbackVerified = ReadbackVerified, mutationUnverified = MutationUnverified, callbackReturned = _callbackReturned,
                menuDiscarded = _discarded, readbackScope = _request.Selects ? "exact-menu-action-callback-returned-and-owned-menu-discarded"
                    : _request.OpenOnly ? "exact-owned-menu-displayed" : "exact-displayed-menu-item-status-flags" });
            internal MenuActionBinding(VisualElement root, MenuCell cell, FlowMenuActionRequest request, OfficialEvents events, Action credentials)
            {
                Root = root; _root = new FlowUiRootBinding(root); _cell = cell; _request = request; _credentials = credentials;
                if (request.Selector != null) _target = FlowUiSelector.Unique(request.Selector.Find(_root));
                _kind = request.Kind;
                if (request.Opens)
                {
                    RequireTarget();
                    // ToolbarMenu left-click bypasses both SDK menu hooks and enters GenericOSMenu.
                    // Reject it before any discard, focus or pointer effect; never attempt modal recovery.
                    if (_kind != "context")
                        for (var node = _target; node != null; node = node.parent)
                            if (node is IToolbarMenuElement)
                                throw new NotSupportedException("FLOW_UI_TOOLBAR_NATIVE_OS_MENU_UNSUPPORTED");
                    if (_kind == "auto")
                    {
                        // A deterministic builtin address, never popup-then-context probing.
                        if (_target.GetType() == typeof(DropdownField)
                            || _target.GetType() == typeof(EnumField) || _target.GetType() == typeof(EnumFlagsField)
                            || _target.GetType() == typeof(MaskField) || _target.GetType() == typeof(LayerMaskField)
                            || _target.GetType() == typeof(TagField) || _target.GetType() == typeof(LayerField)) _kind = "popup";
                        else throw new NotSupportedException("FLOW_UI_MENU_CUSTOM_OPENER_REQUIRES_EXPLICIT_KIND");
                    }
                    var inputs = _kind == "popup" ? _target.Query<VisualElement>(className: "unity-base-popup-field__input").ToList() : new List<VisualElement>();
                    if (inputs.Count > 1) throw new InvalidOperationException("FLOW_UI_MENU_POPUP_TRIGGER_AMBIGUOUS");
                    _trigger = inputs.Count == 1 ? inputs[0] : _target;
                    foreach (var kind in new[] { "context", "popup" })
                    {
                        string exactKind = kind;
                        Add("discard-before-open-" + kind, true, guard => {
                            guard(); var component = _cell.Components[exactKind]; component.Component.DiscardMenu(); component.Source = null; component.PopupStatusPreparedFor = null;
                            guard(); if (MenuContent(component) != null) throw new InvalidOperationException("FLOW_UI_MENU_DISCARD_UNCONFIRMED"); return true;
                        });
                    }
                    int button = _kind == "context" ? 1 : 0;
                    // Popup fields retarget their internal input event to the owning field.
                    // Pick at the input position, but verify the frozen public control subtree.
                    Add("pointer-down", true, guard => { RequireTarget(); guard();
                        events.SendPointer("down", _target, _trigger.worldBound.center, button, 1 << button, request.Modifiers, guard, () => _pointerReceipts++); return true; });
                    Add("pointer-up", true, guard => { RequireTarget(); guard();
                        events.SendPointer("up", _target, _trigger.worldBound.center, button, 0, request.Modifiers, guard, () => _pointerReceipts++); return true; });
                    Add("menu-open-readback", false, guard => {
                        guard(); RequireTarget(); var item = _cell.Components[_kind];
                        if (MenuContent(item) == null) return false;
                        if (_kind == "popup" && item.Component is PopupMenuSimulator popup
                            && (popup.targetElement == null || !FlowUiRootBinding.Contains(_target, popup.targetElement)))
                            throw new InvalidOperationException("FLOW_UI_MENU_POPUP_SOURCE_MISMATCH");
                        item.Source = _target; FreezeMenu(item); return true;
                    });
                    if (_kind == "popup")
                        Add("popup-status-initialize", true, guard => {
                            guard(); RequireFrozenMenu();
                            if (_selected.PopupStatusPreparedFor != null)
                                throw new InvalidOperationException("FLOW_UI_MENU_POPUP_STATUS_REPLAY");
                            // SDK TestPopupMenu creates constant native status callbacks but does not
                            // prepare them. This is one explicit effect phase, never an assertion side effect.
                            _selected.PopupStatusPreparedFor = _menu;
                            _menu.PrepareForDisplay(null); guard(); FreezeMenu(_selected); return true;
                        });
                }
                if (!request.OpenOnly)
                {
                    Add("menu-item-readback", false, guard => { guard();
                        if (_selected == null)
                        {
                            string kind = _kind;
                            if (kind == "auto")
                            {
                                var displayed = _cell.Components.Where(p => MenuContent(p.Value) != null).ToArray();
                                if (displayed.Length == 0) return false;
                                if (displayed.Length != 1) throw new InvalidOperationException("FLOW_UI_MENU_DISPLAYED_KIND_AMBIGUOUS");
                                kind = displayed[0].Key;
                            }
                            var item = _cell.Components[kind]; if (MenuContent(item) == null) return false; FreezeMenu(item);
                        }
                        RequireFrozenMenu();
                        if (_selected.Source == null || !FlowUiRootBinding.Contains(_root.Root, _selected.Source)
                            || _target != null && !ReferenceEquals(_selected.Source, _target))
                            throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_OPENER_PROVENANCE_REQUIRED");
                        var candidates = request.NameCandidates();
                        var matches = _items.Select((item, index) => (Item: item as DropdownMenuAction, Index: index))
                            .Where(p => p.Item != null && candidates.Contains(p.Item.name, StringComparer.Ordinal)).ToArray();
                        if (matches.Length != 1) throw new InvalidOperationException("FLOW_UI_MENU_ITEM_MISSING_OR_AMBIGUOUS");
                        _selectedIndex = matches[0].Index; _action = matches[0].Item; RequireStatus(); return true;
                    });
                    if (request.Selects)
                    {
                        Add("menu-selection", true, guard => { guard(); RequireFrozenMenu(); RequireStatus();
                            bool selected = _selected.Component.SimulateItemSelection(_selectedIndex); _callbackReturned = selected;
                            guard(); if (!selected) throw new InvalidOperationException("FLOW_UI_MENU_SELECTION_NOT_RETURNED"); return true;
                        });
                        Add("discard-after-selection", true, guard => { guard(); RequireFrozenMenu();
                            _selected.Component.DiscardMenu(); _selected.Source = null; _selected.PopupStatusPreparedFor = null;
                            guard(); if (MenuContent(_selected) != null) throw new InvalidOperationException("FLOW_UI_MENU_DISCARD_UNCONFIRMED"); _discarded = true; return true;
                        });
                    }
                }
            }
            private void Add(string kind, bool effect, Func<Action, bool> run) => _calls.Add(new Call(kind, effect, run));
            private void RequireTarget()
            {
                if (_target == null) throw new InvalidOperationException("FLOW_UI_MENU_TARGET_REQUIRED");
                _root.RequireTarget(_target);
                if (!ElementVisibilityEvaluator.IsVisible(_target) || !_target.enabledInHierarchy) throw new InvalidOperationException("FLOW_UI_MENU_TARGET_NOT_READY");
                if (_trigger != null) _root.RequireTarget(_trigger);
            }
            private void FreezeMenu(MenuComponentCell item)
            {
                _selected = item; _menu = MenuContent(item);
                if (_menu == null) throw new InvalidOperationException("FLOW_UI_MENU_DISPLAY_REQUIRED");
                var items = _menu.MenuItems(); if (items.Count > 4096) throw new InvalidOperationException("FLOW_UI_MENU_ITEM_LIMIT");
                _items = items.ToArray(); _names = _items.Select(v => (v as DropdownMenuAction)?.name).ToArray();
                _statuses = _items.Select(v => (v as DropdownMenuAction)?.status ?? DropdownMenuAction.Status.None).ToArray();
            }
            private void RequireFrozenMenu()
            {
                if (_selected == null || !ReferenceEquals(MenuContent(_selected), _menu)) throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_DISPLAY_CHANGED");
                var current = _menu.MenuItems();
                if (current.Count != _items.Length || _items.Where((value, i) => !ReferenceEquals(value, current[i])
                    || (value as DropdownMenuAction)?.name != _names[i]
                    || ((value as DropdownMenuAction)?.status ?? DropdownMenuAction.Status.None) != _statuses[i]).Any())
                    throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_ITEMS_OR_STATUS_CHANGED");
            }
            private void RequireStatus()
            {
                if (_action == null) throw new InvalidOperationException("FLOW_UI_MENU_EXACT_ITEM_REQUIRED");
                var status = _action.status; bool disabled = (status & DropdownMenuAction.Status.Disabled) != 0;
                if (status == DropdownMenuAction.Status.None || (status & DropdownMenuAction.Status.Hidden) != 0
                    || _request.Selects && disabled || !_request.Selects && disabled != _request.ExpectsDisabled)
                    throw new InvalidOperationException("FLOW_UI_MENU_ITEM_STATUS_MISMATCH");
            }
            private Action Guard(Action original)
            {
                if (original == null) throw new ArgumentNullException(nameof(original));
                return () => { original(); _credentials(); _root.RequireCurrent(Root); };
            }
            public void DispatchOnce(string kind, string originalTicketId, Action checkOriginalOwner)
            {
                if (_faulted || string.IsNullOrEmpty(originalTicketId) || !_tickets.Add(originalTicketId) || _next >= _calls.Count || kind != NextKind)
                { _faulted = true; throw new InvalidOperationException("FLOW_UI_MENU_REPLAY_OR_SEQUENCE_CHANGED"); }
                var guard = Guard(checkOriginalOwner); guard(); var call = _calls[_next]; _faulted = true;
                if (call.Effect) Dispatched = true;
                bool complete = call.Run(guard); guard(); if (complete) _next++; _faulted = false;
            }
            public bool Observe(Action checkOriginalOwner)
            {
                if (_faulted || _next != _calls.Count) return false;
                var guard = Guard(checkOriginalOwner); guard();
                if (_request.Selects)
                {
                    if (!_callbackReturned || !_discarded || MenuContent(_selected) != null) throw new InvalidOperationException("FLOW_UI_MENU_SELECTION_READBACK_UNCONFIRMED");
                }
                else
                {
                    RequireFrozenMenu();
                    if (_request.OpenOnly && _pointerReceipts != 2) throw new InvalidOperationException("FLOW_UI_MENU_POINTER_RECEIPTS_UNCONFIRMED");
                    if (!_request.OpenOnly) RequireStatus();
                }
                guard(); ReadbackVerified = true; return true;
            }
        }
    }
}
