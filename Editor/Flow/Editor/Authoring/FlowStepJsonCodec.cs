using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Strict wire validation before converting to internal models. No new JSON dependency.</summary>
    internal static class FlowStepJsonCodec
    {
        [Serializable] private sealed class ResultWire { public string status; public string errorCode; }
        [Serializable] private sealed class ErrorWire { public string message; public string diagnostic; }

        internal static XElement ParseJson(string json) => FlowServiceBinding.DefinitionServices.ParseJson(json);
        internal static void ValidateArtifactJson(string json) => FlowServiceBinding.DefinitionServices.ValidateArtifactJson(json);
        internal static XElement ParseObject(string json) => FlowServiceBinding.DefinitionServices.ParseObject(json);
        internal static string WriteJson(XElement element) => FlowServiceBinding.DefinitionServices.WriteJson(element);
        internal static void SetProperty(XElement root, string key, XElement value) => FlowServiceBinding.DefinitionServices.SetProperty(root, key, value);
        internal static void RequireType(XElement element, string type) => FlowServiceBinding.DefinitionServices.RequireType(element, type);
        internal static string RequiredString(XElement root, string field, bool nonempty = true) => FlowServiceBinding.DefinitionServices.RequiredString(root, field, nonempty);
        private static string OptionalString(XElement root, string field)
        {
            return root.Element(field) == null ? "" : RequiredString(root, field, false);
        }
        internal static FlowStepValidation Validation(string json) => Core.FlowStepCallbackCodec.Validation(json);
        internal static FlowStepResult Result(string json, bool cleanup = false)
        {
            var root = ParseObject(json);
            string status = RequiredString(root, "status");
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
        internal static FlowStepError Error(string json, string frozenCode)
        {
            var root = ParseObject(json);
            return new FlowStepError
            { code = frozenCode, message = RequiredString(root, "message"), diagnostic = OptionalString(root, "diagnostic") };
        }
        internal static string Restore(string json, out string errorCode)
        {
            var root = ParseObject(json);
            string status = RequiredString(root, "status");
            errorCode = OptionalString(root, "errorCode");
            if (status != "Restored" && status != "Unsupported" && status != "Failed")
                throw new FormatException("Unknown Restore status.");
            if (status == "Failed" && string.IsNullOrWhiteSpace(errorCode)) throw new FormatException("Restore failure requires errorCode.");
            return status;
        }
        internal static string ResultJson(string status, string code = "")
        {
            var json = JsonUtility.ToJson(new ResultWire { status = status, errorCode = code });
            Result(json);
            return json;
        }
        internal static string RestoreResultJson(string status, string code = "")
        {
            var json = JsonUtility.ToJson(new ResultWire { status = status, errorCode = code });
            Restore(json, out _);
            return json;
        }
        internal static string ErrorJson(string message, string diagnostic = "") =>
            JsonUtility.ToJson(new ErrorWire { message = message ?? "", diagnostic = diagnostic ?? "" });
        internal static string ValidationErrorJson(string code, string message)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(message))
                throw new ArgumentException("Validation errors require code and message.");
            return JsonUtility.ToJson(FlowStepValidation.Invalid(code, message));
        }
    }
}
