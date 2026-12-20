// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEditor;

namespace CodingRiver.UPilot
{
    /// <summary>Built-in Editor feature composition. It does not own service lifecycle or task state.</summary>
    public interface IUPilotEditorExtension
    {
        string Id { get; }
        EditorExtensionSnapshot Observe();
        void SetEnabled(bool enabled);
        void Open();
        void Shutdown();
    }

    /// <summary>Detached, read-only facts from the feature's existing work/resource owner.</summary>
    public sealed class EditorExtensionSnapshot
    {
        public readonly string Id, OwnerId, StatusText;
        public readonly bool Known, Available, Enabled, HasActiveWork, HoldsUnityResources, CleanupPending;

        public EditorExtensionSnapshot(string id, bool known, bool available, bool enabled,
            bool hasActiveWork, bool holdsUnityResources, bool cleanupPending, string ownerId = "", string statusText = "")
        {
            Id = id ?? ""; Known = known; Available = available; Enabled = enabled;
            HasActiveWork = hasActiveWork; HoldsUnityResources = holdsUnityResources; CleanupPending = cleanupPending;
            OwnerId = ownerId ?? ""; StatusText = statusText ?? "";
        }

        public bool BlocksNewWork => !Known || HasActiveWork || HoldsUnityResources || CleanupPending;
    }

    [InitializeOnLoad]
    public static class UPilotEditorExtensions
    {
        private sealed class Entry
        {
            internal readonly string Id;
            internal readonly IUPilotEditorExtension Extension;
            internal bool ApplyFailed, ObservationFailed;
            internal Entry(string id, IUPilotEditorExtension extension) { Id = id; Extension = extension; }
        }

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        static UPilotEditorExtensions() { }

        internal static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThread)
                throw new InvalidOperationException("EDITOR_EXTENSION_MAIN_THREAD_REQUIRED");
        }

        /// <summary>Explicit registration only. No discovery scan, filesystem read or service start.</summary>
        public static IDisposable Register(IUPilotEditorExtension extension)
        {
            RequireMainThread();
            if (extension == null) throw new ArgumentNullException(nameof(extension));
            var id = extension.Id;
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("An extension ID is required.", nameof(extension));
            if (Entries.ContainsKey(id)) throw new InvalidOperationException("EDITOR_EXTENSION_DUPLICATE: " + id);
            var entry = new Entry(id, extension);
            Entries.Add(id, entry);
            Apply(entry, UPilotUserPreferences.Current);
            return new Registration(entry);
        }

        public static EditorExtensionSnapshot Observe(string id)
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThread)
                return Unknown(id, "插件活动必须在 Unity 主线程观察。");
            if (id == null || !Entries.TryGetValue(id, out var entry))
                return new EditorExtensionSnapshot(id, true, false, false, false, false, false,
                    statusText: "模块未加载或已从编译中排除。");
            try
            {
                var snapshot = entry.Extension.Observe();
                if (snapshot == null || snapshot.Id != entry.Id)
                    throw new InvalidOperationException("EDITOR_EXTENSION_SNAPSHOT_INVALID: " + entry.Id);
                if (entry.ObservationFailed)
                {
                    entry.ObservationFailed = false;
                    Logger.CloseDiagnostics("editor-extension-observe|" + entry.Id);
                }
                return entry.ApplyFailed ? Unknown(id, "已保存设置，但插件应用失败；活动与清理状态未确认，详见 Console。") : snapshot;
            }
            catch (Exception error)
            {
                entry.ObservationFailed = true;
                Logger.ReportFailure("EditorExtension", "观察内置插件失败：" + entry.Id, error,
                    "editor-extension-observe|" + entry.Id);
                return Unknown(id, "插件活动与清理状态未确认，详见 Console。");
            }
        }

        private static EditorExtensionSnapshot Unknown(string id, string reason) =>
            new EditorExtensionSnapshot(id, false, false, false, false, false, true, statusText: reason);

        public static bool TryGetBlockingWork(out string reason)
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThread)
            { reason = "editor-extension:main-thread-observation-required"; return true; }
            foreach (var id in Entries.Keys.ToArray())
            {
                var snapshot = Observe(id);
                if (!snapshot.BlocksNewWork) continue;
                reason = "editor-extension:" + id + ":" + (snapshot.Known ? snapshot.OwnerId : "unknown") + "; " + snapshot.StatusText;
                return true;
            }
            reason = "";
            return false;
        }

        internal static void RequireNoBlockingWork(string operation)
        {
            RequireMainThread();
            if (TryGetBlockingWork(out var reason))
                throw new InvalidOperationException("EDITOR_EXTENSION_BUSY: " + operation + "; " + reason);
        }

        public static void Open(string id)
        {
            RequireMainThread();
            var snapshot = Observe(id);
            if (!snapshot.Known || !snapshot.Available || !snapshot.Enabled || snapshot.CleanupPending) return;
            try { Entries[id].Extension.Open(); }
            catch (Exception error)
            { Logger.ReportFailure("EditorExtension", "打开内置插件失败：" + id, error, "editor-extension-open|" + id, terminal: true); }
        }

        internal static void ApplySavedPreferences(UPilotUserPreferences.Snapshot preferences)
        {
            RequireMainThread();
            foreach (var entry in Entries.Values.ToArray()) Apply(entry, preferences);
        }

        private static void Apply(Entry entry, UPilotUserPreferences.Snapshot preferences)
        {
            try
            {
                // New registrations default off until their explicit setting is part of the save contract.
                bool enabled = entry.Id switch {
                    "assetprobe" => preferences.AssetProbeEnabled,
                    "memory-explorer" => preferences.MemoryExplorerEnabled,
                    "ugui-layout" => preferences.UGUILayoutEnabled,
                    "rendering-diagnostics" => preferences.RenderingDiagnosticsEnabled,
                    _ => false
                };
                entry.Extension.SetEnabled(enabled);
                if (entry.ApplyFailed) Logger.CloseDiagnostics("editor-extension-apply|" + entry.Id);
                entry.ApplyFailed = false;
            }
            catch (Exception error)
            {
                entry.ApplyFailed = true;
                Logger.ReportFailure("EditorExtension", "应用内置插件已保存设置失败：" + entry.Id, error,
                    "editor-extension-apply|" + entry.Id);
            }
        }

        internal static void ShutdownAll()
        {
            RequireMainThread();
            foreach (var entry in Entries.Values.ToArray()) Shutdown(entry);
        }

        private static bool Shutdown(Entry entry)
        {
            try { entry.Extension.Shutdown(); return true; }
            catch (Exception error)
            {
                entry.ApplyFailed = true;
                Logger.ReportFailure("EditorExtension", "关闭内置插件失败，保留资源占用：" + entry.Id, error,
                    "editor-extension-shutdown|" + entry.Id, terminal: true);
                return false;
            }
        }

        private sealed class Registration : IDisposable
        {
            private Entry _entry;
            internal Registration(Entry entry) { _entry = entry; }
            public void Dispose()
            {
                RequireMainThread();
                var entry = _entry;
                if (entry == null) return;
                // Keep the observer registered until the original owner confirms release. No timeout or replay loop.
                if (!Shutdown(entry) || Observe(entry.Id).BlocksNewWork) return;
                Entries.Remove(entry.Id);
                _entry = null;
            }
        }
    }
}
