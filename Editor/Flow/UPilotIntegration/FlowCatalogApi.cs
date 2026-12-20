using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{














    public static class FlowCatalogApi
    {
        internal static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;
        public static FlowCatalogValidationResult Validate(FlowCatalogDescriptor catalog) =>
            FlowJson.Copy(FlowServiceBinding.DefinitionServices.ValidateCatalog(FlowJson.Copy(catalog)));

        internal static void Add(List<FlowDiagnostic> diagnostics, string code, string message, string subjectId = "", int index = -1) =>
            diagnostics.Add(new FlowDiagnostic { code = code, message = message, subjectId = subjectId ?? string.Empty, index = index });
        internal static string NormalizeId(string value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
    }

    public static class FlowSelectionApi
    {
        public static FlowSelectionResult Analyze(FlowCatalogDescriptor catalog, FlowSelectionRequest request) =>
            FlowJson.Copy(FlowServiceBinding.DefinitionServices.AnalyzeSelection(
                FlowJson.Copy(catalog), FlowJson.Copy(request)));
    }
}
