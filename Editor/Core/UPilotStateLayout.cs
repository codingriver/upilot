using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // The editor owns these stores. Take over each complete store before its
    // original reader checks process, operation and service-lifetime identity.
    [InitializeOnLoad]
    internal static class UPilotStateLayout
    {
        private static readonly Dictionary<string, Exception> Failures = new Dictionary<string, Exception>();
        private static readonly string Project = UPilotProjectConfig.ProjectRoot;

        private static readonly string[] Stores = {
            UPilotOutputPaths.CompileState, UPilotOutputPaths.PlayModeState, UPilotOutputPaths.StartupState,
            UPilotOutputPaths.MaintenanceState, UPilotOutputPaths.RestartState, UPilotOutputPaths.RestartHistoryState,
            UPilotOutputPaths.TestState, UPilotOutputPaths.SnapshotState, UPilotOutputPaths.UpdateState,
            UPilotOutputPaths.TracerState + "/" + UPilotOutputPaths.Files.TraceReceipt
        };

        static UPilotStateLayout()
        {
            if (!UPilotEditorProcess.IsMainEditorProcess()) return;
            foreach (string store in Stores)
            {
                try { Adopt(Project, store); }
                catch (Exception error)
                {
                    Failures.Add(store, error);
                    Logger.LogException(new IOException("Cannot adopt UPilot store " + store, error));
                }
            }
        }

        internal static string PathFor(string store)
        {
            if (Failures.TryGetValue(store, out var error))
                throw new IOException("UPilot state migration is incomplete for " + store, error);
            return UPilotOutputPaths.Resolve(store, Project);
        }

        internal static void Adopt(string project, string store)
        {
            if (Array.IndexOf(Stores, store) < 0)
                throw new ArgumentException("Unknown Unity state store", nameof(store));
            string suffix = store.Substring(UPilotOutputPaths.State.Length + 1);
            string source = UPilotOutputPaths.Resolve(Path.Combine(UPilotOutputPaths.LegacyState, suffix), project);
            string target = UPilotOutputPaths.Resolve(store, project);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(source); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }

            UPilotOutputRetention.RequireSafePath(source);
            UPilotOutputRetention.RequireSafePath(target);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            bool expectedDirectory = store == UPilotOutputPaths.TestState || store == UPilotOutputPaths.SnapshotState ||
                                     store == UPilotOutputPaths.UpdateState;
            if (directory != expectedDirectory) throw new IOException("Unexpected state store type: " + source);
            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("Both state locations exist: " + source + " and " + target);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            // A same-volume rename preserves bytes, active pointers, and a single
            // location even if the editor exits between two store migrations.
            if (directory) Directory.Move(source, target);
            else File.Move(source, target);
        }
    }
}
