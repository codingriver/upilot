using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Stateless definition/compiler support implemented by the single explicit Core provider.</summary>
    public interface IFlowDefinitionServices
    {
        FlowCatalogValidationResult ValidateCatalog(FlowCatalogDescriptor catalog);
        FlowSelectionResult AnalyzeSelection(FlowCatalogDescriptor catalog, FlowSelectionRequest request);
        XElement ParseJson(string json);
        void ValidateArtifactJson(string json);
        XElement ParseObject(string json);
        string WriteJson(XElement element);
        void SetProperty(XElement root, string key, XElement value);
        void RequireType(XElement element, string type);
        string RequiredString(XElement root, string field, bool nonempty = true);
        XElement SchemaProperty(XElement parent, string name);
        string SchemaName(XElement node);
        XElement ParseSchema(string json);
        void ValidateSchema(XElement value, XElement schema, string path = "$");
        void ValidateInputBindings(FlowStepPlan plan, IFlowStepRegistry registry, FlowStepInputBinding[] bindings);
    }
}
