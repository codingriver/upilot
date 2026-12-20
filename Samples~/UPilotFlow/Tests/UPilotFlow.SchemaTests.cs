using System.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow
{
    public sealed class UPilotFlowSchemaTests
    {
        [Test]
        public void ActionDescriptorsGenerateSchemaMetadata()
        {
            var registry = new FlowYamlAliasCatalog();
            var click = registry.Descriptors.Single(item => item.Name == "click");
            Assert.That(click.TargetRequired, Is.True);
            Assert.That(click.DefaultTimeoutMs, Is.EqualTo(10000));
            Assert.That(UPilotFlowSchemaGenerator.GenerateJson(registry.Descriptors), Does.Contain("schemaVersion"));
        }
    }
}
