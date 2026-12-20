using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit opt-in discovery. Constructors and this method must be side-effect free.</summary>






    /// <summary>Legacy entry points into the single shared Core schema implementation.</summary>
    internal static class FlowSchemaApi
    {
        internal static XElement Property(XElement parent, string name) => FlowServiceBinding.DefinitionServices.SchemaProperty(parent, name);
        internal static string Name(XElement node) => FlowServiceBinding.DefinitionServices.SchemaName(node);
        internal static XElement Parse(string json) => FlowServiceBinding.DefinitionServices.ParseSchema(json);
        internal static void Validate(XElement value, XElement schema, string path = "$") => FlowServiceBinding.DefinitionServices.ValidateSchema(value, schema, path);
    }
}
