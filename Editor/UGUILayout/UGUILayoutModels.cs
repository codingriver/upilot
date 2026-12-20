// SPDX-License-Identifier: MIT
// Independently implemented against the documented layout contract and public Unity APIs.
using System;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    [Serializable] public sealed class LayoutParameters
    {
        public string axis = "x", edge = "min", reference = "selectionBounds", referenceId = "";
        public string space = "parent", spaceId = "", mode = "centers", nestedSelectionPolicy = "reject";
        public string direction = "first", widget = "empty", component = "image", name = "", assetPath = "", assetGuid = "", localFileId = "";
        public string persistencePolicy = "respectStage", resizeAnchor = "pivot";
        public string documentId = "", referenceImageId = "", outputPath = "", text = "Text", saveMode = "prefab", unsavedPolicy = "cancel";
        public float gap, width = 100, height = 100, x, y, opacity = 0.5f, rotation, spacing;
        public bool allowOverlap, allowReorder, overwrite, nativeSize, active = true, recursive, locked, visible = true, includeScrollbars;
        public int columns = 5, pageSize = 100, offset, pixelWidth = 1024, pixelHeight = 1024;
        public string[] order = Array.Empty<string>();
        public Color color = Color.white;
        public bool raycastTarget;
    }
    [Serializable] public sealed class LayoutRequest
    {
        public int schemaVersion = 1;
        public string requestId = "", expectedServerLifecycleId = "", operation = "";
        public string[] targets = Array.Empty<string>();
        public LayoutParameters parameters = new LayoutParameters();
    }
    [Serializable] public sealed class LayoutApplyRequest
    {
        public string requestId = "", expectedServerLifecycleId = "", planId = "", token = "";
    }
    [Serializable] public sealed class LayoutChange
    {
        public string targetId, name, property, before, after;
    }
    [Serializable] public sealed class LayoutPlanView
    {
        public int schemaVersion = 1;
        public string planId, token, operation, status = "preview", message = "";
        public double expiresAtEditorSeconds;
        public LayoutChange[] changes = Array.Empty<LayoutChange>();
        public string[] warnings = Array.Empty<string>();
    }
    [Serializable] public sealed class LayoutResult
    {
        public string requestId, planId, status, message = "", edited = "unchanged", saved = "not_requested", rollback = "not_needed", cleanup = "verified";
        public string[] objects = Array.Empty<string>();
    }
    [Serializable] public sealed class LayoutObjectInfo
    {
        public string id, name, parentId, scene, prefabPath, driver;
        public int siblingIndex;
        public bool active;
        public Vector2 size, anchorMin, anchorMax, pivot;
        public Vector3 localPosition, localScale, localEuler;
    }
    [Serializable] public sealed class LayoutInspection { public LayoutObjectInfo[] objects; }
    [Serializable] public sealed class LayoutCatalog
    {
        public int schemaVersion = 1;
        public int protocolVersion = 1;
        public bool compiled = true, enabled, busy, callableNow;
        public string reason;
        public string[] operations;
        public string[] widgets = { "empty", "image", "rawImage", "button", "text", "hScroll", "vScroll" };
        public string[] components = { "image", "horizontalLayout", "verticalLayout", "gridLayout" };
    }
    [Serializable] public sealed class LayoutReference
    {
        public string id, source, hash, label;
        public float x, y, width, height, opacity = .5f, rotation;
        public bool visible = true, locked;
        public int pixelWidth, pixelHeight;
    }
    [Serializable] public sealed class LayoutDocument
    {
        public int schemaVersion = 1;
        public string documentId, assetGuid, assetPath, rootId;
        public float x, y;
        public LayoutReference[] references = Array.Empty<LayoutReference>();
    }
    [Serializable] public sealed class LayoutDocuments { public LayoutDocument[] documents; }
    [Serializable] public sealed class LayoutReferences { public LayoutReference[] references; }
    [Serializable] public sealed class LayoutCaptureResult
    {
        public string requestId, status = "running", message = "", cleanup = "pending";
        public string worker = "running", nativeCleanup = "not_started", sceneCleanup = "not_started";
        public bool terminal;
        public string[] paths = Array.Empty<string>();
        public string[] sha256 = Array.Empty<string>();
        public int pixelWidth, pixelHeight;
        public Rect sourceRootRect, cloneRootRect, frameBounds;
        public Vector3 sourceRootLocalScale, sourceRootWorldScale, cloneRootLocalScale;
        public int geometryNodeCount;
        public bool geometryTruncated, sourceGeometryAfterObserved;
        public LayoutCaptureGeometry[] geometry = Array.Empty<LayoutCaptureGeometry>();
    }
    [Serializable] public sealed class LayoutCaptureGeometry
    {
        public string path, name;
        public Rect sourceBounds, cloneBounds, sourceBoundsAfter;
        public Vector3 sourceLocalScale, cloneLocalScale, sourceLocalScaleAfter;
        public bool hasCanvas, hasMask, hasText;
    }
}
