using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
namespace CodingRiver.UPilot.Tests
{
    [FlowStep("test.performance.round_report",Description="Emit deterministic report-only samples, without running a profiler.")]
    public sealed class TimingReportFixtureStep : FlowObjectStepBase
    {
        private string resource;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Integer("rounds",min:1,max:4,required:true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            int rounds=(int)FlowArgumentReader.Read(context.Arguments,Arguments).Integer("rounds");
            var p=new TimingPopulation("Fixture","ms/call",rounds); p.Declare("unobserved");
            for(int i=1;i<=rounds;i++)p.Add("draw",i,i==4?100:i);
            p.Add("draw",1,1); var t=new TimingTables();string md=t.Render(p);
            if(md.Contains("第 4 轮均值") || !md.Contains("第 "+Math.Min(3,rounds)+" 轮均值") || (rounds<=3)!=(t.DetailCsv==null)
                || rounds==4 && (!md.Contains("21.40 | 5 | 100.00 | 100.00") || !t.DetailCsv.Contains("\"4\",\"Observed\",\"1\",\"100.00\"")))
                throw new InvalidOperationException("Round statistic contract mismatch");
            string rows=string.Join(",",Enumerable.Range(1,rounds).Select(i=>"{\"round\":"+i+",\"duration\":"+(i==4?100:i)+"}"));
            string json="{\"version\":1,\"runId\":\""+phase.RunId+"\",\"populations\":[{\"scenario\":\"Fixture\",\"unit\":\"ms/call\",\"coverage\":\"Complete\",\"rounds\":"+rounds+",\"points\":[{\"name\":\"draw\",\"samples\":[{\"round\":1,\"duration\":1},"+rows+"]}]}]}";
            resource=ProposeJsonArtifact(phase.RunId,phase.InstanceId,"rounds","performance.timings","Logs/UPilot/Flow/TimingFixtures/"+phase.RunId+".json",json).ResourceId;
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var r=ObserveResource(phase.RunId,phase.InstanceId,resource); if(!string.IsNullOrEmpty(r.ErrorCode))throw new InvalidOperationException(r.ErrorCode);
            if(r.Terminal && r.Verified)Succeed();
        }
    }
}
