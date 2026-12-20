// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using CodingRiver.UPilot.MemoryExplorer;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests.MemoryExplorer
{
    public sealed class MemoryWireTests
    {
        [TestCase("memory.capabilities", "capabilities")]
        [TestCase("memory.status", "capabilities")]
        [TestCase("memory.start", "status")]
        [TestCase("memory.query", "status")]
        [TestCase("memory.object", "status")]
        [TestCase("memory.status", "status")]
        [TestCase("memory.cancel", "status")]
        [TestCase("memory.close", "status")]
        [TestCase("memory.acquire", "status")]
        [TestCase("memory.results", "page")]
        public void EveryRouteKeepsConcretePayloadAtTheRealProtocolEnvelope(string command, string kind)
        {
            object value = kind == "capabilities" ? (object)new MemoryCapabilities { enabled = true, reason = "fixture" }
                : kind == "page" ? new MemoryPage { queryId = "query-fixture", items = new[] { new MemoryRow { key = "3:7", name = "fixture-row" } } }
                : new MemoryTaskStatus { taskId = "task-fixture", status = "completed", terminal = true };
            string json = null; Type selectedType = null;
            Task Serialize<T>(T payload)
            { selectedType = typeof(T); json = JsonUtility.ToJson(new ResultMessage<T> { name = command, payload = payload }); return Task.CompletedTask; }
            Task sent = MemoryWireResponse.Send(value, p => Serialize(p), p => Serialize(p), p => Serialize(p));
            Assert.That(sent.IsCompleted, Is.True);
            Assert.That(selectedType, Is.EqualTo(value.GetType()));
            Assert.That(json, Does.Not.Contain("\"payload\":{}"));
            Assert.That(json, Does.Contain(kind == "capabilities" ? "\"enabled\":true" : kind == "page" ? "fixture-row" : "task-fixture"));
        }
    }
}
