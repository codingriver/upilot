using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements.TestFramework;
using UnityEditor.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow
{
    public sealed class OfficialEditorWindowHostBridge : IDisposable
    {
        private EditorWindowPanelSimulator _simulator;

        public OfficialEditorWindowHostBridge(EditorWindow window)
        {
            if (window == null)
            {
                throw new ArgumentNullException(nameof(window));
            }

            if (window.rootVisualElement == null || window.rootVisualElement.panel == null)
            {
                throw new InvalidOperationException($"Window {window.GetType().Name} does not have a live UI Toolkit panel.");
            }

            Window = window;
            try
            {
                _simulator = new EditorWindowPanelSimulator(window);
                _simulator.FrameUpdate();
                FlowStepDiagnostics.Capture().Debug($"[UPilot Flow] 初始化官方测试宿主桥接 {window.GetType().Name} 成功");
            }
            catch (Exception ex)
            {
                FlowStepDiagnostics.Capture().Rethrowing(ex, "[UPilot Flow] 初始化官方测试宿主桥接失败。");
                throw;
            }
        }

        public EditorWindow Window { get; }

        public PanelSimulator Simulator => _simulator;

        public string HostDriverName => "OfficialEditorWindowPanelSimulator";

        public void Dispose()
        {
            if (_simulator == null)
            {
                return;
            }

            try
            {
                _simulator.SetWindow(null);
            }
            finally
            {
                _simulator = null;
            }
        }
    }
}
