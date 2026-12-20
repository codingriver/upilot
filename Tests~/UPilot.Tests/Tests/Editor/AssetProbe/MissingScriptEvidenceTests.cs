using System;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class MissingScriptEvidenceTests
    {
        private static string GameObjectRecord(string id, params string[] slots) =>
            "--- !u!1 &" + id + "\nGameObject:\n  m_Component:\n  - component: {fileID: " +
            string.Join("}\n  - component: {fileID: ", slots) + "}\n  m_Name: identical-name\n";
        private static string MissingRecord(string id, string owner, string script = "{fileID: 0}") =>
            "--- !u!114 &" + id + "\nMonoBehaviour:\n  m_GameObject: {fileID: " + owner +
            "}\n  m_Script: " + script + "\n  m_Name: identical-name\n  lostData:\n    nested: [1, 2, 3]\n";

        [Test] public void RecordIdentityKeepsEveryMissingPayloadAndIgnoresSameNamedForeignObject()
        {
            string first = MissingRecord("30", "10"), second = MissingRecord("40", "10");
            string yaml = GameObjectRecord("10", "30", "20", "40") + GameObjectRecord("11", "50") +
                MissingRecord("50", "11") + second + "--- !u!4 &20\nTransform:\n  m_GameObject: {fileID: 10}\n" + first;
            CollectionAssert.AreEqual(new[] { "serializedSlot=0 fileID=30\n" + first, "serializedSlot=2 fileID=40\n" + second },
                MissingScriptAdapter.MissingRecords(yaml, "10", new[] { "20" }, 2));
        }

        [TestCase("foreign-owner", "serialized_loss_identity_mismatch")]
        [TestCase("wrong-class", "serialized_loss_evidence_unavailable")]
        [TestCase("missing-record", "serialized_loss_evidence_unavailable")]
        [TestCase("duplicate-slot", "serialized_slot_identity_ambiguous")]
        [TestCase("missing-valid-component", "serialized_slot_identity_ambiguous")]
        [TestCase("unknown-script-format", "serialized_loss_evidence_unavailable")]
        public void AmbiguousOrUnverifiedLossEvidenceIsRejected(string fault, string reason)
        {
            string record = MissingRecord("30", fault == "foreign-owner" ? "11" : "10");
            if (fault == "wrong-class") record = record.Replace("!u!114", "!u!4");
            if (fault == "missing-record") record = "";
            if (fault == "unknown-script-format") record = record.Replace("m_Script: {fileID: 0}", "m_Script: unknown");
            string yaml = GameObjectRecord("10", "30", fault == "duplicate-slot" ? "30" : "20") + record;
            string[] retained = { fault == "missing-valid-component" ? "99" : "20" };
            var error = Assert.Throws<InvalidOperationException>(() => MissingScriptAdapter.MissingRecords(yaml, "10", retained, 1));
            Assert.That(error.Message, Does.Contain(reason));
        }

        [Test] public void ResolvedScriptCannotBePreviewedAsMissingEvenWithMatchingNullCount()
        {
            // Test-package compiled types can expose a MonoScript without a persistent asset.
            // This negative case requires a genuinely imported, resolvable script identity.
            var script = MonoImporter.GetAllRuntimeMonoScripts()
                .Where(candidate => candidate != null && EditorUtility.IsPersistent(candidate) &&
                    !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(candidate)) && candidate.GetClass() != null)
                .OrderBy(AssetDatabase.GetAssetPath, StringComparer.Ordinal).FirstOrDefault();
            Assert.That(script, Is.Not.Null, "A persistent imported MonoScript with a resolved type is required; no fixture is imported or reconstructed.");
            var reference = AssetOperationAssets.Reference(script);
            Assert.That(AssetOperationAssets.Resolve(reference), Is.EqualTo(script), "The exact GUID/fileID must resolve before testing loss-evidence rejection.");
            string yaml = GameObjectRecord("10", "30", "20") + MissingRecord("30", "10",
                "{fileID: " + reference.localFileId + ", guid: " + reference.guid + ", type: 3}");
            var error = Assert.Throws<InvalidOperationException>(() => MissingScriptAdapter.MissingRecords(yaml, "10", new[] { "20" }, 1));
            Assert.That(error.Message, Does.Contain("serialized_loss_identity_mismatch: script resolves"));
        }
    }
}
