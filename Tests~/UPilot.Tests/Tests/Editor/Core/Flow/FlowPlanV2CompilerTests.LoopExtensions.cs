using System;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowPlanV2CompilerTests
    {
        private static string WithLoopFields(string loop, string fields) => loop.Substring(0, loop.Length - 1) + fields + "}";
        private static FlowBoundedLoop FirstLoop(FlowCompileResult result)
        {
            Assert.That(result.Ok, Is.True, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
            return (FlowBoundedLoop)result.Plan.Cases[0].Normal;
        }










    }
}
