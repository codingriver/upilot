using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    public static class FlowCli
    {
        public static event Action<FlowRunResult> ResultObserved;
        public static void RunAllFromCommandLine() { _ = RunAndExitAsync(); }
        private static async Task RunAndExitAsync()
        {
            int code;
            try { code = await RunAllAsync(); }
            catch (OperationCanceledException) { code = 2; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); code = 2; }
            UnityEditor.EditorApplication.Exit(code);
        }
        public static async Task<int> RunAllAsync(string[] args = null)
        {
            try { return await RunAllCoreAsync(args); }
            catch (OperationCanceledException) { return 2; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); return 2; }
        }
        private static async Task<int> RunAllCoreAsync(string[] args)
        {
            args ??= Environment.GetCommandLineArgs();
            if (Array.Exists(args, value => string.Equals(value, "-quit", StringComparison.OrdinalIgnoreCase)))
                throw new UPilotFlowException(ErrorCodes.CliArgumentInvalid, "Remove -quit: the Flow CLI exits only after the original owner reaches its terminal state.");
            var parser = new CommandLineOptionsParser();
            var cli = parser.Parse(args);
            FlowRunOptions options = parser.ToFlowRunOptions(cli);
            var packagePaths = FlowSourcePaths.Capture();
            string Source(string value) => value.Replace('\\', '/').StartsWith("Packages/", StringComparison.Ordinal)
                ? packagePaths.Resolve(value) : Path.GetFullPath(value);
            IReadOnlyList<string> paths;
            if (!string.IsNullOrWhiteSpace(cli.YamlPath)) paths = new[] { Source(cli.YamlPath) };
            else
            {
                string directory = Source(string.IsNullOrWhiteSpace(cli.YamlDirectory) ? "Assets/Examples/Yaml" : cli.YamlDirectory);
                paths = await Task.Run(() => new List<string>(FlowYamlCaseDiscovery.StandaloneFiles(directory, SearchOption.AllDirectories).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal)));
            }
            var result = await new FlowYamlClient().RunAsync(new FlowYamlRunRequest {
                YamlPaths = paths, Options = options,
                Filter = (path, name) => YamlTestCaseFilter.Match(cli.TestFilter, path, name) });
            var observers = ResultObserved;
            if (observers != null)
                foreach (Action<FlowRunResult> observer in observers.GetInvocationList())
                    try { observer(result); } catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
            return result.ExitCode;
        }
    }
}
