// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot
{
    internal enum ModuleViewFilter { All, Enabled, Disabled, Restricted, Unknown }

    internal sealed class ModuleViewRow
    {
        internal readonly string Key, Title, Status, Description, Tooltip, McpName;
        internal readonly ModuleViewFilter Filter;
        internal readonly IReadOnlyList<ModuleViewRow> Children;

        internal ModuleViewRow(string key, string title, string status, string description, string tooltip,
            ModuleViewFilter filter, string mcpName = "", ModuleViewRow[] children = null)
        {
            Key = key; Title = title; Status = status; Description = description; Tooltip = tooltip;
            Filter = filter; McpName = mcpName;
            Children = Array.AsReadOnly(children ?? Array.Empty<ModuleViewRow>());
        }

        internal bool Matches(string query) => string.IsNullOrEmpty(query) ||
            Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            McpName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal sealed class ModuleViewSnapshot
    {
        internal readonly IReadOnlyList<ModuleViewRow> Modules;
        internal readonly string Notice;
        internal readonly int? ToolCount;
        internal readonly long ObservedAt;
        internal ModuleViewSnapshot(ModuleViewRow[] modules, string notice, int? toolCount, long observedAt)
        {
            Modules = Array.AsReadOnly(modules);
            Notice = notice; ToolCount = toolCount; ObservedAt = observedAt;
        }
    }

    // Window scoped. The Bridge and existing module owners supply facts; this service has no admission authority.
    internal sealed class UPilotModuleViewService : IDisposable
    {
        private static readonly (string id, string title)[] LocalExtensions = {
            ("assetprobe", "AssetProbe 资源工作台"), ("memory-explorer", "Memory Explorer 内存分析"),
            ("ugui-layout", "UGUI Layout 布局工作台"), ("rendering-diagnostics", "Rendering Diagnostics 渲染诊断"),
        };

        private ModuleToolInventory _inventory;
        private Task<ModuleToolInventory> _reading;
        private CancellationTokenSource _readCancellation;
        private long _readEpoch, _inventoryEpoch;
        private (long connectionEpoch, int protocol) _connection;
        private double _nextRead;
        private string _readError;
        private bool _active;
        internal ModuleViewSnapshot Snapshot { get; private set; }

        internal void RequestRefresh() => _nextRead = 0;

        internal void Tick(UPilotBridge bridge, bool visible, double now)
        {
            if (!visible)
            {
                if (_active) Pause();
                return;
            }
            _active = true;
            var connection = bridge.ReadModuleViewConnection();
            bool changed = _connection != connection;
            if (changed)
            {
                _connection = connection;
                _readCancellation?.Cancel();
                _readError = null;
                RequestRefresh();
            }

            if (_reading?.IsCompleted == true)
            {
                if (_reading.Status == TaskStatus.RanToCompletion && _readEpoch == connection.connectionEpoch)
                {
                    _inventory = _reading.Result;
                    _inventoryEpoch = _readEpoch;
                    _readError = null;
                }
                else if (_readEpoch == connection.connectionEpoch)
                {
                    _readError = _reading.IsCanceled ? "工具清单读取已超时。" :
                        _reading.Exception?.GetBaseException().Message ?? "工具清单读取失败。";
                }
                _ = _reading.Exception; // Observe faults from a superseded connection too.
                _reading = null;
                _readCancellation?.Dispose();
                _readCancellation = null;
                changed = true;
            }

            bool observe = now >= _nextRead;
            if (observe)
            {
                _nextRead = now + 2;
                if (_reading == null && connection.connectionEpoch != 0 &&
                    connection.protocol == ModuleToolInventory.Version)
                {
                    _readCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    _readEpoch = connection.connectionEpoch;
                    _reading = bridge.ReadModuleInventoryAsync(_readEpoch, _inventory, _readCancellation.Token);
                }
            }

            if (changed || observe || Snapshot == null)
            {
                bool historical = _inventory != null &&
                    (_inventoryEpoch != connection.connectionEpoch || connection.protocol != ModuleToolInventory.Version || _readError != null);
                var notice = ConnectionNotice(connection.connectionEpoch, connection.protocol, historical, _inventory != null, _readError);
                var local = LocalExtensions.ToDictionary(item => item.id, item => UPilotEditorExtensions.Observe(item.id));
                Snapshot = BuildSnapshot(_inventory, historical, notice, local, UPilotPlayModeCompilePolicy.CurrentMode,
                    ObserveFlowProviders());
            }
        }

        private static string ConnectionNotice(long epoch, int protocol, bool historical, bool hasInventory, string readError)
        {
            string notice = epoch == 0 ? "Server 未就绪，实时工具状态未知。" :
                protocol != ModuleToolInventory.Version ? "当前 Server 不支持此版本的能力视图。" :
                readError ?? (hasInventory ? "" : "正在读取 MCP 工具清单…");
            if (historical && notice.Length == 0) notice = "正在核对新连接的工具清单。";
            return historical ? notice + " 工具清单为上次完整结果。" : notice;
        }

        private static string ObserveFlowProviders()
        {
            try
            {
                return string.Join("\n", FlowEditorModules.Current.ObserveProviderCapabilities().Select(provider =>
                    provider.provider + "：" + (!provider.dependenciesPresent ? "缺少依赖" :
                        !provider.supported ? "版本不支持" : !provider.compiled ? "未编译" : "已编译") +
                    (string.IsNullOrEmpty(provider.requirement) ? "" : " · " + provider.requirement)));
            }
            catch (Exception) { return "Flow Provider 状态未知。"; }
        }

        internal static ModuleViewSnapshot BuildSnapshot(ModuleToolInventory inventory, bool historical, string notice,
            IReadOnlyDictionary<string, EditorExtensionSnapshot> local, string editorMode, string flowProviders)
        {
            var toolGroups = (inventory?.Tools ?? Array.Empty<ModuleInventoryTool>())
                .ToLookup(tool => tool.moduleId, StringComparer.Ordinal);
            var moduleIds = LocalExtensions.Select(item => item.id).Append("flow")
                .Concat(toolGroups.Select(group => group.Key)).Distinct(StringComparer.Ordinal);
            var modules = new List<ModuleViewRow>();
            foreach (var id in moduleIds)
            {
                var first = toolGroups[id].FirstOrDefault();
                var localTitle = LocalExtensions.FirstOrDefault(item => item.id == id).title;
                var title = first?.moduleTitle ?? localTitle ?? "Flow 自动化";
                local.TryGetValue(id, out var extension);
                var (filter, status) = ModuleStatus(extension, id == "flow" || (first?.fixedEnabled == true && !historical));
                var toolRows = toolGroups[id].Select(tool => ToolRow(tool, filter, historical, editorMode)).ToArray();
                var details = new List<string>();
                if (extension == null && (id == "flow" || first?.fixedEnabled == true)) details.Add("固定启用");
                if (!string.IsNullOrEmpty(extension?.StatusText)) details.Add(extension.StatusText);
                if (id == "flow" && !string.IsNullOrEmpty(flowProviders)) details.Add(flowProviders);
                string description = string.Join("\n", details);
                string count = inventory == null ? "工具未获取" : $"{toolRows.Length} 个工具";
                modules.Add(new ModuleViewRow("module:" + id, title, status, description,
                    $"模块 ID：{id}\n{status} · {count}\n{description}".TrimEnd(), filter, children: toolRows));
            }

            var extra = inventory?.UnregisteredDescriptorCount ?? 0;
            if (extra > 0)
                notice = (notice + $" 有 {extra} 项补充声明未在 Server 正式注册。").Trim();
            return new ModuleViewSnapshot(modules.OrderBy(module => module.Title, StringComparer.Ordinal).ToArray(),
                notice, inventory?.Tools.Count, inventory?.ObservedAt ?? 0);
        }

        private static (ModuleViewFilter, string) ModuleStatus(EditorExtensionSnapshot state, bool fixedEnabled)
        {
            if (state == null)
                return fixedEnabled ? (ModuleViewFilter.Enabled, "已启用") : (ModuleViewFilter.Unknown, "状态未知");
            if (!state.Known) return (ModuleViewFilter.Unknown, "状态未知");
            if (!state.Available)
                return state.Enabled ? (ModuleViewFilter.Restricted, "已启用 · 条件受限") : (ModuleViewFilter.Restricted, "未加载");
            if (!state.Enabled) return (ModuleViewFilter.Disabled, "未启用");
            return state.HasActiveWork || state.CleanupPending
                ? (ModuleViewFilter.Enabled, "已启用 · 忙碌") : (ModuleViewFilter.Enabled, "已启用");
        }

        private static ModuleViewRow ToolRow(ModuleInventoryTool tool, ModuleViewFilter moduleState, bool historical, string mode)
        {
            var title = string.IsNullOrWhiteSpace(tool.displayName) ? tool.name : tool.displayName;
            var reasons = new List<string>();
            if (!tool.descriptorKnown) reasons.Add("声明信息不完整");
            if (tool.requiresUnityConnection) reasons.Add("需要 Unity 连接");
            if (tool.requiredEditorMode == "edit" || tool.playModePolicy == "blocked") reasons.Add("需要 EditMode");
            if (tool.requiredEditorMode == "play") reasons.Add("需要 PlayMode");
            if (tool.requiresWriteAccess || tool.conditionalWriteAccess)
                reasons.Add(tool.conditionalWriteAccess ? "部分操作需要项目写入授权" : "需要项目写入授权");
            if (tool.requirements != null) reasons.AddRange(tool.requirements);

            bool play = mode == "play" || mode == "pause";
            bool modeRestricted = play && (tool.requiredEditorMode == "edit" || tool.playModePolicy == "blocked") ||
                                  mode == "edit" && tool.requiredEditorMode == "play";
            string status = historical ? "已注册 · 历史" : !tool.descriptorKnown ? "声明不完整" :
                moduleState == ModuleViewFilter.Disabled ? "模块未启用" :
                moduleState == ModuleViewFilter.Restricted || modeRestricted ? "条件受限" : "已注册";
            var filter = historical || !tool.descriptorKnown ? ModuleViewFilter.Unknown :
                modeRestricted ? ModuleViewFilter.Restricted : moduleState;
            string backend = tool.executionBackend switch {
                "unity" => "Unity", "server" => "Server / Python", "serverAndUnity" => "Server + Unity", _ => "未标注",
            };
            string description = string.Join("\n", new[] { tool.descriptionSummary, "执行条件需在调用时核验。" }
                .Concat(reasons).Where(value => !string.IsNullOrWhiteSpace(value)));
            return new ModuleViewRow("tool:" + tool.name, title, status, description,
                $"MCP 名称：{tool.name}\n执行端：{backend}\n{status}\n{description}", filter, mcpName: tool.name);
        }

        private void Pause()
        {
            _active = false;
            _readCancellation?.Cancel();
            RequestRefresh();
        }

        public void Dispose()
        {
            Pause();
            _readCancellation?.Dispose();
            if (_reading != null)
                _ = _reading.ContinueWith(task => { _ = task.Exception; }, TaskScheduler.Default);
        }
    }
}
