using System;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2PersistenceCodecTests
    {
        [Test] public void AdmissionSettingsRoundTripWithoutChangingAcceptedPlanHash()
        {
            var document = Document();
            document.acceptedPlan.executionSettingsJson = "{\"unsavedScenePolicy\":\"ignore\"}";
            var restored = Codec().DeserializeSuiteCheckpoint(Codec().SerializeSuiteCheckpoint(document, false));
            Assert.That(restored.acceptedPlan.executionSettingsJson, Is.EqualTo(document.acceptedPlan.executionSettingsJson));
            Assert.That(restored.acceptedPlan.sha256, Is.EqualTo(document.acceptedPlan.sha256));
        }
        [Test] public void OldArtifactWithoutSettingsRemainsReadableAndDoesNotAdoptDefaults()
        {
            var raw = Raw(); At(raw, "acceptedPlan.executionSettingsJson").Remove();
            var restored = Codec().DeserializeSuiteCheckpoint(FlowJsonCodec.WriteJson(raw));
            Assert.That(restored.acceptedPlan.executionSettingsJson, Is.Null);
        }
        [Test] public void SettingsExtensionRetainsStrictTypeAndUnknownFieldRejection()
        {
            var raw = Raw(); Set(raw, "acceptedPlan.executionSettingsJson", "{}");
            Reject(FlowJsonCodec.WriteJson(raw));
            raw = Raw(); At(raw, "acceptedPlan").Add(FlowJsonCodec.ParseJson("true"));
            Reject(FlowJsonCodec.WriteJson(raw));
        }
    }
}
