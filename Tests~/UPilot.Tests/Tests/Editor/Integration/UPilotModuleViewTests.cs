// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotModuleViewTests
    {
        private static readonly string Revision = new('a', 64);

        [Test]
        public void CompleteInventoryCanExceedTheExistingDiscoveryLimit()
        {
            var read = new ModuleInventoryRead();
            Assert.That(read.Accept(Page(0, 128, 257, 128), null), Is.Null);
            Assert.That(read.Accept(Page(128, 128, 257, 256), null), Is.Null);
            var result = read.Accept(Page(256, 1, 257, -1), null);
            Assert.That(result.Tools.Select(row => row.name),
                Is.EqualTo(Enumerable.Range(0, 257).Select(index => $"tool_{index:D4}")));
            var unchanged = Page(0, 0, 257, -1);
            unchanged.unchanged = true;
            unchanged.observedAt = 200;
            var reused = new ModuleInventoryRead().Accept(unchanged, result);
            Assert.That(reused.ObservedAt, Is.EqualTo(200));
            Assert.That(reused.Tools, Is.EqualTo(result.Tools));
        }

        [Test]
        public void InterruptedOrMismatchedPagesCannotBecomeAnInventory()
        {
            var read = new ModuleInventoryRead();
            Assert.That(read.Accept(Page(0, 1, 2, 1), null), Is.Null);
            var final = Page(1, 1, 2, -1);
            final.revision = new string('b', 64);
            Assert.Throws<InvalidOperationException>(() => read.Accept(final, null));
            final.revision = Revision;
            final.tools[0].name = "tool_0000";
            Assert.Throws<InvalidOperationException>(() => read.Accept(final, null));
            final.tools[0].name = "tool_0001";
            Assert.That(read.Accept(final, null).Tools.Count, Is.EqualTo(2));
            Assert.That(UPilotBridge.SameModuleInventoryProject(@"F:\workspace\first", "F:/workspace/other"), Is.False);
            Assert.That(UPilotBridge.SameModuleInventoryProject(@"F:\workspace\first", "F:/workspace/first/"), Is.True);
        }

        [Test]
        public void LocalDisabledModuleAndPythonToolKeepIndependentFactsAndTooltip()
        {
            var scan = new ModuleInventoryTool {
                name = "unity_assetprobe_scan", moduleId = "assetprobe", moduleTitle = "资源工作台",
                registered = true, descriptorKnown = true, executionBackend = "unity",
            };
            var analyze = new ModuleInventoryTool {
                name = "unity_script_analyze", displayName = "分析 C# 脚本", moduleId = "analysis",
                moduleTitle = "项目与脚本分析", fixedEnabled = true, descriptorKnown = true, registered = true,
                executionBackend = "server", requiresUnityConnection = true, descriptionSummary = "读取项目脚本",
            };
            var inventory = new ModuleToolInventory(Revision, new[] {scan, analyze}, 100, 0);
            var local = new Dictionary<string, EditorExtensionSnapshot> {
                ["assetprobe"] = new("assetprobe", true, true, false, false, false, false),
            };
            var snapshot = UPilotModuleViewService.BuildSnapshot(inventory, false, "", local, "edit", "");
            var disabled = snapshot.Modules.Single(row => row.Key == "module:assetprobe");
            Assert.That(disabled.Status, Is.EqualTo("未启用"));
            Assert.That(disabled.Children.Single().Status, Is.EqualTo("模块未启用"));
            var tool = snapshot.Modules.Single(row => row.Key == "module:analysis").Children.Single();
            Assert.That(tool.Title, Is.EqualTo("分析 C# 脚本"));
            Assert.That(tool.Status, Is.EqualTo("已注册"));
            Assert.That(tool.Matches("unity_script_analyze"), Is.True);
            Assert.That(tool.Tooltip, Does.Contain("MCP 名称：unity_script_analyze").And.Contain("执行端：Server / Python"));
            Assert.That(tool.Description, Does.Not.Contain("Server / Python"));

            var tree = new UPilotModuleTreeView();
            tree.Synchronize(snapshot, "unity_script_analyze", ModuleViewFilter.All);
            Assert.That(tree.GetRows(), Has.Count.EqualTo(2));
            Assert.That(tree.GetRows()[1].displayName, Is.EqualTo("分析 C# 脚本"));
        }

        [Test]
        public void ADisconnectedViewKeepsHistoryAndAnInitialViewHasUnknownCount()
        {
            var local = new Dictionary<string, EditorExtensionSnapshot>();
            var initial = UPilotModuleViewService.BuildSnapshot(null, false, "", local, "unknown", "");
            Assert.That(initial.ToolCount, Is.Null);
            Assert.That(initial.Modules, Is.Not.Empty);
            var inventory = new ModuleInventoryRead().Accept(Page(0, 1, 1, -1), null);
            var history = UPilotModuleViewService.BuildSnapshot(inventory, true, "历史", local, "edit", "");
            Assert.That(history.Modules.SelectMany(row => row.Children).Single().Status, Is.EqualTo("已注册 · 历史"));
            Assert.That(history.Modules.Single(row => row.Key == "module:flow").Status, Is.EqualTo("已启用"));
        }

        private static ModuleInventoryPage Page(int offset, int count, int total, int nextOffset) => new() {
            version = 1, revision = Revision, observedAt = 100, total = total, offset = offset, nextOffset = nextOffset,
            tools = Enumerable.Range(offset, count).Select(index => new ModuleInventoryTool {
                name = $"tool_{index:D4}", moduleId = "test-module", moduleTitle = "模块", registered = true,
            }).ToArray(),
        };
    }
}
