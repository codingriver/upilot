#if UNITY_EDITOR && UPILOT
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Pure catalog adapters. Construction never runs the acceptance Steps.</summary>
    public static class FlowRunnerPlanSources
    {
        [FlowPlanSource("acceptance.capability", DisplayName = "能力验收", BackgroundSafe = true)]
        public static string Capability() => ForCatalog(UPilotCapabilityAcceptance.BuildPlanJson(), "框架与能力", "case/default", 1);

        [FlowPlanSource("acceptance.capability.reload", DisplayName = "能力验收 / Domain Reload", BackgroundSafe = true)]
        public static string CapabilityReload() => ForCatalog(UPilotCapabilityAcceptance.BuildReloadPlanJson(), "编译与维护", "case/default", 1);

        [FlowPlanSource("acceptance.thin", DisplayName = "基础 Editor 操作验收", BackgroundSafe = true)]
        public static string ThinSteps() => ForCatalog(UPilotThinStepAcceptance.BuildPlanJson(), "框架与能力", "case/default", 1);

        private static string ForCatalog(string json, string group, string selectionId, int tier)
        {
            // Only the Runner adapter projects catalog metadata. Direct callers of the
            // original acceptance builders still receive their unchanged authored plan.
            var root = FlowJsonCodec.ParseObject(json);
            var items = FlowSuiteSource.Read(root, out _, required: true);
            // Rate only this reviewed occurrence; a future additional row stays unclassified.
            var row = items.Elements().Single(item => FlowJsonSchema.Property(item, "selectionId")?.Value == selectionId);
            FlowJsonCodec.SetProperty(row, "tier", new XElement("root", new XAttribute("type", "number"), tier));
            var suite = FlowJsonCodec.ParseObject("{}");
            FlowJsonCodec.SetProperty(suite, "group", new XElement("root", new XAttribute("type", "string"), group));
            FlowJsonCodec.SetProperty(suite, "items", new XElement(items));
            FlowJsonSchema.Property(root, "selection")?.Remove();
            FlowJsonCodec.SetProperty(root, "suite", suite);
            return FlowJsonCodec.WriteJson(root);
        }
    }
}
#endif
