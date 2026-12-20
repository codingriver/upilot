using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Yaml.Tests
{
    public sealed class FlowSourceParserTests
    {














        [Test]
        public void CsvAndJsonResolveRelativeToExplicitSourceAndPreserveOriginalSourceString()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-flow-source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string source = Path.Combine(directory, "case.yaml");
                File.WriteAllText(Path.Combine(directory, "rows.csv"), "id,label\nfirst,\"a,b\"\n");
                File.WriteAllText(Path.Combine(directory, "rows.json"), "[{\"id\":\"second\",\"label\":\"json\"}]");
                foreach (string format in new[] { "csv", "json" })
                {
                    var definition = new YamlTestCaseParser().Parse(
                        "schemaVersion: 2\nname: data\ndata:\n  from_" + format + ": rows." + format + "\nsteps:\n  - action: wait\n", source);
                    List<Dictionary<string, string>> rows = TestDataResolver.ResolveRows(definition);
                    Assert.That(definition.SourceFile, Is.EqualTo(source));
                    Assert.That(rows.Count, Is.EqualTo(1));
                    Assert.That(rows[0]["id"], Is.EqualTo(format == "csv" ? "first" : "second"));
                    Assert.That(rows[0]["label"], Is.EqualTo(format == "csv" ? "a,b" : "json"));
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }










    }
}
