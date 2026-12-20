using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>仅跟踪 GUI 操作自有资源；结束操作不能把未验证释放改成空闲。</summary>
    internal sealed class AuditGuiResourceState
    {
        internal bool Editing { get; private set; }
        internal bool CleanupUnverified { get; private set; }
        internal bool HasActiveWork => Editing || CleanupUnverified;

        internal void Begin()
        {
            if (HasActiveWork) throw new InvalidOperationException("GUI 操作或资源释放尚未验证结束。");
            Editing = true;
        }

        internal void End() { Editing = false; }

        // A concrete release boundary also lets isolated tests inject failure without loading or modifying a real Prefab.
        internal void Release(Action release, string assetPath)
        {
            try { release(); }
            catch (Exception exception)
            {
                CleanupUnverified = true;
                PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] GUI Prefab 释放未验证：" + assetPath, exception));
                throw;
            }
        }
    }
}
