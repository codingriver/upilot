using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static string SingleCaseHandoffRequest(int protocol, string groupId)
        {
            if (protocol == 1) return Request;
            var request = FlowJsonCodec.ParseObject(BoundaryFixtureRequest());
            FlowJsonSchema.Property(request, "selection").Elements().Last().Remove();
            var group = FlowJsonSchema.Property(request, "fixtureGroups").Elements().Single();
            FlowJsonCodec.SetProperty(group, "selectionIds", FlowJsonCodec.ParseJson("[\"row0\"]"));
            FlowJsonCodec.SetProperty(group, "groupId", FlowJsonCodec.ParseJson("\"" + groupId + "\""));
            FlowJsonCodec.SetProperty(request, "name", FlowJsonCodec.ParseJson("\"" + groupId + "\""));
            return FlowCanonicalJson.Write(request);
        }


    }
}
