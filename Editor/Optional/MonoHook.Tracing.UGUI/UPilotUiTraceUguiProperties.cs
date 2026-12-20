// SPDX-License-Identifier: MIT
using UnityEditor;
using UnityEngine.UI;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    internal static class UPilotUiTraceUguiProperties
    {
        static UPilotUiTraceUguiProperties()
        {
            UPilotUiTraceCatalog.Add<Image>("sprite", o => o.sprite);
            UPilotUiTraceCatalog.Add<Image>("overrideSprite", o => o.overrideSprite);
            UPilotUiTraceCatalog.Add<Graphic>("color", o => o.color);
            UPilotUiTraceCatalog.Add<Graphic>("raycastTarget", o => o.raycastTarget);
            UPilotUiTraceCatalog.Add<LayoutElement>("minWidth", o => o.minWidth);
            UPilotUiTraceCatalog.Add<LayoutElement>("minHeight", o => o.minHeight);
            UPilotUiTraceCatalog.Add<LayoutElement>("preferredWidth", o => o.preferredWidth);
            UPilotUiTraceCatalog.Add<LayoutElement>("preferredHeight", o => o.preferredHeight);
            UPilotUiTraceCatalog.Add<LayoutElement>("flexibleWidth", o => o.flexibleWidth);
            UPilotUiTraceCatalog.Add<LayoutElement>("flexibleHeight", o => o.flexibleHeight);
            UPilotUiTraceCatalog.Add<LayoutElement>("ignoreLayout", o => o.ignoreLayout);
        }
    }
}
