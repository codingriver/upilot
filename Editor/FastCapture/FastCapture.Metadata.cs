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
[Serializable] public sealed class FastCaptureWindowRect {
public string CoordinateSpace;
public int Left;
public int Top;
public int Right;
public int Bottom;
}
[Serializable] public sealed class FastCaptureCameraEvidence {
public string InstanceId;
public string Name;
public string HierarchyPath;
public string ScenePath;
public float NearClip;
public float FarClip;
public bool Orthographic;
public float FieldOfView;
public float OrthographicSize;
public float Aspect;
public int TargetDisplay;
public bool UsesReversedZBuffer;
public float[] ViewMatrix;
public float[] ProjectionMatrix;
public float[] CameraToWorldMatrix;
}
[Serializable] public sealed class FastCaptureWindowEvidence {
public string InstanceId;
public string DomainGeneration;
public string Title;
public string FullTypeName;
public bool Focused;
public float X;
public float Y;
public float Width;
public float Height;
public float PixelsPerPoint;
public bool ContentRectVerified;
public bool CropComplete;
public bool IncludesDecorations;
public string GeometrySource;
public FastCaptureWindowRect HostRect;
public FastCaptureWindowRect ContentRect;
public FastCaptureWindowRect CropRect;
public int ContentLeft;
public int ContentTop;
public int ContentRight;
public int ContentBottom;
public int CropLeft;
public int CropTop;
public int CropRight;
public int CropBottom;
}
[Serializable] public sealed class FastCaptureGameViewEvidence {
public int TargetDisplay;
public int ScreenWidth;
public int ScreenHeight;
public int RequestedWidth;
public int RequestedHeight;
public int OutputWidth;
public int OutputHeight;
public long CapturedAt;
public string SourceLayout;
public string OutputLayout;
public bool AspectRatioMatches;
public string AspectWarning;
public string ReadbackPath;
public string ContentOrientation;
public string CompositionComplete;
public string InternalCrop;
public string ResizeMode;
public bool VerticalFlipApplied;
public int ContentLeft;
public int ContentTop;
public int ContentWidth;
public int ContentHeight;
public bool PlayMode;
public bool RunInBackgroundForced;
}
[Serializable] public sealed class FastCaptureProvenance {
public string CaptureApi;
public bool PixelSourceVerified;
public bool OcclusionSensitive;
public bool Degraded;
public string DegradeReason;
public string OriginalError;
public string[] FallbackChain;
public string MatchedFullTypeName;
public string MatchedInstanceId;
public long WindowHandle;
public int UnityProcessId;
public bool Foreground;
public long RepaintRequestedAtUtcMs;
public long RepaintObservedAtUtcMs;
public long RepaintSequence;
public bool IncludesSceneGui;
public bool IncludesHandles;
public float PixelsPerPoint;
public bool ContentRectVerified;
public bool CropComplete;
public bool IncludesDecorations;
public string GeometrySource;
public FastCaptureWindowRect HostRect;
public FastCaptureWindowRect ContentRect;
public FastCaptureWindowRect CropRect;
}
[Serializable] public sealed class FastCaptureDepthStatistics {
public long PixelCount;
public long ValidPixelCount;
public double ValidPixelRatio;
public float Min;
public float Max;
public double Mean;
}
internal static class FastCaptureMetadata {
internal static FastCaptureWindowRect Convert(NativeWindowRect value) => value==null ? null : new FastCaptureWindowRect { CoordinateSpace=value.coordinateSpace, Left=value.left, Top=value.top, Right=value.right, Bottom=value.bottom };
internal static FastCaptureCameraEvidence Convert(NativeCameraEvidence value) => value==null ? null : new FastCaptureCameraEvidence { InstanceId=value.instanceId, Name=value.name, HierarchyPath=value.hierarchyPath, ScenePath=value.scenePath, NearClip=value.nearClip, FarClip=value.farClip, Orthographic=value.orthographic, FieldOfView=value.fieldOfView, OrthographicSize=value.orthographicSize, Aspect=value.aspect, TargetDisplay=value.targetDisplay, UsesReversedZBuffer=value.usesReversedZBuffer, ViewMatrix=value.viewMatrix, ProjectionMatrix=value.projectionMatrix, CameraToWorldMatrix=value.cameraToWorldMatrix };
internal static FastCaptureWindowEvidence Convert(NativeWindowEvidence value) => value==null ? null : new FastCaptureWindowEvidence { InstanceId=value.instanceId, DomainGeneration=value.domainGeneration, Title=value.title, FullTypeName=value.fullTypeName, Focused=value.focused, X=value.x, Y=value.y, Width=value.width, Height=value.height, PixelsPerPoint=value.pixelsPerPoint, ContentRectVerified=value.contentRectVerified, CropComplete=value.cropComplete, IncludesDecorations=value.includesDecorations, GeometrySource=value.geometrySource, HostRect=Convert(value.hostRect), ContentRect=Convert(value.contentRect), CropRect=Convert(value.cropRect), ContentLeft=value.contentLeft, ContentTop=value.contentTop, ContentRight=value.contentRight, ContentBottom=value.contentBottom, CropLeft=value.cropLeft, CropTop=value.cropTop, CropRight=value.cropRight, CropBottom=value.cropBottom };
internal static FastCaptureGameViewEvidence Convert(NativeGameViewEvidence value) => value==null ? null : new FastCaptureGameViewEvidence { TargetDisplay=value.targetDisplay, ScreenWidth=value.screenWidth, ScreenHeight=value.screenHeight, RequestedWidth=value.requestedWidth, RequestedHeight=value.requestedHeight, OutputWidth=value.outputWidth, OutputHeight=value.outputHeight, CapturedAt=value.capturedAt, SourceLayout=value.sourceLayout, OutputLayout=value.outputLayout, AspectRatioMatches=value.aspectRatioMatches, AspectWarning=value.aspectWarning, ReadbackPath=value.readbackPath, ContentOrientation=value.contentOrientation, CompositionComplete=value.compositionComplete, InternalCrop=value.internalCrop, ResizeMode=value.resizeMode, VerticalFlipApplied=value.verticalFlipApplied, ContentLeft=value.contentLeft, ContentTop=value.contentTop, ContentWidth=value.contentWidth, ContentHeight=value.contentHeight, PlayMode=value.playMode, RunInBackgroundForced=value.runInBackgroundForced };
internal static FastCaptureProvenance Convert(NativeProvenance value) => value==null ? null : new FastCaptureProvenance { CaptureApi=value.captureApi, PixelSourceVerified=value.pixelSourceVerified, OcclusionSensitive=value.occlusionSensitive, Degraded=value.degraded, DegradeReason=value.degradeReason, OriginalError=value.originalError, FallbackChain=value.fallbackChain, MatchedFullTypeName=value.matchedFullTypeName, MatchedInstanceId=value.matchedInstanceId, WindowHandle=value.windowHandle, UnityProcessId=value.unityProcessId, Foreground=value.foreground, RepaintRequestedAtUtcMs=value.repaintRequestedAtUtcMs, RepaintObservedAtUtcMs=value.repaintObservedAtUtcMs, RepaintSequence=value.repaintSequence, IncludesSceneGui=value.includesSceneGui, IncludesHandles=value.includesHandles, PixelsPerPoint=value.pixelsPerPoint, ContentRectVerified=value.contentRectVerified, CropComplete=value.cropComplete, IncludesDecorations=value.includesDecorations, GeometrySource=value.geometrySource, HostRect=Convert(value.hostRect), ContentRect=Convert(value.contentRect), CropRect=Convert(value.cropRect) };
internal static FastCaptureDepthStatistics Convert(NativeStatistics value) => value==null ? null : new FastCaptureDepthStatistics { PixelCount=value.pixelCount, ValidPixelCount=value.validPixelCount, ValidPixelRatio=value.validPixelRatio, Min=value.min, Max=value.max, Mean=value.mean };
}
}
