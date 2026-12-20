// SPDX-License-Identifier: MIT
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Acceptance
{
    // Explicitly added in PlayMode, never auto-loaded. No project textures or scene files.
    public sealed class FrameDebuggerHudFixture : MonoBehaviour
    {
        public enum Drawing { Images, Combined, SeparateCanvases }
        public Drawing drawing;
        Drawing _built;
        RectTransform _root;
        Texture2D _texture;
        Sprite _arrow;

        void Start()
        {
            _texture = new Texture2D(64, 32, TextureFormat.RGBA32, false);
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 64; x++)
                {
                    var dy = Mathf.Abs(y - 15.5f);
                    bool inside = x < 38 ? dy < 5 : dy < (64 - x) * 0.6f;
                    _texture.SetPixel(x, y, inside ? Color.white : Color.clear);
                }
            _texture.Apply();
            _arrow = Sprite.Create(_texture, new Rect(0, 0, 64, 32), Vector2.one * .5f, 100, 0, SpriteMeshType.FullRect);
            Build();
        }

        void Update() { if (_built != drawing) Build(); }

        void Build()
        {
            if (_root != null) { _root.gameObject.SetActive(false); Destroy(_root.gameObject); }
            _built = drawing;
            var canvas = new GameObject("UPilot.FrameDebugger.HUD", typeof(Canvas), typeof(CanvasScaler));
            _root = (RectTransform)canvas.transform;
            _root.SetParent(transform, false);
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            if (drawing == Drawing.Combined)
            {
                var combined = canvas.AddComponent<FixtureMultiImage>();
                combined.sprite = _arrow;
                combined.raycastTarget = false;
            }
            for (int i = 0; i < 200; i++)
            {
                var item = new GameObject("Arrow " + i, typeof(RectTransform));
                var rect = (RectTransform)item.transform;
                rect.SetParent(_root, false);
                rect.sizeDelta = new Vector2(72, 36);
                rect.anchoredPosition = new Vector2((i % 10 - 4.5f) * 104, (9.5f - i / 10) * 92);
                if (drawing == Drawing.Combined) continue;
                if (drawing == Drawing.SeparateCanvases) item.AddComponent<Canvas>().overrideSorting = true;
                var image = item.AddComponent<Image>();
                image.raycastTarget = false;
                image.sprite = _arrow;
                image.color = Tint(i);
            }
        }

        internal static Color32 Tint(int i) => (i / 10 + i % 10) % 2 == 0
            ? new Color32(255, 99, 99, 255) : new Color32(66, 225, 163, 255);

        void OnDestroy()
        {
            if (_root != null) Destroy(_root.gameObject);
            if (_arrow != null) Destroy(_arrow);
            if (_texture != null) Destroy(_texture);
        }
    }

    internal sealed class FixtureMultiImage : Image
    {
        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            var toLocal = rectTransform.worldToLocalMatrix;
            for (int i = 0; i < transform.childCount; i++)
            {
                var child = (RectTransform)transform.GetChild(i);
                var matrix = toLocal * child.localToWorldMatrix;
                var r = child.rect;
                var color = FrameDebuggerHudFixture.Tint(i);
                int start = mesh.currentVertCount;
                mesh.AddVert(matrix.MultiplyPoint3x4(new Vector3(r.xMin, r.yMin)), color, Vector2.zero);
                mesh.AddVert(matrix.MultiplyPoint3x4(new Vector3(r.xMin, r.yMax)), color, Vector2.up);
                mesh.AddVert(matrix.MultiplyPoint3x4(new Vector3(r.xMax, r.yMax)), color, Vector2.one);
                mesh.AddVert(matrix.MultiplyPoint3x4(new Vector3(r.xMax, r.yMin)), color, Vector2.right);
                mesh.AddTriangle(start, start + 1, start + 2);
                mesh.AddTriangle(start + 2, start + 3, start);
            }
        }
    }
}
