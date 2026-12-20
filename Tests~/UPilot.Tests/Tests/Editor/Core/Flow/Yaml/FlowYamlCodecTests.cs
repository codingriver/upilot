// -----------------------------------------------------------------------
// UPilot - https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Yaml.Tests
{
    public sealed class FlowYamlCodecTests
    {


        [Test]
        public void TypedJsonRoundTripPreservesReportFieldsAndEscaping()
        {
            var expected = new ReportFixture
            {
                Name = "case \"quoted\"\nnext",
                Passed = false,
                Total = 2,
                Attachments = new[] { "Reports/a.png", "Reports/b.png" },
                Counts = new Dictionary<string, int> { ["failed"] = 2 },
            };
            string text = new FlowYamlCodec().SerializeJsonCompatible(expected);
            Assert.That(text.TrimStart(), Does.StartWith("{"));
            var actual = new FlowYamlCodec().Deserialize<ReportFixture>(text);
            Assert.That(actual.Name, Is.EqualTo(expected.Name));
            Assert.That(actual.Passed, Is.False);
            Assert.That(actual.Total, Is.EqualTo(2));
            Assert.That(actual.Attachments, Is.EqualTo(expected.Attachments));
            Assert.That(actual.Counts["failed"], Is.EqualTo(2));
        }





        public sealed class ReportFixture
        {
            public string Name;
            public bool Passed;
            public int Total;
            public string[] Attachments;
            public Dictionary<string, int> Counts;
        }
    }
}
