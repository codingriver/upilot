using CodingRiver.UPilot.Flow;
using NUnit.Framework;
namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowSuiteSelectionTests
    {
        [Test]
        public void ExplicitSuiteAndCaseSelectionStayDistinct()
        {
            var catalog = new FlowCatalogDescriptor {
                cases = new[] { new FlowCaseDescriptor { id = "one" } },
                suites = new[] { new FlowSuiteDescriptor { id = "suite", caseIds = new[] { "one" } } }
            };
            var suite = FlowSelectionApi.Analyze(catalog, new FlowSelectionRequest { suiteId = "suite" });
            Assert.That(suite.ok, Is.True);
            Assert.That(suite.selectedCaseIds, Is.EqualTo(new[] { "one" }));
            var cases = FlowSelectionApi.Analyze(catalog, new FlowSelectionRequest { caseIds = new[] { "one" } });
            Assert.That(cases.ok, Is.True);
            Assert.That(cases.source, Is.EqualTo("cases"));
            var empty = FlowSelectionApi.Analyze(catalog, new FlowSelectionRequest { suiteId = "suite", caseIds = new string[0] });
            Assert.That(empty.ok, Is.False);
        }
    }
}
