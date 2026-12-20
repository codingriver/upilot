using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // A single click owns this trace. Never retain native objects or perform a diagnostic re-pick.
    [Serializable]
    public sealed class RuntimeUiClickEvidence
    {
        public string backend, target, coordinateSpace, errorCode;
        public string stage = "admission";
        public RuntimeUiHitSample admission, latest;

        public void Record(string reason, Vector2 point, string hit, bool tested = true)
        {
            bool finite = !float.IsNaN(point.x) && !float.IsNaN(point.y) && !float.IsInfinity(point.x) && !float.IsInfinity(point.y);
            latest = new RuntimeUiHitSample {
                stage = stage, frame = Time.frameCount, tested = tested, hasPoint = tested && finite,
                point = tested && finite ? point : Vector2.zero, hit = hit, reason = reason
            };
            if (stage == "admission" && admission == null) admission = latest;
        }

        public static string Label(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int count = Math.Min(96, name.Length);
            if (char.IsHighSurrogate(name[count - 1])) count--;
            return name.Substring(0, count).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }
    }

    [Serializable]
    public sealed class RuntimeUiHitSample
    {
        public string stage, reason, hit;
        public int frame;
        public bool tested, hasPoint;
        public Vector2 point;
        public int screenWidth, screenHeight;
        public Vector2 canvasSize;
        public Vector2 canvasOrigin;
        public bool rendererCulled, clipped, insideScreen, insideCanvas;
        public string context;
    }
}
