using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Tests
{
    [FlowStep("acceptance.flow_capture_positions", Subtitle = "Capture 左闭右开、UTF-8、多行与定界读取")]
    public sealed class FlowCapturePositionContractStep : FlowObjectStepBase
    {
        // Reads outside the declared window are a hard failure, even if the filter would hide them.
        private sealed class Window : MemoryStream
        {
            internal long Floor, Limit, BytesRead;
            internal Window(byte[] bytes) : base(bytes, false) { }
            private void Check(int n) { if (Position < Floor || n > Limit - Position) throw new InvalidOperationException("Read escaped capture window"); }
            public override int ReadByte() { Check(1); BytesRead++; return base.ReadByte(); }
            public override int Read(byte[] b, int off, int n) { Check(n); int actual=base.Read(b,off,n); BytesRead+=actual; return actual; }
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            using var data = new MemoryStream();
            FlowUnityLogFormat.Start(data,"S","owner"); long line = 2;
            CapturePosition Position(long seq) => new CapturePosition("S","S:0",seq,line,data.Position);
            void Write(long seq,string text,string stack) => line += FlowUnityLogFormat.Write(data,new FlowConsoleRecord {sequence=seq,logType="Log",message=text,stackTrace=stack});
            Write(0,new string('x', 256*1024), "irrelevant prefix");
            var start2 = Position(1); Write(1,"二号\r\n第二行", "堆栈\nA"); Write(2,"another\rline", "");
            var end2 = Position(3); var start3 = Position(3); Write(3,"三号 🚀", "尾\r"); var end3 = Position(4);
            using var view = new Window(data.ToArray());
            void Assert(bool value) { if (!value) throw new InvalidDataException("FLOW_BOOKMARK_CONTRACT"); }
            List<long> Scan(CapturePosition a, CapturePosition b)
            {
                view.Floor=a.FileByteOffset; view.Limit=b.FileByteOffset; view.BytesRead=0; var records = new List<long>();
                FlowUnityLogFormat.ScanRange(view,a,b,row => { records.Add(row.sequence); if (row.sequence==1) Assert(row.message=="二号\r\n第二行" && row.stackTrace=="堆栈\nA"); }, () => {});
                Assert(view.BytesRead==a.ByteLengthTo(b)); return records;
            }
            var two=Scan(start2,end2); Assert(two.Count==2 && two[0]==1 && two[1]==2 && end2.FileLineAtCursor-start2.FileLineAtCursor==9);
            // The digest covers precisely [start,end), including UTF-8 framing bytes, never the prefix.
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            FlowUnityLogFormat.ScanRange(view,start2,end2,null,null,digest:hash);
            using var expected=SHA256.Create();
            Assert(FlowUnityLogFormat.Hex(hash.GetHashAndReset())==FlowUnityLogFormat.Hex(expected.ComputeHash(data.GetBuffer(),(int)start2.FileByteOffset,(int)start2.ByteLengthTo(end2))));
            var three=Scan(start3,end3); Assert(three.Count==1 && three[0]==3 && start3.ByteLengthTo(end2)==0);
            Assert(Scan(end3,end3).Count==0 && end3.FileByteOffset==data.Length);
            void Invalid(Action work) { try { work(); } catch (InvalidDataException) { return; } throw new Exception("Invalid bookmark accepted"); }
            Invalid(() => end2.ByteLengthTo(start2)); Invalid(() => start2.ByteLengthTo(new CapturePosition("T","S:0",3,20,data.Length)));
            Invalid(() => start2.ByteLengthTo(new CapturePosition("S","S:1",3,20,data.Length)));
            Invalid(() => Scan(start2,new CapturePosition("S","S:0",3,end2.FileLineAtCursor+1,end2.FileByteOffset)));
            // A Case that acquired Capture after a prefix gets a separate evidence digest without
            // rereading that prefix. Full seal + exact suffix are derived from the very same bytes.
            using var fullHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var suffixHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            data.Position=0;
            FlowUnityLogFormat.ScanLocated(data,0,data.Length,1,"S","owner",null,null,fullHash,null,long.MaxValue,null,start3.FileByteOffset,suffixHash);
            Assert(FlowUnityLogFormat.Hex(fullHash.GetHashAndReset())==FlowUnityLogFormat.Hex(expected.ComputeHash(data.GetBuffer(),0,(int)data.Length)));
            string suffix=FlowUnityLogFormat.Hex(suffixHash.GetHashAndReset());
            Assert(suffix==FlowUnityLogFormat.Hex(expected.ComputeHash(data.GetBuffer(),(int)start3.FileByteOffset,(int)start3.ByteLengthTo(end3))));
            // Same byte length and valid UTF-8: an altered body must not attest as the sealed range.
            var changed=data.ToArray(); changed[changed.Length-2]=(byte)'X'; // the ASCII CR immediately before the framing LF
            using var altered=new MemoryStream(changed);
            FlowUnityLogFormat.ScanRange(altered,start3,end3,null,null,digest:suffixHash);
            Assert(suffix!=FlowUnityLogFormat.Hex(suffixHash.GetHashAndReset()));
            Succeed();
        }
    }
}
