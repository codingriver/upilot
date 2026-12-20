using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Yaml
{
    public sealed partial class FlowYamlPlanImporter
    {
        private static readonly HashSet<string> NativeMenuActions = new(StringComparer.Ordinal) {
            "open_context_menu", "select_context_menu_item", "open_popup_menu", "select_popup_menu_item",
            "assert_menu_item", "assert_menu_item_disabled", "menu_item"
        };

        // Source inspection only: project aliases retain their own provider contract.
        public static bool RequiresOfficialMenuScope(TestCaseDefinition definition,
            IReadOnlyDictionary<string, string> actionStepIds)
        {
            if (definition == null || actionStepIds == null) return false;
            IEnumerable<StepDefinition> Walk(IEnumerable<StepDefinition> steps)
            {
                foreach (var step in steps ?? Enumerable.Empty<StepDefinition>())
                {
                    yield return step;
                    if (step.RepeatWhile != null)
                        foreach (var child in Walk(step.RepeatWhile.Steps)) yield return child;
                }
            }
            return Walk(definition.Steps).Concat(Walk(definition.Fixture?.Setup))
                .Concat(Walk(definition.Fixture?.Teardown)).Any(step =>
                    actionStepIds.TryGetValue(step.Action ?? "", out string mapped)
                    && mapped == "upilot.flow.ui." + step.Action
                    && (NativeMenuActions.Contains(step.Action)
                        || step.Action == "click" && step.Parameters != null
                            && step.Parameters.TryGetValue("menu_item", out string item) && !string.IsNullOrWhiteSpace(item)));
        }

    }
}
