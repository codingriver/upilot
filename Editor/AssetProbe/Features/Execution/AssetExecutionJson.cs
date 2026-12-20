// SPDX-License-Identifier: MIT
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Typed project-action JSON boundary. No reflection calls, constructors or getters from a supplied type name.</summary>
    public static class AssetExecutionJson
    {
        /// <summary>Serializes only the registered DTO's public fields, preserving explicit null arrays/objects/strings.</summary>
        public static string Write(object typedParameters)
        {
            if (typedParameters == null) throw new ArgumentNullException(nameof(typedParameters));
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
            { WriteValue(typedParameters, typedParameters.GetType(), "root", 0).WriteTo(writer); writer.Flush(); }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        private static XElement WriteValue(object value, Type type, string name, int depth)
        {
            if (depth > 64) throw new ArgumentException("Parameter DTO nesting exceeds 64 levels.");
            var node = new XElement(name);
            if (value == null) { node.Add(new XAttribute("type", "null")); return node; }
            if (type == typeof(string)) { node.Add(new XAttribute("type", "string"), (string)value); return node; }
            if (type == typeof(bool)) { node.Add(new XAttribute("type", "boolean"), (bool)value ? "true" : "false"); return node; }
            if (type == typeof(int) || type == typeof(long) || type == typeof(float) || type == typeof(double))
            {
                string number = type == typeof(float) ? ((float)value).ToString("R", CultureInfo.InvariantCulture) :
                    type == typeof(double) ? ((double)value).ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture);
                node.Add(new XAttribute("type", "number"), number); ValidateValue(node, type, name); return node;
            }
            if (type.IsArray)
            {
                node.Add(new XAttribute("type", "array"));
                foreach (object item in (Array)value) node.Add(WriteValue(item, type.GetElementType(), "item", depth + 1));
                return node;
            }
            node.Add(new XAttribute("type", "object"));
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public).Where(f => !f.IsNotSerialized))
                node.Add(WriteValue(field.GetValue(value), field.FieldType, field.Name, depth + 1));
            return node;
        }
        public static string Schema<T>()
        {
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
            { SchemaNode(typeof(T)).WriteTo(writer); writer.Flush(); }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        private static XElement SchemaNode(Type type)
        {
            string kind = type == typeof(string) ? "string" : type == typeof(bool) ? "boolean" :
                type == typeof(int) || type == typeof(long) ? "integer" : type == typeof(float) || type == typeof(double) ? "number" : type.IsArray ? "array" : "object";
            var result = new XElement("root", new XAttribute("type", "object"), new XElement("type", new XAttribute("type", "string"), kind));
            if (kind == "array") { var items = SchemaNode(type.GetElementType()); items.Name = "items"; result.Add(items); }
            if (kind == "object")
            {
                var properties = new XElement("properties", new XAttribute("type", "object"));
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance).Where(f => !f.IsNotSerialized))
                { var child = SchemaNode(field.FieldType); child.Name = field.Name; properties.Add(child); }
                result.Add(properties, new XElement("additionalProperties", new XAttribute("type", "boolean"), "false"));
            }
            return result;
        }
        public static T Read<T>(string json) where T : new() => (T)Read(json, typeof(T));

        /// <summary>The type must come from the caller's registered parameter DTO, never a wire-supplied type name.</summary>
        public static object Read(string json, Type registeredParameterType)
        {
            Validate(json, registeredParameterType);
            var value = Activator.CreateInstance(registeredParameterType);
            JsonUtility.FromJsonOverwrite(json, value);
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            RestoreNulls(XElement.Load(reader), value, registeredParameterType);
            return value;
        }

        private static void RestoreNulls(XElement node, object value, Type type)
        {
            if (value == null || type == typeof(string) || type.IsPrimitive) return;
            if (type.IsArray)
            {
                var array = (Array)value; int index = 0;
                foreach (var item in node.Elements())
                {
                    if ((string)item.Attribute("type") == "null") array.SetValue(null, index);
                    else RestoreNulls(item, array.GetValue(index), type.GetElementType());
                    index++;
                }
                return;
            }
            foreach (var child in node.Elements())
            {
                var field = type.GetField(child.Name.LocalName, BindingFlags.Instance | BindingFlags.Public);
                if ((string)child.Attribute("type") == "null") field.SetValue(value, null);
                else RestoreNulls(child, field.GetValue(value), field.FieldType);
            }
        }

        public static void Validate(string json, Type registeredParameterType)
        {
            if (registeredParameterType == null) throw new ArgumentNullException(nameof(registeredParameterType));
            if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("An explicit parameter object is required.");
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var root = XElement.Load(reader);
            Require((string)root.Attribute("type") == "object", "parameters", "object");
            ValidateValue(root, registeredParameterType, "parameters");
        }

        private static void ValidateValue(XElement node, Type type, string path)
        {
            string kind = (string)node.Attribute("type");
            if (kind == "null")
            {
                if (type.IsValueType) throw new ArgumentException(path + " cannot be null.");
                return;
            }
            if (type == typeof(string)) { Require(kind == "string", path, "string"); return; }
            if (type == typeof(bool)) { Require(kind == "boolean", path, "boolean"); return; }
            if (type == typeof(int) || type == typeof(long))
            {
                Require(kind == "number" && long.TryParse(node.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number), path, "integer");
                if (type == typeof(int) && !int.TryParse(node.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) throw new ArgumentException(path + " exceeds Int32 range.");
                return;
            }
            if (type == typeof(float) || type == typeof(double))
            {
                Require(kind == "number" && double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && !double.IsInfinity(number) && !double.IsNaN(number), path, "finite number");
                if (type == typeof(float) && (!float.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var single)
                    || float.IsInfinity(single) || float.IsNaN(single))) throw new ArgumentException(path + " exceeds finite Single range.");
                return;
            }
            if (type.IsArray)
            {
                Require(kind == "array", path, "array");
                foreach (var item in node.Elements()) ValidateValue(item, type.GetElementType(), path + "[]");
                return;
            }
            Require(kind == "object", path, "object");
            var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public).Where(f => !f.IsNotSerialized).ToDictionary(f => f.Name, StringComparer.Ordinal);
            var names = node.Elements().Select(e => e.Name.LocalName).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new ArgumentException(path + " has duplicate fields.");
            foreach (var child in node.Elements())
            {
                if (!fields.TryGetValue(child.Name.LocalName, out var field)) throw new ArgumentException(path + "." + child.Name.LocalName + " is not a registered parameter.");
                ValidateValue(child, field.FieldType, path + "." + child.Name.LocalName);
            }
        }
        private static void Require(bool condition, string path, string kind)
        { if (!condition) throw new ArgumentException(path + " must be a JSON " + kind + "."); }
    }
}
