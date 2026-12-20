using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.Flow
{
    public sealed class FlowUnityLogPolicyTests
    {
        [TestCase("Warning")]
        [TestCase("Error")]
        public void StreamingPolicyMatchesFullDecisionsAndRehydratesVerifiedLines(string deniedType)
        {
            string root=Path.Combine(Path.GetTempPath(),"UPilot-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            var a=new FlowReportArtifact {kind=FlowUnityLogFormat.Kind,referenceVersion=2,recordId="capture",runId="owner",projectRelativePath="unity.log",path=Path.Combine(root,"unity.log"),firstLine=1};
            var rows=new[]{new FlowConsoleRecord {sequence=0,logType="Log",message="body not stored in report",stackTrace=""},new FlowConsoleRecord {sequence=1,logType=deniedType,message="business diagnostic",stackTrace="frame one\nframe two"}};
            var rules = new[] { new FlowLogRule { id = "business-deny", action = "deny",
                levels = new[] { deniedType }, messageContains = "business diagnostic" } };
            FlowConsolePolicyDocument Document()=>new() {runId=a.runId,sessionId=a.recordId,fromSequenceInclusive=0,toSequenceExclusive=2};
            var intervals=new[]{new FlowLogInterval {caseId="occurrence",phaseId="normal",fromSequenceInclusive=0,toSequenceExclusive=2}};
            try {
                using(var s=File.Create(a.path)) {FlowUnityLogFormat.Start(s,a.recordId,a.runId); long n=1; foreach(var row in rows) {row.firstLine=n+1; n+=FlowUnityLogFormat.Write(s,row);row.lastLine=n;} a.bytes=s.Length;a.lastLine=n;}
                using(var s=File.OpenRead(a.path)) using(var sha=SHA256.Create()) a.sha256=FlowUnityLogFormat.Hex(sha.ComputeHash(s));
                var full=Document(); full.policy=FlowLogPolicy.Evaluate(rows,intervals,rules);
                var compact=Document(); string json=FlowConsolePolicyStorage.EncodeStream(compact,new[]{a},()=>{},emit=>FlowLogPolicy.EvaluateStream(null,intervals,rules,null,null,()=>{},
                    consume=>FlowCaptureEvidenceReader.VisitRange(a,root,0,2,consume,()=>{}),emit));
                Assert.That(json,Is.EqualTo(FlowConsolePolicyStorage.Encode(full,new[]{a}))); Assert.That(json,Does.Not.Contain(rows[0].message));
                Assert.That(compact.policy.blockedCount,Is.EqualTo(1)); Assert.That(compact.policy.classifications,Is.Empty); Assert.That(compact.policy.fingerprints,Is.Empty);
                var read=FlowCaptureEvidenceReader.ReadPolicy(json,root,()=>{}); var error=read.classifications.Single(c=>c.disposition=="blocked");
                Assert.That(error.record.stackTrace,Is.EqualTo(rows[1].stackTrace)); Assert.That(error.record.firstLine,Is.EqualTo(rows[1].firstLine)); Assert.That(error.record.lastLine,Is.EqualTo(rows[1].lastLine));
                var bytes=File.ReadAllBytes(a.path); bytes[Array.IndexOf(bytes,(byte)'b')]=(byte)'z'; File.WriteAllBytes(a.path,bytes);
                Assert.Throws<InvalidDataException>(()=>FlowCaptureEvidenceReader.ReadPolicy(json,root,()=>{}));
            } finally {File.Delete(a.path);Directory.Delete(root);}
        }
    }
}
