// SPDX-License-Identifier: MIT
using CodingRiver.UPilot.UGUILayout;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    public sealed class UGUILayoutWireTests
    {
        [Test] public void EveryRouteResultFamilyPreservesConcretePayloadFields()
        {
            Require(new LayoutCatalog { enabled = true, reason = "catalog-marker" }, "catalog-marker");
            Require(new LayoutInspection { objects = new[] { new LayoutObjectInfo { id = "inspection-marker" } } }, "inspection-marker");
            Require(new LayoutPlanView { planId = "preview-marker", token = "token" }, "preview-marker");
            Require(new LayoutResult { requestId = "apply-marker", status = "completed" }, "apply-marker");
            Require(new LayoutDocuments { documents = new[] { new LayoutDocument { documentId = "document-marker" } } }, "document-marker");
            Require(new LayoutReferences { references = new[] { new LayoutReference { id = "reference-marker" } } }, "reference-marker");
            Require(new UGUILayoutRuntimePatch { patchId = "runtime-marker" }, "runtime-marker");
            Require(new LayoutCaptureResult { requestId = "capture-marker", terminal = true, nativeCleanup = "verified" }, "capture-marker");
        }
        private static void Require<T>(T value, string marker)
        {
            string json = JsonUtility.ToJson(new ResultMessage<T> { payload = value });
            StringAssert.Contains(marker, json); StringAssert.DoesNotContain("\"payload\":{}", json);
        }
    }
}
