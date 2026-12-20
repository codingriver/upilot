// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Codingriver.AssetProbe.Editor;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    [Serializable] public sealed class AssetProbeSpritePreviewPayload
    {
        public string requestId, expectedServerLifecycleId, serverLifecycleId;
        public SpriteAssetReference source, target;
        public string[] paths, selectedItemIds;
        public bool recursive = true, includeInactive = true, includeSpriteRenderer = true, includeImage = true;
        public SpriteReplaceRequest ToRequest() => new SpriteReplaceRequest { requestId = requestId,
            source = source, target = target, paths = paths, selectedItemIds = selectedItemIds,
            recursive = recursive, includeInactive = includeInactive,
            includeSpriteRenderer = includeSpriteRenderer, includeImage = includeImage };
    }

    [Serializable] public sealed class AssetProbeSpriteApplyPayload
    {
        public string requestId, expectedServerLifecycleId, serverLifecycleId, planId, token;
        public SpriteReplaceApplyRequest ToRequest() => new SpriteReplaceApplyRequest {
            requestId = requestId, planId = planId, token = token };
    }

    [Serializable] public sealed class AssetProbeOperationQuery
    {
        public string taskIdOrRequestId;
        public int offset = 0, limit = 100;
    }

    [Serializable] public sealed class AssetProbeTypedPreviewPayload
    {
        public string requestId, expectedServerLifecycleId, serverLifecycleId, operationId, parametersJson;
        public AssetOperationRequest ToRequest() => new AssetOperationRequest {
            requestId = requestId, operationId = operationId, parametersJson = parametersJson };
    }

    public static class AssetProbeOperationWire
    {
        public static T ReadPayload<T>(string json) where T : new()
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var payload = XElement.Load(reader).Element("payload");
            if (payload == null || (string)payload.Attribute("type") != "object")
                throw new ArgumentException("An explicit operation payload is required.");
            foreach (string reference in new[] { "source", "target" })
            {
                var localId = payload.Element(reference)?.Element("localFileId");
                if (localId != null && (string)localId.Attribute("type") != "string")
                    throw new ArgumentException(reference + ".localFileId must be a decimal string, never a JSON number.");
            }
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
            {
                var root = new XElement("root", payload.Attributes(), payload.Nodes());
                // The JSON reader represents null as an empty-text XML element. XElement.WriteTo
                // would emit WriteString("") for that content, which Unity's JSON writer rejects.
                // Remove content, retaining the explicit type="null" so null stays distinct from [].
                foreach (var node in root.DescendantsAndSelf())
                    if ((string)node.Attribute("type") == "null") node.RemoveNodes();
                root.WriteTo(writer);
                writer.Flush();
            }
            var result = new T();
            JsonUtility.FromJsonOverwrite(Encoding.UTF8.GetString(stream.ToArray()), result);
            if (result is AssetProbeSpritePreviewPayload preview)
            {
                var selection = payload.Element("selectedItemIds");
                if (selection == null || (string)selection.Attribute("type") == "null") preview.selectedItemIds = null;
            }
            return result;
        }

        public static void RequireServerLifetime(string expected, string dispatched, string authenticated)
        {
            if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrEmpty(authenticated) ||
                expected != authenticated || dispatched != authenticated)
                throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH: the request was not admitted; observe the original request before starting new work.");
        }

        public static string RequireTaskId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
                throw new ArgumentException("Supply the original taskIdOrRequestId (1..128 characters).");
            return id;
        }
    }
}
