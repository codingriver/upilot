// SPDX-License-Identifier: MIT
using System;
using System.IO;
using CodingRiver.UPilot.UGUILayout;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    public sealed class UGUILayoutGeometryTests
    {
        private RectTransform root;
        [SetUp] public void SetUp() { root = new GameObject("UGUI geometry fixture", typeof(RectTransform)).GetComponent<RectTransform>(); root.sizeDelta = new Vector2(1000, 1000); }
        [TearDown] public void TearDown() { if (root) Object.DestroyImmediate(root.gameObject); }
        private RectTransform Rect(string name, float x, float width)
        { var value = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>(); value.SetParent(root, false); value.sizeDelta = new Vector2(width, 40); value.localPosition = new Vector3(x, 20, 7); return value; }
        [Test] public void BoundsUsesAllFourCornersUnderRotationAndNegativeScale()
        {
            var rect = Rect("rotated", 30, 80); rect.localRotation = Quaternion.Euler(0, 0, 90); rect.localScale = new Vector3(-2, 3, 1);
            var bounds = UGUILayoutGeometry.Bounds(rect, root);
            Assert.That(bounds.center.x, Is.EqualTo(30).Within(.01)); Assert.That(bounds.center.y, Is.EqualTo(20).Within(.01));
            Assert.That(bounds.width, Is.EqualTo(120).Within(.01)); Assert.That(bounds.height, Is.EqualTo(160).Within(.01));
        }
        [Test] public void AlignmentPreservesAnchorsPivotAndDepth()
        {
            var a = Rect("a", -70, 20); var b = Rect("b", 120, 60); a.anchorMin = new Vector2(.1f, .2f); a.anchorMax = new Vector2(.6f, .7f); a.pivot = new Vector2(.2f, .8f);
            var anchors = a.anchorMin; var pivot = a.pivot; var depth = a.localPosition.z;
            foreach (var pair in UGUILayoutGeometry.Align(new[] { a, b }, root, new LayoutParameters { edge = "max" })) pair.Key.localPosition += pair.Value;
            Assert.That(UGUILayoutGeometry.Bounds(a, root).xMax, Is.EqualTo(UGUILayoutGeometry.Bounds(b, root).xMax).Within(.01));
            Assert.That(a.anchorMin, Is.EqualTo(anchors)); Assert.That(a.pivot, Is.EqualTo(pivot)); Assert.That(a.localPosition.z, Is.EqualTo(depth));
        }
        [Test] public void FixedGapUsesVisualExtentsOfUnequalRectangles()
        {
            var a = Rect("a", -100, 20); var b = Rect("b", 0, 100); var c = Rect("c", 100, 50);
            foreach (var pair in UGUILayoutGeometry.Distribute(new[] { c, a, b }, root, new LayoutParameters { mode = "fixedGap", gap = 13 })) pair.Key.localPosition += pair.Value;
            Assert.That(UGUILayoutGeometry.Bounds(b, root).xMin - UGUILayoutGeometry.Bounds(a, root).xMax, Is.EqualTo(13).Within(.01));
            Assert.That(UGUILayoutGeometry.Bounds(c, root).xMin - UGUILayoutGeometry.Bounds(b, root).xMax, Is.EqualTo(13).Within(.01));
        }
        [Test] public void NegativeGapsRequireExplicitOverlapPermission()
        {
            var a = Rect("a", 0, 100); var b = Rect("b", 10, 100); var c = Rect("c", 20, 100);
            Assert.Throws<InvalidOperationException>(() => UGUILayoutGeometry.Distribute(new[] { a, b, c }, root, new LayoutParameters { mode = "gaps" }));
            Assert.DoesNotThrow(() => UGUILayoutGeometry.Distribute(new[] { a, b, c }, root, new LayoutParameters { mode = "gaps", allowOverlap = true }));
        }
        [Test] public void SingularAndOutOfPlaneReferencesAreRejected()
        {
            var rect = Rect("a", 0, 10); rect.localRotation = Quaternion.Euler(30, 0, 0);
            Assert.Throws<InvalidOperationException>(() => UGUILayoutGeometry.Bounds(rect, root));
            rect.localRotation = Quaternion.identity; root.localScale = new Vector3(0, 1, 1);
            Assert.Throws<InvalidOperationException>(() => UGUILayoutGeometry.Bounds(rect, root));
        }
        [Test] public void TwoObjectCenterDistributionIsAnExplicitNoOp()
        {
            var a = Rect("a", 3, 20); var b = Rect("b", 7, 30);
            foreach (var value in UGUILayoutGeometry.Distribute(new[] { a, b }, root, new LayoutParameters()).Values) Assert.That(value, Is.EqualTo(Vector3.zero));
        }
        [Test] public void ImageHeaderRequiresFullPngSignatureAndBoundedDimensions()
        {
            var bytes = new byte[33]; var signature = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }; Array.Copy(signature, bytes, 8);
            bytes[11] = 13; bytes[12] = 73; bytes[13] = 72; bytes[14] = 68; bytes[15] = 82; bytes[18] = 16; bytes[22] = 16;
            Assert.That(UGUILayoutRuntime.ImageDimensions(bytes), Is.EqualTo((4096, 4096)));
            bytes[4] = 0; Assert.Throws<InvalidDataException>(() => UGUILayoutRuntime.ImageDimensions(bytes));
            bytes[4] = 13; bytes[18] = 17; Assert.Throws<InvalidDataException>(() => UGUILayoutRuntime.ImageDimensions(bytes));
        }
        [Test] public void DestroyedEphemeralIdentityDoesNotResolveToReplacement()
        {
            var first = Rect("same", 0, 10); string id = UGUILayoutIdentity.Id(first); Object.DestroyImmediate(first.gameObject);
            var second = Rect("same", 0, 10); Assert.That(UGUILayoutIdentity.Resolve(id), Is.Null); Assert.That(UGUILayoutIdentity.Id(second), Is.Not.EqualTo(id));
        }
    }
}
