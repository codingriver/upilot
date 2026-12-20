using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public class UPilotTestSelectionTests
    {




        public class TypeNode { public string FullName { get; set; } }
        public class Node
        {
            public string FullName { get; set; }
            public string Name { get; set; }
            public bool IsSuite { get; set; }
            public bool IsTestAssembly { get; set; }
            public bool HasChildren => Children.Any();
            public string RunState { get; set; }
            public object Method { get; set; }
            public int TestCaseCount { get; set; }
            public TypeNode TypeInfo { get; set; }
            public string[] Categories { get; set; } = Array.Empty<string>();
            public IEnumerable<Node> Children { get; set; } = Array.Empty<Node>();
        }

        private static Node Tree() => new Node
        {
            IsSuite = true, IsTestAssembly = true, Name = "Fixture.dll",
            Children = new[]
            {
                new Node { IsSuite = true, TypeInfo = new TypeNode { FullName = "Demo.First" }, Children = new[]
                {
                    new Node { FullName = "Demo.First.One" },
                    new Node { FullName = "Demo.First.Cases(\"a.b\")" },
                } },
                new Node { IsSuite = true, TypeInfo = new TypeNode { FullName = "Demo.Second" }, Children = new[]
                {
                    new Node { FullName = "Demo.Second.Two" },
                } },
            },
        };

        [Test]
        public void ExactSelectorsUnionDeduplicatesAndReportsEachMatch()
        {
            var result = UPilotTestService.ResolveTestSelection(Tree(), "EditMode",
                new[] { "Demo.First.One", "Demo.Second.Two", "Missing" },
                new[] { "Demo.First", "Demo.First" });
            Assert.That(result.tests, Has.Count.EqualTo(3));
            Assert.That(result.selectors.ConvertAll(item => item.matchedCount), Is.EqualTo(new[] { 1, 1, 0, 2 }));
            Assert.That(result.unmatchedSelectors.ConvertAll(item => item.selector), Is.EqualTo(new[] { "Missing" }));
            Assert.That(result.duplicateSelectors.ConvertAll(item => item.selector), Is.EqualTo(new[] { "Demo.First" }));
            Assert.That(result.selectionValid, Is.False);
            Assert.That(result.assemblies, Is.EqualTo(new[] { "Fixture.dll" }));
        }































        public enum FakeMode { EditMode, PlayMode }
        private static Node MethodTree(string assembly = "Fixture.dll", string state = "Explicit") => new Node
        {
            IsSuite = true, IsTestAssembly = true, Name = assembly, FullName = assembly,
            Children = new[] { new Node
            {
                IsSuite = true, FullName = "Demo.Parameterized", RunState = "Runnable",
                TypeInfo = new TypeNode { FullName = "Demo.Parameterized" },
                Children = new[] { new Node
                {
                    IsSuite = true, FullName = "Demo.Parameterized.Cases", Method = new object(),
                    TestCaseCount = 2, RunState = state,
                    Children = new[]
                    {
                        new Node { FullName = "Demo.Parameterized.First", RunState = "Runnable" },
                        new Node { FullName = "Demo.Parameterized.Second", RunState = "Runnable" }
                    }
                } }
            } }
        };

        private static string[] RunnerNames(TestListResultPayload selection) =>
            ((FakeFilter)UPilotTestService.CreateSelectionFilters(selection, typeof(FakeFilter), typeof(FakeMode)).GetValue(0)).testNames;











        public class FakeFilter
        {
            public FakeMode testMode;
            public string[] testNames;
            public string[] assemblyNames;
        }































        private static TestRunResultPayload CreateSnapshotWithEvictedCompletion()
        {
            var source = new TestRunResultPayload();
            Assert.That(UPilotTestService.RecordLeafCompletion(source, "leaf-a", "Fixture.A", "Failed"), Is.True);
            return EvictEventsAndRoundTrip(source);
        }

        private static TestRunResultPayload EvictEventsAndRoundTrip(TestRunResultPayload source)
        {
            // Model a full retained window of starts for other leaves; completed
            // results survive both event eviction and persistence/Domain Reload.
            long after = source.nextEventSequence;
            source.events = Enumerable.Range(1, 10000).Select(index => new TestRunEventPayload
            {
                sequence = after + index, kind = "test_started", leafKey = "other-" + index,
            }).ToList();
            source.nextEventSequence = after + 10000;
            source.earliestEventSequence = after + 1;
            source.eventsTruncated = true;
            return UnityEngine.JsonUtility.FromJson<TestRunResultPayload>(UnityEngine.JsonUtility.ToJson(source));
        }


    }
}
