// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.MemoryExplorer;

namespace CodingRiver.UPilot.Tests.MemoryExplorer
{
    [FlowStep("test.memory.fixture", Subtitle = "内存导入临时夹具", Description = "只写自有临时heap并临时启用内存插件；Finally恢复域内开关与删除夹具，不写用户preferences。")]
    public sealed class MemoryAcceptanceFixtureStep : FlowObjectStepBase
    {
        private const string Baseline = "memoryFixtureEnabled", DirectoryKey = "memoryFixtureDirectory";
        private Task _worker;
        private CancellationTokenSource _cancel;
        private bool _restore;
        protected override bool OwnsTransientResource => true;
        protected override string PhasePrefix => "test.memory.fixture";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Boolean("restore", false);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("path");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _restore = context.Arguments.Boolean("restore");
            _cancel = new CancellationTokenSource();
            double remaining = UPilotEditorWorkAdmission.CaptureFlowAuthorization(context.RunId, context.InstanceId).RemainingMilliseconds / 1000.0;
            var budget = new MemoryWorkBudget(Math.Min(10, remaining), _cancel.Token);
            if (_restore)
            {
                if (!context.Case.State.Contains(Baseline)) { Succeed(); return; }
                if (MemoryPluginRuntime.Busy) throw new InvalidOperationException("Memory worker/native owner is unresolved; cannot verify fixture cleanup.");
                bool enabled = context.Case.State.Get(Baseline).Boolean();
                string directory = context.Case.State.Get(DirectoryKey).String();
                string root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(directory).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(directory).StartsWith("upilot-memory-flow-", StringComparison.Ordinal))
                    throw new InvalidOperationException("Fixture cleanup path is outside its owned temporary workspace.");
                MemoryPluginRuntime.SetEnabled(enabled);
                _worker = Task.Run(() => { budget.Check(); if (Directory.Exists(directory)) Directory.Delete(directory, true); budget.Check(); }, _cancel.Token);
                return;
            }
            if (MemoryPluginRuntime.Busy || context.Case.State.Contains(Baseline)) throw new InvalidOperationException("Existing memory owner/fixture must finish first.");
            string workspace = Path.Combine(Path.GetTempPath(), "upilot-memory-flow-" + Guid.NewGuid().ToString("N"));
            context.Case.State.Set(Baseline, MemoryPluginRuntime.Enabled); context.Case.State.Set(DirectoryKey, workspace);
            MemoryPluginRuntime.SetEnabled(true);
            string path = Path.Combine(workspace, "fixture.heap"); context.PublishOutput("path", path);
            _worker = Task.Run(() => {
                budget.Check(); Directory.CreateDirectory(workspace);
                var snapshot = new PackedMemorySnapshot { virtualMachineInformation = new PackedVirtualMachineInformation {
                    pointerSize = 8, objectHeaderSize = 16, arrayHeaderSize = 32, arrayBoundsOffsetInHeader = 16, arraySizeOffsetInHeader = 24, allocationGranularity = 8, heapFormatVersion = 2019 } };
                snapshot.SaveToFile(path); budget.Check();
            }, _cancel.Token);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_worker == null || !_worker.IsCompleted) return;
            _worker.GetAwaiter().GetResult(); // verified completion; never synchronously wait for a producer.
            if (_restore) { context.Case.State.Remove(Baseline); context.Case.State.Remove(DirectoryKey); }
            Succeed();
        }
        public override void Cancel(FlowStepContext context) { _cancel?.Cancel(); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        { if (_worker != null && !_worker.IsCompleted) { _cancel?.Cancel(); return ResultJson("Running"); } return base.Cleanup(context); }
        protected override void Release(FlowCommittedPhase phase)
        { if (_worker != null && !_worker.IsCompleted) throw new InvalidOperationException("Fixture worker release is unverified."); _cancel?.Dispose(); }
    }
}
