using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowYamlClient
    {
        public Task<FlowRunResult> RunFileAsync(string yamlPath, FlowRunOptions options = null, VisualElement rootOverride = null, Action<FlowFixtureContext> onContextReady = null)
            => SingleAsync(new FlowYamlRunRequest { YamlPaths = new[] { yamlPath }, Options = options,
                RootOverride = rootOverride, ContextReady = (_, context) => onContextReady?.Invoke(context) });

        public Task<FlowRunResult> RunAsync(string yamlContent, FlowRunOptions options = null, VisualElement rootOverride = null)
            => RunAsync(yamlContent, "inline.yaml", rootOverride, options);

        public Task<FlowRunResult> RunAsync(string yamlContent, string sourcePath, VisualElement root, FlowRunOptions options = null, Action<FlowFixtureContext> onContextReady = null)
            => SingleAsync(new FlowYamlRunRequest { Options = options, RootOverride = root,
                ContextReady = (_, context) => onContextReady?.Invoke(context) }, new[] { (sourcePath, yamlContent) });

        public async Task<FlowRunResult> RunSuiteAsync(string directory, FlowRunOptions options = null, Func<string, string, bool> filter = null, VisualElement rootOverride = null)
        {
            var packagePaths = FlowSourcePaths.Capture();
            string sourceDirectory = directory.Replace('\\', '/').StartsWith("Packages/", StringComparison.Ordinal)
                ? packagePaths.Resolve(directory) : directory;
            string[] paths = await Task.Run(() => FlowYamlCaseDiscovery.StandaloneFiles(sourceDirectory, System.IO.SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal).ToArray());
            return await new FlowYamlClient().RunAsync(new FlowYamlRunRequest { YamlPaths = paths,
                Options = options, Filter = filter, RootOverride = rootOverride });
        }
        private static Task<FlowRunResult> SingleAsync(FlowYamlRunRequest request,
            IReadOnlyList<(string path, string text)> inline = null)
            => new FlowYamlClient().RunAsync(request, inline);
    }
}
