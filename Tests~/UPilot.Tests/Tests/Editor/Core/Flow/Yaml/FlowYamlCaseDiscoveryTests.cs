using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Yaml.Tests
{
    public sealed class FlowYamlCaseDiscoveryTests
    {


        [Test]
        public async Task RecursiveDirectorySelectionExcludesOnlyExplicitFixtureScope()
        {
            string root = Path.Combine(Path.GetTempPath(), "flow-discovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                var paths = await Task.Run(() => {
                    Directory.CreateDirectory(Path.Combine(root, "FixtureCases", "nested"));
                    Directory.CreateDirectory(Path.Combine(root, "standalone"));
                    foreach (string path in new[] { "normal.yaml", "FixtureCases/host.yaml", "FixtureCases/nested/host.yaml", "standalone/normal.yaml" })
                        File.WriteAllText(Path.Combine(root, path), "schemaVersion: 2");
                    return FlowYamlCaseDiscovery.StandaloneFiles(root, SearchOption.AllDirectories);
                });
                Assert.That(paths.Select(path => path.Substring(root.Length + 1).Replace('\\', '/')),
                    Is.EquivalentTo(new[] { "normal.yaml", "standalone/normal.yaml" }));
                Assert.That(await Task.Run(() => File.Exists(Path.Combine(root, "FixtureCases/host.yaml"))), Is.True,
                    "Host-bound sources remain present for explicit fixture entrypoints.");
            }
            finally { await Task.Run(() => { if (Directory.Exists(root)) Directory.Delete(root, true); }); }
        }
    }
}
