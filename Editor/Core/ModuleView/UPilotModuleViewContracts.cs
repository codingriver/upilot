// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class ModuleInventoryTool
    {
        public string name, displayName, moduleId, moduleTitle, executionBackend, descriptionSummary;
        public string requiredEditorMode, playModePolicy;
        public string[] requirements;
        public bool fixedEnabled, registered, descriptorKnown, requiresUnityConnection, requiresWriteAccess, conditionalWriteAccess;
    }

    [Serializable]
    internal sealed class ModuleInventoryPage
    {
        public int version, total, offset, nextOffset, unregisteredDescriptorCount;
        public string revision, projectPath, serverLifecycleId, error;
        public bool unchanged;
        public long observedAt;
        public ModuleInventoryTool[] tools;
    }

    internal sealed class ModuleToolInventory
    {
        internal const int Version = 1, PageSize = 128, MaxPageBytes = 512 * 1024;
        internal readonly string Revision;
        internal readonly IReadOnlyList<ModuleInventoryTool> Tools;
        internal readonly long ObservedAt;
        internal readonly int UnregisteredDescriptorCount;

        internal ModuleToolInventory(string revision, ModuleInventoryTool[] tools, long observedAt, int unregisteredDescriptorCount)
        {
            Revision = revision;
            Tools = Array.AsReadOnly(tools);
            ObservedAt = observedAt;
            UnregisteredDescriptorCount = unregisteredDescriptorCount;
        }
    }

    // A failed or interrupted read never publishes a partially assembled inventory.
    internal sealed class ModuleInventoryRead
    {
        private readonly List<ModuleInventoryTool> _tools = new();
        private string _revision;
        private int _total, _unregistered;
        private long _observedAt;
        internal int Offset => _tools.Count;
        internal string Revision => _revision ?? "";

        internal ModuleToolInventory Accept(ModuleInventoryPage page, ModuleToolInventory previous)
        {
            var tools = page?.tools;
            if (page == null || page.version != ModuleToolInventory.Version || !string.IsNullOrEmpty(page.error) ||
                string.IsNullOrEmpty(page.revision) || page.revision.Length != 64 || page.offset != Offset ||
                page.total < 0 || page.total > 20000 || page.observedAt <= 0 ||
                tools == null || tools.Length > ModuleToolInventory.PageSize ||
                page.unregisteredDescriptorCount < 0)
                throw new InvalidOperationException("工具清单响应不完整或版本不匹配。");

            if (page.unchanged)
            {
                if (Offset != 0 || previous == null || previous.Revision != page.revision ||
                    previous.Tools.Count != page.total || tools.Length != 0 || page.nextOffset != -1 ||
                    previous.UnregisteredDescriptorCount != page.unregisteredDescriptorCount)
                    throw new InvalidOperationException("工具清单未变回执不匹配。");
                return new ModuleToolInventory(page.revision, previous.Tools.ToArray(), page.observedAt,
                    page.unregisteredDescriptorCount);
            }

            if (_revision == null)
            {
                _revision = page.revision;
                _total = page.total;
                _unregistered = page.unregisteredDescriptorCount;
                _observedAt = page.observedAt;
            }
            if (_revision != page.revision || _total != page.total || _unregistered != page.unregisteredDescriptorCount)
                throw new InvalidOperationException("工具清单在分页期间发生变化。");

            var end = Offset + tools.Length;
            if (end > _total || (end < _total && (tools.Length == 0 || page.nextOffset != end)) ||
                (end == _total && page.nextOffset != -1))
                throw new InvalidOperationException("工具清单分页范围不连续。");

            var priorName = Offset == 0 ? null : _tools[Offset - 1].name;
            foreach (var tool in tools)
            {
                if (tool == null || !tool.registered || string.IsNullOrWhiteSpace(tool.name) ||
                    string.IsNullOrWhiteSpace(tool.moduleId) ||
                    (priorName != null && string.CompareOrdinal(priorName, tool.name) >= 0))
                    throw new InvalidOperationException("工具清单包含无效、重复或未排序的条目。");
                priorName = tool.name;
            }
            _tools.AddRange(tools);
            return end == _total
                ? new ModuleToolInventory(_revision, _tools.ToArray(), _observedAt, _unregistered)
                : null;
        }
    }
}
