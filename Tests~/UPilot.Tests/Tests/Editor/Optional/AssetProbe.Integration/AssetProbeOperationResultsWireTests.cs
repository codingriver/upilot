using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class AssetProbeOperationResultsWireTests
    {
        [Serializable] private sealed class GenericWire { public AssetOperationResultPage payload; }
        [Serializable] private sealed class SpriteWire { public SpriteReplaceResultPage payload; }

        // Use the actual generic Bridge envelope and serializer, without constructing a
        // Bridge, socket, owner task or a replacement serializer in this regression.
        private static string SerializeBridgeEnvelope<T>(T page)
        {
            var definition = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("CodingRiver.UPilot.ResultMessage`1", false)).Single(type => type != null);
            var type = definition.MakeGenericType(typeof(T));
            object envelope = Activator.CreateInstance(type);
            type.GetField("id").SetValue(envelope, "results-command");
            type.GetField("name").SetValue(envelope, "assetprobe.operations.results");
            type.GetField("payload").SetValue(envelope, page);
            return JsonUtility.ToJson(envelope);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ResultsSendBoundaryPreservesConcreteBridgePayload(bool spriteOwner)
        {
            var generic = new AssetOperationResultPage { operationTaskId = "generic-task", requestId = "generic-request",
                status = "completed", coverage = "complete_within_declared_scope", offset = 2, total = 4, hasMore = true };
            generic.items.Add(new AssetOperationItem { itemId = "generic-item", assetPath = "Assets/fixture.prefab", objectId = "global-object",
                componentType = "SpriteRenderer", propertyPath = "m_Color", selected = true, status = "verified",
                beforeJson = "{\"r\":0}", afterJson = "{\"r\":1}", sourceAssetPath = "Assets/source.prefab" });
            var sprite = new SpriteReplaceResultPage { operationTaskId = "sprite-task", requestId = "sprite-request",
                status = "completed", coverage = "complete_within_declared_scope", offset = 0, total = 1, hasMore = false };
            sprite.items.Add(new SpriteReplaceResultItem { itemId = "sprite-item", assetPath = "Assets/fixture.prefab", objectPath = "Root/Child",
                componentType = "SpriteRenderer", componentId = "component-id", propertyPath = "m_Sprite", kind = "direct", selected = true,
                status = "planned", sourceAssetPath = "Assets/source.prefab", sourceItemId = "source-item", existingOverride = true });
            object page = spriteOwner ? (object)sprite : generic;
            string json = null; int genericSends = 0, spriteSends = 0;
            Func<AssetOperationResultPage, Task> sendGeneric = value => { genericSends++; json = SerializeBridgeEnvelope(value); return Task.CompletedTask; };
            Func<SpriteReplaceResultPage, Task> sendSprite = value => { spriteSends++; json = SerializeBridgeEnvelope(value); return Task.CompletedTask; };
            var send = typeof(AssetProbeIntegration).GetMethod("SendOperationResults", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(send, Is.Not.Null);
            await (Task)send.Invoke(null, new object[] { page, sendGeneric, sendSprite });
            Assert.That(genericSends, Is.EqualTo(spriteOwner ? 0 : 1)); Assert.That(spriteSends, Is.EqualTo(spriteOwner ? 1 : 0));
            Assert.That(json, Does.Contain("\"name\":\"assetprobe.operations.results\""));
            // The old object-typed envelope reproduces the empty-payload defect.
            Assert.That(SerializeBridgeEnvelope<object>(page), Does.Not.Contain(spriteOwner ? "sprite-task" : "generic-task"));
            if (spriteOwner)
            {
                var restored = JsonUtility.FromJson<SpriteWire>(json).payload;
                Assert.That(restored.operationTaskId, Is.EqualTo(sprite.operationTaskId)); Assert.That(restored.requestId, Is.EqualTo(sprite.requestId));
                Assert.That(restored.status, Is.EqualTo(sprite.status)); Assert.That(restored.coverage, Is.EqualTo(sprite.coverage));
                Assert.That(restored.offset, Is.Zero); Assert.That(restored.total, Is.EqualTo(1)); Assert.That(restored.hasMore, Is.False);
                Assert.That(restored.items.Count, Is.EqualTo(1)); Assert.That(JsonUtility.ToJson(restored.items[0]), Is.EqualTo(JsonUtility.ToJson(sprite.items[0])));
            }
            else
            {
                var restored = JsonUtility.FromJson<GenericWire>(json).payload;
                Assert.That(restored.operationTaskId, Is.EqualTo(generic.operationTaskId)); Assert.That(restored.requestId, Is.EqualTo(generic.requestId));
                Assert.That(restored.status, Is.EqualTo(generic.status)); Assert.That(restored.coverage, Is.EqualTo(generic.coverage));
                Assert.That(restored.offset, Is.EqualTo(2)); Assert.That(restored.total, Is.EqualTo(4)); Assert.That(restored.hasMore, Is.True);
                Assert.That(restored.items.Count, Is.EqualTo(1)); Assert.That(JsonUtility.ToJson(restored.items[0]), Is.EqualTo(JsonUtility.ToJson(generic.items[0])));
            }
        }
    }
}
