using System;
using System.IO;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowRunnerSettings
    {
        internal static UPilotFlowRunnerConfig Current
        {
            get
            {
                var value = UPilotProjectConfig.Current.features?.flow?.runner;
                return new UPilotFlowRunnerConfig { scanJsonYaml = value?.scanJsonYaml ?? true, scanCSharp = value?.scanCSharp ?? true };
            }
        }

        private static XElement Object(XElement parent, string name, bool create)
        {
            if (parent == null) return null;
            var value = UPilotUserSettings.FindProperty(parent, name);
            if (value == null && create)
            {
                value = new XElement(name, new XAttribute("type", "object"));
                UPilotUserSettings.SetProperty(parent, name, value);
                value = UPilotUserSettings.FindProperty(parent, name);
            }
            if (value != null && (string)value.Attribute("type") != "object")
                throw new InvalidDataException("Invalid Flow Runner settings object: " + name);
            return value;
        }

        internal static UPilotFlowRunnerConfig ReadDocument(string json)
        {
            var root = UPilotUserSettings.ParseDocument(json);
            var runner = Object(Object(Object(root, "features", false), "flow", false), "runner", false);
            bool Read(string name)
            {
                var value = runner == null ? null : UPilotUserSettings.FindProperty(runner, name);
                if (value == null) return true;
                if ((string)value.Attribute("type") != "boolean") throw new InvalidDataException("Invalid Flow Runner setting: " + name);
                return value.Value == "true";
            }
            return new UPilotFlowRunnerConfig { scanJsonYaml = Read("scanJsonYaml"), scanCSharp = Read("scanCSharp") };
        }

        internal static string SaveDocument(string path, UPilotFlowRunnerConfig value)
        {
            using (UPilotProjectConfig.BeginWrite())
            {
                var document = UPilotUserSettings.ReadDocument(path);
                var runner = Object(Object(Object(document, "features", true), "flow", true), "runner", true);
                UPilotUserSettings.SetProperty(runner, "scanJsonYaml", new XElement("scanJsonYaml", new XAttribute("type", "boolean"), value.scanJsonYaml ? "true" : "false"));
                UPilotUserSettings.SetProperty(runner, "scanCSharp", new XElement("scanCSharp", new XAttribute("type", "boolean"), value.scanCSharp ? "true" : "false"));
                UPilotPortRegistry.AtomicWrite(path, UPilotUserSettings.SerializeDocument(document));
                var actual = UPilotUserSettings.ReadDocument(path, requireExisting: true);
                var savedRunner = Object(Object(Object(actual, "features", false), "flow", false), "runner", false);
                if (savedRunner == null || UPilotUserSettings.FindProperty(savedRunner, "scanJsonYaml") == null
                    || UPilotUserSettings.FindProperty(savedRunner, "scanCSharp") == null)
                    throw new IOException("FLOW_RUNNER_SETTINGS_READBACK_MISSING");
                string json = UPilotUserSettings.SerializeDocument(actual);
                var checkedValue = ReadDocument(json);
                if (checkedValue.scanJsonYaml != value.scanJsonYaml || checkedValue.scanCSharp != value.scanCSharp)
                    throw new IOException("FLOW_RUNNER_SETTINGS_READBACK_MISMATCH");
                return json;
            }
        }

        internal static async Task SaveAsync(UPilotFlowRunnerConfig options)
        {
            string path = UPilotProjectConfig.ConfigPath;
            long revision = UPilotProjectConfig.Revision;
            var frozen = new UPilotFlowRunnerConfig { scanJsonYaml = options.scanJsonYaml, scanCSharp = options.scanCSharp };
            string document = await Task.Run(() => SaveDocument(path, frozen));
            if (revision == UPilotProjectConfig.Revision) UPilotProjectConfig.ApplyVerifiedDocument(document);
            else await UPilotProjectConfig.ReloadAsync();
        }
    }
}
