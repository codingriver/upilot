// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
namespace CodingRiver.UPilot
{
[Serializable]
    internal sealed class NativeRequest
    {
        public NativeTargetRequest[] targets = Array.Empty<NativeTargetRequest>();
        public string[] channels = { "color" };
        public string syncMode = "sameFrame";
        public string completionPolicy = "allOrNothing";
        public NativePolicy capturePolicy = new NativePolicy();
        public string outputDirectory = string.Empty;
        public string requestKey = string.Empty;
    }
[Serializable]
    internal sealed class NativePolicy
    {
        public bool requireVerifiedPixels = true;
        public bool allowFallback;
        public bool allowOcclusionSensitive;
        public bool allowStaleFrame;
        public int maxStaleFrameAgeMs;
    }
[Serializable]
    internal sealed class NativeTargetRequest
    {
        public string targetId = string.Empty;
        public string kind = "camera";
        public string instanceId = string.Empty;
        public string domainGeneration = string.Empty;
        public string hierarchyPath = string.Empty;
        public string exactName = string.Empty;
        public string cameraName = string.Empty;
        public string fullTypeName = string.Empty;
        public string title = string.Empty;
        public bool requireContentRect;
        public int targetDisplay;
        public string[] channels = Array.Empty<string>();
        public bool depthPreview;
        public int width = 1280;
        public int height = 720;
    }
[Serializable]
    internal sealed class NativeFrame
    {
        public int frameCount;
        public float fixedTime;
        public string playModeState;
        public long capturedAtUtcMs;
    }
[Serializable]
    internal sealed class NativeCameraEvidence
    {
        public string instanceId;
        public string name;
        public string hierarchyPath;
        public string scenePath;
        public float nearClip;
        public float farClip;
        public bool orthographic;
        public float fieldOfView;
        public float orthographicSize;
        public float aspect;
        public int targetDisplay;
        public bool usesReversedZBuffer;
        public float[] viewMatrix = Array.Empty<float>();
        public float[] projectionMatrix = Array.Empty<float>();
        public float[] cameraToWorldMatrix = Array.Empty<float>();
    }
[Serializable]
    internal sealed class NativeWindowRect
    {
        public string coordinateSpace = "screenPixels";
        public int left;
        public int top;
        public int right;
        public int bottom;
    }
[Serializable]
    internal sealed class NativeWindowEvidence
    {
        public string instanceId;
        public string domainGeneration;
        public string title;
        public string fullTypeName;
        public bool focused;
        public float x;
        public float y;
        public float width;
        public float height;
        public float pixelsPerPoint;
        public bool contentRectVerified;
        public bool cropComplete;
        public bool includesDecorations;
        public string geometrySource;
        public NativeWindowRect hostRect;
        public NativeWindowRect contentRect;
        public NativeWindowRect cropRect;
        public int contentLeft;
        public int contentTop;
        public int contentRight;
        public int contentBottom;
        public int cropLeft;
        public int cropTop;
        public int cropRight;
        public int cropBottom;
    }
[Serializable]
    internal sealed class NativeGameViewEvidence
    {
        public int targetDisplay;
        public int screenWidth;
        public int screenHeight;
        public int requestedWidth;
        public int requestedHeight;
        public int outputWidth;
        public int outputHeight;
        public long capturedAt;
        public string sourceLayout;
        public string outputLayout;
        public bool aspectRatioMatches;
        public string aspectWarning;
        public string readbackPath = "RenderTexture->Texture2D.ReadPixels->EncodeToPNG (no explicit flip)";
        public string contentOrientation = "unverified";
        public string compositionComplete = "unverified";
        public string internalCrop = "unknown";
        public string resizeMode;
        public bool verticalFlipApplied;
        public int contentLeft;
        public int contentTop;
        public int contentWidth;
        public int contentHeight;
        public bool playMode;
        public bool runInBackgroundForced;
    }
[Serializable]
    internal sealed class NativeProvenance
    {
        public string captureApi;
        public bool pixelSourceVerified;
        public bool occlusionSensitive;
        public bool degraded;
        public string degradeReason;
        public string originalError;
        public string[] fallbackChain = Array.Empty<string>();
        public string matchedFullTypeName;
        public string matchedInstanceId;
        public long windowHandle;
        public int unityProcessId;
        public bool foreground;
        public long repaintRequestedAtUtcMs;
        public long repaintObservedAtUtcMs;
        public long repaintSequence;
        public bool includesSceneGui;
        public bool includesHandles;
        public float pixelsPerPoint;
        public bool contentRectVerified;
        public bool cropComplete;
        public bool includesDecorations;
        public string geometrySource;
        public NativeWindowRect hostRect;
        public NativeWindowRect contentRect;
        public NativeWindowRect cropRect;
    }
[Serializable]
    internal sealed class NativeStatistics
    {
        public long pixelCount;
        public long validPixelCount;
        public double validPixelRatio;
        public float min;
        public float max;
        public double mean;
    }
[Serializable]
    internal sealed class NativeImage
    {
        public string artifactId;
        public string targetId;
        public string role;
        public string path;
        public string mimeType;
        public string encoding;
        public string units;
        public long bytes;
        public int width;
        public int height;
        public byte[] encoded;
        public long capturedAtUtcMs;
        public bool acceptedAsEvidence;
        public NativeStatistics statistics;
    }
[Serializable]
    internal sealed class NativeFailure
    {
        public NativeWindowPixels captureDiagnostics;
        public string targetId;
        public string code;
        public string message;
        public string stage;
    }
[Serializable]
    internal sealed class NativeTargetResult
    {
        public string targetId;
        public string kind;
        public string status;
        public bool success;
        public NativeTargetRequest requested;
        public NativeCameraEvidence camera;
        public NativeWindowEvidence editorWindow;
        public NativeGameViewEvidence gameView;
        public NativeProvenance provenance;
        public string[] artifactIds = Array.Empty<string>();
    }
internal sealed class NativeBatch { public NativeFrame frame = new NativeFrame(); public readonly List<NativeTargetResult> targets = new List<NativeTargetResult>(); public readonly List<NativeImage> artifacts = new List<NativeImage>(); public readonly List<NativeFailure> failures = new List<NativeFailure>(); }
}
