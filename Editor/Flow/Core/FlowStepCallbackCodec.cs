using System;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public static class FlowStepCallbackCodec
    {
        private static string OptionalString(XElement root, string field)
        {
            return root.Element(field) == null ? "" : FlowJsonCodec.RequiredString(root, field, false);
        }
        public static FlowStepValidation Validation(string json)
        {
            var root = FlowJsonCodec.ParseObject(json);
            FlowJsonCodec.RequireType(root.Element("ok"), "boolean");
            var result = new FlowStepValidation { ok = bool.Parse(root.Element("ok").Value) };
            var diagnostics = root.Element("diagnostics");
            if (diagnostics != null)
            {
                FlowJsonCodec.RequireType(diagnostics, "array");
                foreach (var item in diagnostics.Elements())
                {
                    FlowJsonCodec.RequireType(item, "object");
                    string severity = item.Element("severity") == null ? "error" : FlowJsonCodec.RequiredString(item, "severity");
                    if (severity != "error" && severity != "warning" && severity != "info")
                        throw new FormatException("Unknown diagnostic severity.");
                    result.diagnostics.Add(new FlowDiagnostic
                    { code = FlowJsonCodec.RequiredString(item, "code"), message = FlowJsonCodec.RequiredString(item, "message"), severity = severity,
                        argumentPath = OptionalString(item, "argumentPath"), stage = OptionalString(item, "stage") });
                }
            }
            var deferred = root.Element("deferredFields");
            if (deferred != null)
            {
                FlowJsonCodec.RequireType(deferred, "array");
                if (deferred.Elements().Any()) throw new FormatException("Runtime validation cannot defer arguments.");
            }
            bool errors = result.diagnostics.Any(d => d.severity == "error");
            if (result.ok == errors) throw new FormatException("ok and error diagnostics disagree.");
            return result;
        }
        public static FlowStepResult Result(string json, bool cleanup = false)
        {
            var root = FlowJsonCodec.ParseObject(json);
            string status = FlowJsonCodec.RequiredString(root, "status");
            string code = OptionalString(root, "errorCode");
            if (!Enum.TryParse(status, false, out FlowStepStatus parsed)
                || !Enum.IsDefined(typeof(FlowStepStatus), parsed) || parsed.ToString() != status
                || parsed == FlowStepStatus.TimedOut
                || (cleanup && parsed != FlowStepStatus.Running && parsed != FlowStepStatus.Succeeded
                    && parsed != FlowStepStatus.SucceededWithWarnings && parsed != FlowStepStatus.Failed))
                throw new FormatException("Unknown or forbidden result status: " + status);
            if ((parsed == FlowStepStatus.Failed || parsed == FlowStepStatus.Canceled) && string.IsNullOrWhiteSpace(code))
                throw new FormatException("Failed/Canceled requires errorCode.");
            return FlowStepResult.Result(parsed, code);
        }
        public static FlowStepError Error(string json, string frozenCode)
        {
            var root = FlowJsonCodec.ParseObject(json);
            return new FlowStepError
            { code = frozenCode, message = FlowJsonCodec.RequiredString(root, "message"), diagnostic = OptionalString(root, "diagnostic") };
        }
        public static string Restore(string json, out string errorCode)
        {
            var root = FlowJsonCodec.ParseObject(json);
            string status = FlowJsonCodec.RequiredString(root, "status");
            errorCode = OptionalString(root, "errorCode");
            if (status != "Restored" && status != "Unsupported" && status != "Failed")
                throw new FormatException("Unknown Restore status.");
            if (status == "Failed" && string.IsNullOrWhiteSpace(errorCode)) throw new FormatException("Restore failure requires errorCode.");
            return status;
        }
    }
}
