// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed class UPilotDragDropService
    {
        private readonly UPilotBridge _bridge;

        public UPilotDragDropService(UPilotBridge bridge)
        {
            _bridge = bridge;
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("dragdrop.execute", HandleDragDropExecuteAsync);
        }

        private async Task HandleDragDropExecuteAsync(string id, string json, CancellationToken token)
        {
            UPilotWindowInputRegistry.ValidatePayload<DragDropPayload>(json);
            var msg = JsonUtility.FromJson<DragDropMessage>(json);
            var payload = msg?.payload ?? new DragDropPayload();

            var tcs = new TaskCompletionSource<DragDropResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = ExecuteDragDrop(payload);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var resultPayload = await tcs.Task;
                await _bridge.SendResultAsync(id, "dragdrop.execute", resultPayload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"执行拖放失败：{ex.Message}", token, "dragdrop.execute", errorDetail: null, exception: ex);
            }
        }

        private static DragDropResultPayload ExecuteDragDrop(DragDropPayload payload)
        {
            var source = UPilotWindowInputRegistry.Resolve(payload.sourceWindowInstanceId);
            if (source == null)
            {
                return new DragDropResultPayload
                {
                    ok = false,
                    state = $"SOURCE_WINDOW_NOT_AVAILABLE:{payload.sourceWindowInstanceId}",
                    dragType = payload.dragType,
                    visualMode = DragAndDrop.visualMode.ToString(),
                };
            }

            var target = UPilotWindowInputRegistry.Resolve(payload.targetWindowInstanceId);
            if (target == null)
            {
                return new DragDropResultPayload
                {
                    ok = false,
                    state = $"TARGET_WINDOW_NOT_AVAILABLE:{payload.targetWindowInstanceId}",
                    dragType = payload.dragType,
                    visualMode = DragAndDrop.visualMode.ToString(),
                };
            }

            var mods = UPilotPlayInputService.ParseModifiers(payload.modifiers);
            var from = new Vector2(payload.fromX, payload.fromY);
            var to = new Vector2(payload.toX, payload.toY);

            var eventWarning = false;
            try { source.Focus(); }
            catch (Exception ex)
            {
                eventWarning = true;
                Logger.LogError("DragDrop", $"Source focus failed: {ex.Message}");
            }

            try { DragAndDrop.PrepareStartDrag(); }
            catch (Exception ex)
            {
                eventWarning = true;
                Logger.LogError("DragDrop", $"PrepareStartDrag failed: {ex.Message}");
            }

            var dragType = (payload.dragType ?? "custom").ToLowerInvariant();
            switch (dragType)
            {
                case "asset":
                {
                    var paths = payload.assetPaths ?? Array.Empty<string>();
                    DragAndDrop.paths = paths;

                    DragAndDrop.objectReferences = Array.FindAll(UPilotEditorDragGesture.ResolvePayload(paths, null), obj => obj != null);
                    break;
                }
                case "gameobject":
                {
                    DragAndDrop.paths = Array.Empty<string>();

                    var ids = payload.gameObjectIds ?? Array.Empty<ulong>();
                    DragAndDrop.objectReferences = Array.FindAll(UPilotEditorDragGesture.ResolvePayload(null, ids), obj => obj != null);
                    break;
                }
                default:
                {
                    DragAndDrop.paths = Array.Empty<string>();
                    DragAndDrop.objectReferences = Array.Empty<UnityEngine.Object>();
                    if (!string.IsNullOrEmpty(payload.customData))
                        DragAndDrop.SetGenericData("customData", payload.customData);
                    dragType = "custom";
                    break;
                }
            }

            try { DragAndDrop.StartDrag($"upilot:{dragType}"); }
            catch (Exception ex)
            {
                eventWarning = true;
                Logger.LogError("DragDrop", $"StartDrag failed: {ex.Message}");
            }

            eventWarning |= !SafeSendEvent(source, new Event
            {
                type = EventType.MouseDown,
                mousePosition = from,
                button = 0,
                modifiers = mods,
            });

            eventWarning |= !SafeSendEvent(source, new Event
            {
                type = EventType.MouseDrag,
                mousePosition = from,
                button = 0,
                modifiers = mods,
            });

            try { target.Focus(); }
            catch (Exception ex)
            {
                eventWarning = true;
                Logger.LogError("DragDrop", $"Target focus failed: {ex.Message}");
            }

            eventWarning |= !SafeSendEvent(target, new Event
            {
                type = EventType.DragUpdated,
                mousePosition = to,
                button = 0,
                modifiers = mods,
            });

            eventWarning |= !SafeSendEvent(target, new Event
            {
                type = EventType.DragPerform,
                mousePosition = to,
                button = 0,
                modifiers = mods,
            });

            try { DragAndDrop.AcceptDrag(); }
            catch { eventWarning = true; }

            return new DragDropResultPayload
            {
                ok = true,
                state = eventWarning
                    ? $"dragdrop:{dragType}:{payload.sourceWindowInstanceId}->{payload.targetWindowInstanceId}:event_warning"
                    : $"dragdrop:{dragType}:{payload.sourceWindowInstanceId}->{payload.targetWindowInstanceId}",
                dragType = dragType,
                visualMode = DragAndDrop.visualMode.ToString(),
            };
        }

        private static bool SafeSendEvent(EditorWindow window, Event evt)
        {
            try
            {
                UPilotEditorDragGesture.Send(window, evt);
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError("DragDrop", $"SendEvent failed: {ex.Message}");
                return false;
            }
        }
    }
}
