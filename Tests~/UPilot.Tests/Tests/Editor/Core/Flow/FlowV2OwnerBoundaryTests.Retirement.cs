using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static void RetiredWrite(Fixture fixture, string kind, string run, string instance)
        {
            switch (kind)
            {
                case "checkpoint": fixture.Executor.SaveCheckpoint(run, instance, "{\"injected\":true}"); break;
                case "shared": fixture.Executor.SaveSharedValue(run, instance, "injected", "true"); break;
                case "output": fixture.Executor.PublishOutput(run, instance, "value", "99"); break;
                default: throw new ArgumentException(nameof(kind));
            }
        }












    }
}
