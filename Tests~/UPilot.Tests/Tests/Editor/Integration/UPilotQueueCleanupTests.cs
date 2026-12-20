using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotQueueCleanupTests
    {


        [Test]
        public void MissingDisconnectedOrIncompleteSnapshotIsNotEmpty()
        {
            Assert.That(UPilotQueueWindow.IsVerifiedEmpty(null), Is.False);
            var state = new UPilotQueueWindow.Snapshot { items = new UPilotQueueWindow.Row[0] };
            Assert.That(UPilotQueueWindow.IsVerifiedEmpty(state), Is.False);
            state.connected = true;
            Assert.That(UPilotQueueWindow.IsVerifiedEmpty(state), Is.False);
            state.complete = true;
            Assert.That(UPilotQueueWindow.IsVerifiedEmpty(state), Is.True);
            state.isStale = true;
            Assert.That(UPilotQueueWindow.IsVerifiedEmpty(state), Is.False);
        }




    }
}
