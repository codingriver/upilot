using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowControlReducerTests
    {
        private static FlowBoundedLoop ExtendedLoop(string id, FlowNode body, FlowNode probe = null, long? timeout = 1000, int count = 2)
            => new(id, count, "{}", probe, body, 10000, timeout, true);


















    }
}
