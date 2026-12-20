using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    // Pooling also updates Unity's pressed button state. Call only inside an authorized dispatch.
    internal static class RuntimeUiToolkitPointer
    {
        internal static void Send(VisualElement root, Vector2 position, Vector2 delta, TouchPhase phase,
            bool touch, int count = 1, VisualElement cancelTarget = null)
        {
            var finger = new Touch { fingerId = 0, position = position, rawPosition = position,
                deltaPosition = delta, phase = phase, tapCount = count, type = TouchType.Direct };
            var mouse = touch ? null : new Event { mousePosition = position, button = 0, clickCount = count,
                delta = delta, type = phase == TouchPhase.Began ? EventType.MouseDown :
                    phase == TouchPhase.Moved ? EventType.MouseDrag : EventType.MouseUp };
            // A MouseUp payload clears the pressed bit even for a PointerCancel. Never send a second Up.
            using EventBase evt = phase switch
            {
                TouchPhase.Began => touch ? PointerDownEvent.GetPooled(finger, EventModifiers.None) : PointerDownEvent.GetPooled(mouse),
                TouchPhase.Moved => touch ? PointerMoveEvent.GetPooled(finger, EventModifiers.None) : PointerMoveEvent.GetPooled(mouse),
                TouchPhase.Ended => touch ? PointerUpEvent.GetPooled(finger, EventModifiers.None) : PointerUpEvent.GetPooled(mouse),
                TouchPhase.Canceled => touch ? PointerCancelEvent.GetPooled(finger, EventModifiers.None) : PointerCancelEvent.GetPooled(mouse),
                _ => throw new System.ArgumentOutOfRangeException(nameof(phase))
            };
            if (cancelTarget != null) evt.target = cancelTarget;
            root.SendEvent(evt);
        }

        internal static void Wheel(VisualElement root, Vector2 position, Vector2 delta)
        {
            using var wheel = WheelEvent.GetPooled(new Event { type = EventType.ScrollWheel,
                mousePosition = position, delta = new Vector2(delta.x, -delta.y) });
            root.SendEvent(wheel);
        }
    }
}
