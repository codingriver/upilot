using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Base fixture for EditorWindow UI flow tests.
    /// </summary>
    public abstract class UPilotFlowFixture<TWindow>
        where TWindow : EditorWindow
    {

        /// <summary>
        /// Current test window.
        /// </summary>
        protected TWindow Window { get; private set; }

        /// <summary>
        /// Root visual element of the current window.
        /// </summary>
        protected VisualElement Root { get; private set; }

        /// <summary>
        /// Shared finder instance for the current test.
        /// </summary>
        protected ElementFinder Finder { get; private set; }

        /// <summary>
        /// Shared screenshot manager for the current test.
        /// </summary>
        protected ScreenshotManager Screenshot { get; private set; }

        /// <summary>
        /// Effective options for the current test.
        /// </summary>
        protected FlowRunOptions CurrentOptions { get; private set; }

        /// <summary>
        /// Current execution context when running YAML.
        /// </summary>
        protected FlowFixtureContext CurrentContext { get; private set; }

        /// <summary>
        /// Original result of the last native plan.
        /// </summary>
        protected FlowRunResult LastRunResult { get; private set; }

        /// <summary>
        /// Whether the window is ready.
        /// </summary>
        protected bool IsWindowReady { get; private set; }

        /// <summary>
        /// Last YAML source passed through the fixture.
        /// </summary>
        protected string YamlSource { get; private set; }

        /// <summary>
        /// Creates default test options.
        /// </summary>
        protected virtual FlowRunOptions CreateDefaultOptions()
        {
            return new FlowRunOptions
            {
                Headed = false,
                ReportOutputPath = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, UPilotProjectConfig.ProjectRoot),
                ScreenshotPath = "",
                ScreenshotOnFailure = true,
            };
        }

        /// <summary>
        /// Creates the host window and shared tools.
        /// </summary>
        [UnitySetUp]
        public virtual IEnumerator SetUp()
        {
            CurrentOptions = CreateDefaultOptions();
            Window = ScriptableObject.CreateInstance<TWindow>();
            if (Window == null)
            {
                throw new UPilotFlowException(ErrorCodes.FixtureWindowCreateFailed, $"测试窗口创建失败：{typeof(TWindow).Name}");
            }

            FlowFixtureWindowPlacement.ShowUtility(Window, Window.position.size);
            MethodInfo resetMethod = typeof(TWindow).GetMethod(
                "BuildUi",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                System.Type.EmptyTypes,
                null);
            resetMethod?.Invoke(Window, null);
            yield return null;

            Root = Window.rootVisualElement;
            if (Root == null)
            {
                throw new UPilotFlowException(ErrorCodes.FixtureRootMissing, $"测试窗口根节点缺失：{typeof(TWindow).Name}");
            }

            Finder = new ElementFinder();
            Screenshot = new ScreenshotManager(() => Window);
            IsWindowReady = true;
        }

        /// <summary>
        /// Cleans up the host window and shared tools.
        /// </summary>
        [UnityTearDown]
        public virtual IEnumerator TearDown()
        {
            try
            {
                CurrentContext?.Dispose();
            }
            finally
            {
                IsWindowReady = false;
                if (Window != null)
                {
                    Window.Close();
                }

                Window = null;
                Root = null;
                Finder = null;
                Screenshot = null;
                CurrentContext = null;
                LastRunResult = null;
            }

            yield return null;
        }

        /// <summary>
        /// Imports once and delegates to the original public Flow owner using this exact borrowed root.
        /// </summary>
        protected Task<FlowRunResult> ExecuteYamlStepsAsync(string yamlContent, string sourcePath = "fixture-inline.yaml")
        {
            return new FlowYamlClient().RunAsync(yamlContent, sourcePath, Root, CurrentOptions,
                context => CurrentContext = context);
        }

        /// <summary>Submit one complete native plan against this fixture's exact root.</summary>
        protected async Task<FlowRunResult> ExecutePlanAsync(FlowPlanRequest plan)
        {
            if (!IsWindowReady || Root == null)
                throw new UPilotFlowException(ErrorCodes.FixtureContextNotReady, "Fixture context is not ready.");
            LastRunResult = await FlowFixtureClient.RunAsync(Root, plan);
            return LastRunResult;
        }
    }
}
