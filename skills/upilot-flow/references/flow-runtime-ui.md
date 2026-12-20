# Runtime UI Flow cases

Use this guide for all ten `upilot.runtime_ui_*` Steps.
Read [Case authoring](flow-case-authoring.md) for ownership and focus, and inspect
the current compiled catalog before validating a plan.

For a tabbed fixture, use a single runtime Case with one StepGroup per page.
Open a saved clean test scene, enter PlayMode once, then create the owned UI.
Click each tab and wait for the page identifier before targeting children.
Verify the receiver after each gesture. Release owned resources in Finally,
wait for deferred destruction and return to EditMode. A failed earlier page
can prevent all later groups from running. Keep optional backends separate.

## Select the backend and exact target

| `backend` | `target` and `elementName` | Availability and scene prerequisites |
| --- | --- | --- |
| `uitoolkit` | `target` selects the exact GameObject with one `UIDocument`; `elementName` is a unique element name inside its root. Click/input require a nonempty name. Observations may omit it to inspect the root. | Built-in adapter; an active UIDocument, PanelSettings and attached runtime panel are required for interaction. This does not require the optional official Editor UITK test SDK. |
| `ugui` | `target` selects the exact control GameObject, such as the Button or InputField object. Omit `elementName`. | The uGUI package and its UPilot adapter must be compiled. Interaction requires the existing Canvas, raycast path and EventSystem. |
| `tmp` | `target` selects the exact TMP_InputField, TMP text or supported button GameObject. Omit `elementName`. | The TMP and uGUI adapters must be compiled; the project supplies TMP resources/fonts and the existing Canvas/EventSystem. TMP can be supplied by the separate package or the supported uGUI package version. |

Use a stable object selector such as
`{"scenePath":"Assets/Scenes/Profile.unity","hierarchy":["ProfileUI"]}`.
For uGUI/TMP, include the path down to the control, for example
`["Canvas","Profile","DisplayName"]`. Do not substitute a parent Canvas for the
control. UI Toolkit `elementName` is an exact name, not a CSS selector, query path
or Editor window selector. Multiple matches fail rather than picking the first.
Missing packages, unsupported controls or unavailable observation APIs remain
explicit failures; do not install dependencies or swap backends during a run.

All runtime UI Steps require stable PlayMode. Use an explicit `upilot.enter_play_mode`
Step only when the plan owns that transition. If the user starts in PlayMode,
preserve it unless a mode change was requested. For uGUI/TMP, current interaction
supports Display 0; non-overlay canvases need their configured active camera.

## Input, observation and business assertions

- `runtime_ui_input` requires `text`, including `""` for clearing. `mode: replace`
  replaces the text. `append` adds to the frozen original text. Supply at most
  4096 characters per Step. No strategy needs OS foreground or injects desktop keys.
  - `strategy: focus_set` is recommended for forms. Acquire missing control focus
    once, verify it, then write the whole result once.
  - `strategy: set` skips focus acquisition. Both setter strategies use
    InputField.text, TMP_InputField.text or TextField.value with normal change
    notification. An unchanged value may produce no notification. Both require a
    writable, interactable original field and verify text and committed value.
    They fail on truncation, callback rewrite or a changed baseline. Appending to
    an uncommitted buffer is rejected. No fallback, replay or clipboard is used.
  - `strategy: keyboard` (default) uses component key events with bounded focus
    recovery. Choose it for per-key filters, interruptions and delayed fields.
    These events do not prove desktop keyboard or IME coverage.
- `runtime_ui_click` dispatches component pointer events to the original target.
  Missing/occluded/stale targets are not retargeted, and unknown input is not replayed.
  For a rejected native click inspect `checkpointJson.clickFailure` on the failed
  action. Compare `admission` and `latest` by stage, frame, point and hit.
  Coordinates use screen space for uGUI/TMP and panel space for UI Toolkit.
  A tested `noHit` differs from an untested sample. An `occluded` sample names
  the actual blocker. If the failure precedes a pick, do not infer a hit from
  default fields. A successful earlier wait cannot guarantee a later click.
  Do not repeat clicks after a partial dispatch.
- `runtime_ui_wait` observes until its condition matches under the original Step
  deadline. `runtime_ui_assert` evaluates the current observation and fails on a
  mismatch. Boolean conditions are `exists`, `enabled`, `visible`, `interactable`
  and `focused`; their omitted `expected` means `true`.
- `condition: text` compares visible/editing text. `condition: value` compares a
  supported control value, with `valueType` of `string` (default), `boolean`,
  `integer` or `number`. A delayed UITK TextField's editing `text` can change before
  its committed `value` under `keyboard`. Setter strategies commit the value directly. Use the
  application's actual commit action and then observe the required value. Numeric
  `op: approx` requires an explicit tolerance.
- Click and input outputs include `dispatched: true` and `businessEffectVerified: false`.
  Even successful input readback does not establish a save, purchase or navigation.
  Follow the action with a result-control wait/assertion or a project business
  FlowStep that independently reads the authoritative model. A display assertion
  proves only that display result; persistent storage needs its own assertion.

## uGUI gestures and list positioning

Use `backend: ugui` and a unique control GameObject in a loaded ordinary scene.
A custom handler may receive a raycast through a child Graphic. Bind the actual
handler owner, including for nested lists. The built-ins use EventSystem left-pointer
events on Display 0. They do not inject a device or simulate multitouch.
Point objects have numeric `x` and `y` in [0,1], measured from the bottom left
of the control or ScrollRect viewport. Points default to the center.

| Step | Gesture arguments |
| --- | --- |
| `upilot.runtime_ui_drag` | Optional `start`, required `end` unless `endTarget` selects a separate drop receiver. In that case `end` is relative to it. Only explicit drops deliver Drop. Defaults to 500 ms and 10 moves. |
| `upilot.runtime_ui_swipe` | `direction` is finger movement (up/down/left/right). Centered `distance` is a fraction strictly between 0 and 1, default 0.6. Defaults to 300 ms and 8 moves. |
| `upilot.runtime_ui_scroll` | Use nonzero wheel `deltaX` and/or `deltaY` in Unity units. Optional `point`, `repeat` (1) and `intervalMs` (100). |
| `upilot.runtime_ui_long_press` | Hold for `durationMs` (1000). Release without Click unless `dispatchClick: true`. |
| `upilot.runtime_ui_double_click` | `intervalMs` (150) between presses. Both must reach the same target within the 300 ms window. |
| `upilot.runtime_ui_scroll_to` | Prepare a ScrollRect by setting position and verifying it on a later frame. Use `mode: normalized` with `horizontal` and/or `vertical` (0 at left/bottom, 1 at right/top), or `mode: item` with an instantiated `itemTarget` under Content and `alignment` (nearest/start/center/end). This stops inertia and provides no input coverage. |

Drag and swipe accept `durationMs`, `steps` (at least 2), and `easing`
(linear/easeIn/easeOut). Leave enough travel after the native drag threshold.
The executor commits individual samples across frames. Actual time may exceed
planned time. Inspect `actualDurationMs`, `actualMoveCount` and the checkpoint
intervals. A canceled gesture may send a single outstanding Up and EndDrag
under the original cleanup authority. Those callbacks can change business state.
Restore owned changes in Finally and never replay unknown effects.

Use wait/assert with `horizontalNormalizedPosition`, `verticalNormalizedPosition`,
`scrollVelocityX` or `scrollVelocityY` and a numeric `expected` (no `valueType`).
`scrollSettled` needs three distinct Player frames with local position changes
at most 0.5 and speed at most 1 unit/s. To test `inViewport` or `fullyInViewport`,
select the child as `target` and its list as `scrollTarget`. Check `interactable`
separately before clicking. After a gesture verify a business result independently.

[Complete list example](../assets/flow-authoring/ugui-list.flow.json) assumes
a disposable Shop scene already open in EditMode, an unobstructed vertical list
at the top, enough content to scroll, and a pre-created Goods30 button. Adapt
the selectors and authorize the mode transitions before running it.

## UI Toolkit gestures and list positioning

| Runtime UI capability | ugui | uitoolkit | tmp |
| --- | --- | --- | --- |
| click, input, wait/assert on common properties | yes | yes | yes |
| drag, swipe, scroll, long_press, double_click | yes | yes | no |
| scroll_to and seven scroll observations | ScrollRect | ScrollView | no |

Use the same Step IDs, durations, sampling, directions and bottom-left point
coordinates as above. Set `backend: uitoolkit`, select the UIDocument as
`target` and give the unique source `elementName`. ScrollView points are
relative to its content viewport. Use a runtime Panel in PlayMode.

- For a mouse drag, use `end` or `endElementName`. Only specify `endTarget`
  for a destination in another UIDocument on the same Panel. The release point
  must hit that element or its descendant. Application code handles the drop.
  Verify it separately, for example by asserting the equipped item name.
- Swipe sends one touch stream to support native ScrollView scrolling. Wheel
  input uses WheelEvent with the vertical sign converted from the uGUI convention.
  Check which nested list owns the hit. Check the resulting position separately.
- Long press uses mouse down and cancellation by default. Setting
  `dispatchClick: true` requests a normal release. Cancellation can run callbacks.
  Double click uses two native mouse presses. No extra ClickEvent is synthesized.
- For `scroll_to`, name the ScrollView in `elementName`. Use normalized axes
  (left/bottom 0, right/top 1), or `mode: item` and `itemElementName` unique
  under that list's content. Only instantiated rows in standard ScrollViews
  are supported. Positioning waits for stability under the original deadline,
  writes scrollOffset once if needed and checks a later frame.
- The same seven conditions apply. For `inViewport` and `fullyInViewport`,
  use the child as `elementName` and the list as `scrollElementName`.
  `scrollTarget` defaults to the child's document. For position, velocity
  or stability, use the ScrollView as `elementName`. Velocity is a two-frame
  estimate of content motion in layout units per second, positive right/up.
  Stability uses three frames. Visibility and hit testing need separate checks.

[UI Toolkit list example](../assets/flow-authoring/uitoolkit-list.flow.json)
expects the same disposable Shop scene with `ShopUIDocument`, its `ShopList`
ScrollView and an already instantiated `Goods30` button.

## Complete native-plan example

[runtime-ui-profile.flow.json](../assets/flow-authoring/runtime-ui-profile.flow.json)
is a complete FlowPlan v2 using only built-in Steps. Copy it into the project's
configured Flow root and adapt the scene, hierarchy and control names together.
It is a consumer example, not an automatically provisioned scene or a repository
acceptance test. Its explicit preconditions are:

1. The current project is in EditMode with the saved
   `Assets/Scenes/Profile.unity` already open. The requested test authorizes entering
   PlayMode and returning to EditMode; the plan does not open or save another scene.
2. Its `ProfileUI` GameObject has one working UIDocument containing a non-delayed
   TextField named `display-name`, Button `save-profile`, and Label `saved-name`.
   The label starts empty. The application's button handler reads the field and
   updates the label after the in-memory profile save succeeds.
3. This test profile is disposable in-memory state. If the real handler writes a
   file, account or shared model, add project-owned setup/checkpoint and Finally
   restoration before using the plan; exiting PlayMode does not undo such writes.

The plan enters PlayMode, waits for input readiness, asserts the initial result is
empty, replaces then appends text, checks the field value, clicks Save, and waits
for the new result label. Its Finally returns to EditMode because this example
started there and owns that transition. For a case targeting an existing PlayMode
session, remove both mode Steps and define cleanup for only the state it owns.
Do not add broad object deletion or force mode switching as generic cleanup.

Validate through the official Flow entry before starting, then retain the original
run identity and observe business, Finally/cleanup and report outcomes separately.
If Finally fails, the plan has not proved restoration. Drafting or schema validation
of this sample is not a successful runtime test on the consumer's scene.
