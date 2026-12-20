using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowStepSubtitleTests
    {
        public sealed class Probe : FlowReadOnlyStepBase, IFlowStepMetadataProvider
        {
            internal static int Constructions, MetadataReads;
            public Probe() { Constructions++; }
            public override void Execute(string runId, string instanceId, string contextJson, string arguments)
                => throw new InvalidOperationException("Subtitle discovery must not execute a Step.");
            public FlowStepMetadata DescribeMetadata() { MetadataReads++; return new FlowStepMetadata(); }
        }

        private static KeyValuePair<Type, FlowStepAttribute> Declaration(string id, string subtitle) => new(typeof(Probe),
            new FlowStepAttribute(id) { Subtitle = subtitle, Description = "详细中文说明独立于副标题保留。" });

        [Test]
        public void RegisteredRepositoryStepsHaveChineseSubtitlesAndDescriptions()
        {
            // Inspect declarations only: acceptance Steps may own real Editor effects when constructed.
            var declarations = UnityEditor.TypeCache.GetTypesWithAttribute<FlowStepAttribute>()
                .Where(type => type.Assembly.GetName().Name.StartsWith("UPilot", StringComparison.Ordinal))
                .Select(type => new { Type = type, Attribute = (FlowStepAttribute)Attribute.GetCustomAttribute(type, typeof(FlowStepAttribute), false) })
                .ToArray();
            Assert.That(declarations, Is.Not.Empty);
            var titles = FlowStepDiscovery.ReadSubtitles();
            foreach (var declaration in declarations)
            {
                string subtitle = declaration.Attribute.Subtitle;
                string context = declaration.Attribute.Id + " (" + declaration.Type.FullName + ")";
                Assert.That(string.IsNullOrWhiteSpace(subtitle), Is.False, context);
                Assert.That(subtitle.Any(character => character >= '\u4e00' && character <= '\u9fff'), Is.True, context);
                Assert.That(titles.TryGetValue(declaration.Attribute.Id, out string displayed), Is.True, context);
                Assert.That(displayed, Is.EqualTo(subtitle.Trim()), context);
                string description = declaration.Attribute.Description;
                Assert.That(string.IsNullOrWhiteSpace(description), Is.False, context);
                Assert.That(description.Any(character => character >= '\u4e00' && character <= '\u9fff'), Is.True, context);
            }
        }

        [Test]
        public void PreviewReadsOnlyDeclarationsAndSuppressesAmbiguousIds()
        {
            Probe.Constructions = Probe.MetadataReads = 0;
            var titles = FlowStepDiscovery.ReadSubtitles(new[] {
                Declaration("test.subtitle", "  中文副标题 😀  "), Declaration("test.empty", "  "),
                Declaration("test.duplicate", "甲"), Declaration("test.duplicate", "乙"), Declaration("test.duplicate", "丙"),
                Declaration(" invalid ", "无效标识"),
                new KeyValuePair<Type, FlowStepAttribute>(typeof(string), new FlowStepAttribute("invalid.type") { Subtitle = "非 Step" })
            });
            Assert.That(titles.Keys, Is.EquivalentTo(new[] { "test.subtitle" }));
            Assert.That(titles["test.subtitle"], Is.EqualTo("中文副标题 😀"));
            Assert.That(Probe.Constructions, Is.Zero);
            Assert.That(Probe.MetadataReads, Is.Zero);
        }

        [TestCase(null, "")]
        [TestCase("", "")]
        [TestCase("  中文副标题  ", "中文副标题")]
        public void CatalogCopiesSubtitleWithoutChangingStepIdentityOrDescription(string subtitle, string expected)
        {
            var discovery = new FlowStepDiscovery(new[] { Declaration("test.subtitle", subtitle) });
            var first = discovery.Catalog().Single();
            Assert.That(first.subtitle, Is.EqualTo(expected));
            Assert.That(first.stepId, Is.EqualTo("test.subtitle"));
            Assert.That(first.description, Is.EqualTo("详细中文说明独立于副标题保留。"));
            first.subtitle = "changed";
            first.description = "changed";
            Assert.That(discovery.Catalog().Single().subtitle, Is.EqualTo(expected));
            Assert.That(discovery.Catalog().Single().description, Is.EqualTo("详细中文说明独立于副标题保留。"));
            Assert.That(discovery.TryGet("test.subtitle", out var stored), Is.True);
            Assert.That(stored.subtitle, Is.EqualTo(expected));
            Assert.That(stored.description, Is.EqualTo("详细中文说明独立于副标题保留。"));
        }
    }
}
