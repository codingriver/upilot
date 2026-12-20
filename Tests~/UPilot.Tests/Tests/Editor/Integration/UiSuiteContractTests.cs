using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
using UnityEditor;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UiSuiteContractTests
    {
        private const string Root = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/";
        private static XElement Read(string path) =>
            FlowJsonCodec.ParseObject(File.ReadAllText(FlowSourcePaths.Capture().Resolve(path)));

        private static IEnumerable<XElement> Actions(XElement plan)
        {
            foreach (var node in plan.Descendants().Where(x => x.Element("kind") != null))
            {
                if ((string)node.Element("kind") == "Action") yield return node;
                if ((string)node.Element("kind") != "StepGroup") continue;
                var path = (string)node.Element("path");
                StringAssert.StartsWith(Root + "StepGroups/", path);
                foreach (var action in Actions(Read(path))) yield return action;
            }
        }

        private static string[] DeclaredSteps() => TypeCache.GetTypesWithAttribute<FlowStepAttribute>()
            .Select(type => type.GetCustomAttribute<FlowStepAttribute>().Id).ToArray();

        [Test]
        public void UiSuitesUseProductionStepsAndCoverCompiledActions()
        {
            var used = new HashSet<string>();
            var declared = DeclaredSteps();
            var menus = new[] { "menu_item", "assert_menu_item", "assert_menu_item_disabled", "open_context_menu",
                "open_popup_menu", "select_context_menu_item", "select_popup_menu_item" }.Select(id => "upilot.flow.ui." + id).ToArray();
            var fixtures = new[] { "upilot.acceptance.editor_fixture_target", "acceptance.fast_capture_flow_edges", "sample.flow.custom_login" };
            foreach (string folder in new[] { "UGUI", "UIToolkit" })
            {
                var dir = FlowSourcePaths.Capture().Resolve(Root + "Suites/" + folder);
                foreach (string file in Directory.GetFiles(dir, "*.flow.json"))
                {
                    var plan = FlowJsonCodec.ParseObject(File.ReadAllText(file));
                    Assert.AreEqual(folder == "UGUI" ? "UGUI" : "UI Toolkit", (string)plan.Element("suite").Element("group"));
                    foreach (var action in Actions(plan))
                    {
                        string id = (string)action.Element("stepId");
                        if (fixtures.Contains(id))
                        {
                            Assert.AreEqual("UIToolkit-Editor", (string)plan.Element("name"));
                            continue;
                        }
                        StringAssert.StartsWith("upilot.", id);
                        Assert.False(id.StartsWith("upilot.acceptance.") || id.StartsWith("upilot.test."), id);
                        if (!menus.Contains(id) && !id.StartsWith("upilot.ugui.")) CollectionAssert.Contains(declared, id);
                        if (id == "upilot.method_call")
                            CollectionAssert.Contains(new[] { "Open", "OpenAmbiguous", "PrepareScenario", "Release", "VerifyRelease", "CardIds", "Close" },
                                (string)action.Element("arguments").Element("methodName"));
                        used.Add(id);
                    }
                }
            }
            var required = declared.Where(id => id.StartsWith("upilot.ugui.") || id.StartsWith("upilot.runtime_ui_"));
            CollectionAssert.IsSubsetOf(required.ToArray(), used);
        }

        [Test]
        public void ConsolidatedImguiSuiteCoversEveryCompiledImguiStepWithOneExplicitFocus()
        {
            const string prefix = "upilot.flow.ui.imgui_";
            var plan = Read(Root + "Suites/IMGUI/IMGUI-Editor.flow.json");
            var rows = plan.Element("suite").Element("items").Elements().ToArray();
            Assert.That(rows.Select(row => (string)row.Element("selectionId")),
                Is.EqualTo(new[] { "save/default", "form/default", "pointer/default", "keyboard/default" }));
            Assert.That(rows.Where(row => (int?)row.Element("tier") >= FlowSuiteSource.RegressionTier)
                .Select(row => (string)row.Element("caseId")), Is.EqualTo(new[] { "save", "form" }));
            var actions = Actions(plan).ToArray();
            var demo = plan.Element("fixtureGroups").Elements().Single();
            CollectionAssert.AreEqual(new[] { "form/default", "pointer/default", "keyboard/default" },
                demo.Element("selectionIds").Elements().Select(id => id.Value));
            foreach (var item in plan.Element("caseDefinitions").Elements().Where(c => (string)c.Element("caseId") != "save"))
                Assert.That((string)Actions(item).First().Element("stepId"), Is.EqualTo("acceptance.imgui_prepare_demo"));
            var steps = actions.Select(action => (string)action.Element("stepId")).ToArray();
            var imguiSteps = DeclaredSteps().Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            Assert.That(imguiSteps, Has.Length.EqualTo(15));
            CollectionAssert.AreEquivalent(imguiSteps, steps.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).Distinct());
            Assert.That(steps.Count(id => id == prefix + "focus"), Is.EqualTo(1));
            Assert.That(steps, Does.Not.Contain("upilot.ensure_focus"));
            var popupModes = actions.Where(a => (string)a.Element("stepId") == prefix + "select_option")
                .Select(a => (string)a.Element("arguments").Element("parameters").Element("field_name")).ToArray();
            CollectionAssert.AreEqual(new[] { null, "_qualityIndex" }, popupModes);
            var selectors = actions.Where(a => ((string)a.Element("stepId")).StartsWith(prefix, StringComparison.Ordinal))
                .Select(a => (string)a.Element("arguments").Element("parameters").Element("selector"));
            foreach (string selector in new[] { "gui(focused)", "gui(toggle, index=0)", "gui(slider, index=0)", "gui(textarea, index=0)" })
                CollectionAssert.Contains(selectors, selector);
        }

        [Test]
        public void ConsolidatedEditorSuiteHasOneCatalogAndAllSelections()
        {
            var plan = Read(Root + "Suites/UIToolkit/UIToolkit-Editor.flow.json");
            var rows = plan.Element("suite").Element("items").Elements().ToArray();
            var cases = plan.Element("caseDefinitions").Elements().ToArray();
            var daily = new[] { "form", "fields", "pointer", "cross-window", "fixture" };
            var targeted = new[] { "ensure-focus-toolkit", "menus-commands", "official-input", "failure-snapshot" };
            Assert.That(rows.Select(row => (string)row.Element("selectionId")),
                Is.EqualTo(daily.Concat(targeted).Select(id => id + "/default")));
            Assert.That(rows.Select(row => (string)row.Element("caseId")), Is.EquivalentTo(cases.Select(item => (string)item.Element("caseId"))));
            Assert.That(rows.Where(row => (int?)row.Element("tier") >= FlowSuiteSource.RegressionTier)
                .Select(row => (string)row.Element("caseId")), Is.EqualTo(daily));
            var ordinary = plan.Element("fixtureGroups").Elements().Single(group => (string)group.Element("groupId") == "editor-window");
            CollectionAssert.AreEqual(daily.Append("ensure-focus-toolkit").Select(id => id + "/default"),
                ordinary.Element("selectionIds").Elements().Select(id => id.Value));
            var actions = Actions(plan).ToArray();
            var focus = actions.Where(a => (string)a.Element("stepId") is "upilot.ensure_focus" or "upilot.flow.ui.focus");
            Assert.That(focus.Select(a => (string)a.Element("nodeId")),
                Is.EqualTo(new[] { "ensure-focus-toolkit/06-toolkit-focus-default" }));
            var hostFocus = (from fixture in plan.Element("fixtureGroups").Elements()
                from action in fixture.Element("lifecyclePolicy").Element("acquire").Elements()
                where (string)action.Element("operation") == "Focus"
                select (fixture, action)).ToArray();
            Assert.That(hostFocus, Has.Length.EqualTo(1));
            Assert.That((string)hostFocus[0].action.Element("resource"), Is.EqualTo("Host"));
            Assert.That(hostFocus[0].fixture.Element("selectionIds").Elements().Select(item => item.Value),
                Is.EqualTo(new[] { "failure-snapshot/default" }));
            const string uiPrefix = "upilot.flow.ui.";
            var used = actions.Select(a => (string)a.Element("stepId")).ToArray();
            var declared = DeclaredSteps().Where(id => id.StartsWith(uiPrefix, StringComparison.Ordinal)
                && !id.StartsWith(uiPrefix + "imgui_", StringComparison.Ordinal));
            CollectionAssert.IsSubsetOf(declared.ToArray(), used);
            var deviceSteps = Actions(cases.Single(c => (string)c.Element("caseId") == "official-input"))
                .Where(a => (string)a.Element("arguments")?.Element("parameters")?.Element("driver") == "input-system")
                .Select(a => (string)a.Element("stepId"));
            CollectionAssert.AreEquivalent(new[] { "press_key", "type_text", "press_key_combination" }.Select(id => uiPrefix + id), deviceSteps);
            var input = actions.Single(a => (string)a.Element("stepId") == "upilot.editor_input");
            Assert.That((string)input.Element("arguments").Element("strategy"), Is.EqualTo("set"));
        }

        [TestCase("UGUI/UGUI", "ugui/runtime")]
        [TestCase("UIToolkit/UIToolkit-Runtime", "uitoolkit/runtime")]
        public void UiSuiteRunsLayoutBeforeIndependentRuntimeCases(string source, string mainCase)
        {
            var plan = Read(Root + $"Suites/{source}.flow.json");
            var cases = plan.Element("caseDefinitions").Elements().ToDictionary(item => (string)item.Element("caseId"));
            var entries = plan.Element("suite").Element("items").Elements().ToArray();
            bool ugui = mainCase == "ugui/runtime";
            var layout = ugui ? new[] { "ugui/layout", "ambiguous", "missing" } : Array.Empty<string>();
            var runtime = ugui ? new[] { mainCase, "tmp/tmp", "ugui/negative" }
                : new[] { mainCase, "uitoolkit/texture", "uitoolkit/negative" };
            var ordered = layout.Concat(runtime).ToArray();
            CollectionAssert.AreEquivalent(ordered, cases.Keys);
            CollectionAssert.AreEqual(ordered, entries.Select(item => (string)item.Element("caseId")));
            CollectionAssert.AreEqual(ordered.Select(id => id + "/default"), entries.Select(item => (string)item.Element("selectionId")));
            CollectionAssert.AreEqual(ugui ? new[] { "ugui/layout", mainCase } : new[] { mainCase },
                entries.Where(item => (int)item.Element("tier") >= FlowSuiteSource.RegressionTier)
                    .Select(item => (string)item.Element("caseId")));
            foreach (var id in layout)
            {
                var actions = Actions(cases[id]).Select(a => (string)a.Element("stepId")).ToArray();
                CollectionAssert.Contains(actions, "upilot.ugui.resolve_targets");
                CollectionAssert.DoesNotContain(actions, "upilot.enter_play_mode");
                Assert.AreEqual("Close", (string)Actions(cases[id].Element("finally")).Last().Element("arguments").Element("methodName"));
            }
            foreach (var id in runtime)
            {
                var modes = Actions(cases[id]).Select(a => (string)a.Element("stepId"))
                    .Where(step => step == "upilot.enter_play_mode" || step == "upilot.enter_edit_mode");
                CollectionAssert.AreEqual(new[] { "upilot.enter_play_mode", "upilot.enter_edit_mode" }, modes);
                Assert.AreEqual("upilot.enter_edit_mode", (string)Actions(cases[id].Element("finally")).Last().Element("stepId"));
            }
            var row = cases[mainCase];
            var steps = Actions(row).Select(a => (string)a.Element("stepId")).ToArray();
            CollectionAssert.IsSubsetOf(DeclaredSteps().Where(id => id.StartsWith("upilot.runtime_ui_")).ToArray(), steps);
            var tabClicks = new List<string>();
            foreach (var group in row.Element("normal").Element("children").Elements().Where(e => (string)e.Element("kind") == "StepGroup"))
            {
                var actions = Actions(Read((string)group.Element("path"))).ToArray();
                if ((string)actions[0].Element("stepId") == "upilot.method_call")
                {
                    Assert.AreEqual("PrepareScenario", (string)actions[0].Element("arguments").Element("methodName"));
                    Assert.AreEqual("selected", (string)actions[1].Element("nodeId"));
                }
                else
                {
                    Assert.AreEqual("upilot.runtime_ui_click", (string)actions[1].Element("stepId"));
                    Assert.AreEqual("selected", (string)actions[2].Element("nodeId"));
                    tabClicks.Add((string)actions[1].Element("nodeId"));
                }
            }
            CollectionAssert.AreEqual(new[] { "click-tab-form", "click-tab-list", "click-tab-gestures", "click-tab-checkout" }, tabClicks);
            var strategies = Actions(row).Where(a => (string)a.Element("stepId") == "upilot.runtime_ui_input")
                .Select(a => (string)a.Element("arguments").Element("strategy"));
            CollectionAssert.AreEquivalent(new[] { "set", "set", "set", "focus_set", "keyboard" }
                .Concat(ugui ? Array.Empty<string>() : new[] { "keyboard" }), strategies);
        }

        [Test]
        public void TextInputStrategyIsExplicitAndIndependentOfMode()
        {
            const string editor = "{\"windowType\":\"Example.Window\",\"elementName\":\"input\",\"text\":\"\"";
            const string runtime = "{\"backend\":\"ugui\",\"target\":{\"scenePath\":\"Assets/Test.unity\",\"hierarchy\":[\"Field\"]},\"text\":\"\"";
            Assert.AreEqual("keyboard", EditorStepArguments.Parse(editor + "}", "input").strategy);
            Assert.AreEqual("keyboard", RuntimeUiStepArguments.Parse(runtime + "}", "input").strategy);
            foreach (string mode in new[] { "replace", "append" })
            foreach (string strategy in new[] { "set", "focus_set", "keyboard" })
            {
                string end = ",\"mode\":\"" + mode + "\",\"strategy\":\"" + strategy + "\"}";
                Assert.AreEqual(strategy, EditorStepArguments.Parse(editor + end, "input").strategy);
                Assert.AreEqual(strategy, RuntimeUiStepArguments.Parse(runtime + end, "input").strategy);
            }
            foreach (string invalid in new[] { "null", "false", "\"\"", "\"paste\"" })
            {
                string end = ",\"strategy\":" + invalid + "}";
                Assert.Throws<FormatException>(() => EditorStepArguments.Parse(editor + end, "input"));
                Assert.Throws<FormatException>(() => RuntimeUiStepArguments.Parse(runtime + end, "input"));
            }
        }

        public static string[] Ids() => Array.Empty<string>();
        public static int[] UnsupportedIds() => Array.Empty<int>();

        [Test]
        public void MethodOutputsRequireAnExactStringArray()
        {
            var step = new MethodCallStep();
            var schema = FlowJsonCodec.ParseObject(step.DescribeMetadata().outputSchema).Element("properties");
            Assert.AreEqual("string", (string)schema.Element("stringValue").Element("type"));
            var array = schema.Element("stringArrayValue");
            Assert.AreEqual("array", (string)array.Element("type"));
            Assert.AreEqual("string", (string)array.Element("items").Element("type"));
            Assert.NotNull(schema.Element("value"));
            bool Valid(string name, string extra = "") => step.ValidateEffectiveArguments(new FlowArgumentValidationRequest {
                argumentsJson = "{\"typeName\":\"" + typeof(UiSuiteContractTests).FullName + "\",\"methodName\":\"" +
                    name + "\",\"parameterTypeNames\":[],\"parameters\":[]" + extra + "}", resolvedInputsJson = "{}"
            }).ok;
            Assert.True(Valid(nameof(Ids)));
            Assert.False(Valid(nameof(UnsupportedIds)));
            Assert.False(Valid(nameof(Ids), ",\"expected\":[]"));
            Assert.False(Valid(nameof(Ids), ",\"op\":\"eq\""));
        }
    }
}
