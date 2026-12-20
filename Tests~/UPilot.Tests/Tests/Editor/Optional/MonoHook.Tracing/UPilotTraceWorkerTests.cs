// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotTraceWorkerTests
    {
        [Test]
        public void WriterSlotsAreBoundedAndOverflowRemainsVisible()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-trace-" + Guid.NewGuid().ToString("N"));
            try
            {
                for (int i = 0; i < 32; i++)
                    Assert.That(UPilotTraceWorkerTransport.ClaimWriterSlot(directory), Is.EqualTo(i));
                Assert.That(UPilotTraceWorkerTransport.ClaimWriterSlot(directory), Is.EqualTo(-1));
                Assert.That(UPilotTraceWorkerTransport.ClaimWriterSlot(directory), Is.EqualTo(-1));
                Assert.That(Directory.GetFiles(directory, "*.claim").Length, Is.EqualTo(32));
                Assert.That(File.Exists(Path.Combine(directory, "writer-limit-reached")), Is.True);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Test]
        public void ReceiptRequiresExactProjectAndLiveProcessIdentity()
        {
            Type owner = typeof(UPilotTraceWorkerTransport);
            Type receiptType = owner.GetNestedType("Applied", BindingFlags.NonPublic);
            object receipt = Activator.CreateInstance(receiptType, true);
            Action<string, object> set = (name, value) => receiptType.GetField(name).SetValue(receipt, value);
            Func<bool> valid = () => (bool)owner.GetMethod("ValidReceipt", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new[] { receipt });
            using (var process = Process.GetCurrentProcess())
            {
                set("captureId", Guid.NewGuid().ToString("N"));
                set("projectPath", Path.GetFullPath(Path.Combine(Application.dataPath, "..")));
                set("editorProcessId", process.Id);
                long started = process.StartTime.ToUniversalTime().Ticks;
                set("editorStarted", started);
                set("active", true);
                Assert.That(valid(), Is.True);
                set("editorStarted", started - 1);
                Assert.That(valid(), Is.False, "PID alone must never accept a stale owner.");
                set("editorStarted", started);
                set("projectPath", Path.Combine(Path.GetTempPath(), "other-project"));
                Assert.That(valid(), Is.False);
                set("projectPath", Path.GetFullPath(Path.Combine(Application.dataPath, "..")));
                set("captureId", "../foreign");
                Assert.That(valid(), Is.False);
                set("captureId", Guid.NewGuid().ToString("N"));
                set("active", false);
                Assert.That(valid(), Is.False);
            }
        }

        [Test]
        public void CleanupUninstallsOnlyOwnedInstancesInReverseOrder()
        {
            var calls = new List<string>();
            var first = new CleanupProbe("first", calls);
            var second = new CleanupProbe("second", calls);
            var third = new CleanupProbe("third", calls);
            var foreign = new CleanupProbe("foreign", calls);
            var providers = new List<IUPilotMonoHookPointProvider> { first, second, third };
            var context = new UPilotMonoHookContext(new UPilotMonoHookFactory(), new UPilotMonoHookEventSink(), Application.unityVersion);

            UPilotTraceWorkerTransport.CleanupWorkerProviders(providers, context);

            Assert.That(calls, Is.EqualTo(new[] { "third", "second", "first" }));
            Assert.That(providers, Is.Empty);
            Assert.That(new[] { first, second, third }.All(provider => !provider.IsInstalled), Is.True);
            Assert.That(new[] { first, second, third }.All(provider => ReferenceEquals(provider.LastContext, context)), Is.True);
            Assert.That(foreign.IsInstalled, Is.True, "A provider outside the owned list must remain installed.");
            Assert.That(foreign.UninstallCalls, Is.Zero);
        }

        [Test]
        public void CleanupContinuesAfterFailuresAndRetainsOnlyStillInstalledProviders()
        {
            var calls = new List<string>();
            var first = new CleanupProbe("first", calls);
            var retainedFailure = new CleanupProbe("retained-result-" + Guid.NewGuid().ToString("N"), calls)
                { FailResult = true, RemainInstalled = true };
            var retainedThrow = new CleanupProbe("retained-throw-" + Guid.NewGuid().ToString("N"), calls)
                { Throw = true, RemainInstalled = true };
            var releasedFailure = new CleanupProbe("released-result-" + Guid.NewGuid().ToString("N"), calls)
                { FailResult = true };
            var releasedThrow = new CleanupProbe("released-throw-" + Guid.NewGuid().ToString("N"), calls)
                { Throw = true };
            var last = new CleanupProbe("last", calls);
            var providers = new List<IUPilotMonoHookPointProvider>
                { first, retainedFailure, retainedThrow, releasedFailure, releasedThrow, last };
            var context = new UPilotMonoHookContext(new UPilotMonoHookFactory(), new UPilotMonoHookEventSink(), Application.unityVersion);
            foreach (var failure in new[] { releasedThrow, releasedFailure, retainedThrow, retainedFailure })
                LogAssert.Expect(LogType.Exception, new Regex(Regex.Escape(failure.Name)));

            UPilotTraceWorkerTransport.CleanupWorkerProviders(providers, context);

            Assert.That(calls, Is.EqualTo(new[]
                { last.Name, releasedThrow.Name, releasedFailure.Name, retainedThrow.Name, retainedFailure.Name, first.Name }));
            Assert.That(providers, Is.EqualTo(new IUPilotMonoHookPointProvider[] { retainedFailure, retainedThrow }));
            Assert.That(retainedFailure.IsInstalled, Is.True);
            Assert.That(retainedThrow.IsInstalled, Is.True);
            Assert.That(new[] { first, releasedFailure, releasedThrow, last }.All(provider => !provider.IsInstalled), Is.True);
            Assert.That(new[] { first, retainedFailure, retainedThrow, releasedFailure, releasedThrow, last }
                .All(provider => provider.UninstallCalls == 1 && ReferenceEquals(provider.LastContext, context)), Is.True);
        }

        [Test]
        public void CompleteLineCursorPreservesPartialUtf8AcrossBoundedPumpsAndAppends()
        {
            var utf8 = new UTF8Encoding(false, true);
            byte[] first = utf8.GetBytes("资源😀\n");
            byte[] second = utf8.GetBytes("第二行\n");
            var cursor = new UPilotTraceWorkerTransport.ReadCursor();
            using (var stream = new MemoryStream())
            {
                stream.Write(first, 0, 2); // EOF inside the first UTF8 character.
                int budget = 100;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out int oversized), Is.Empty);
                Assert.That(oversized, Is.Zero);
                Assert.That(cursor.Offset, Is.EqualTo(2));
                Assert.That(cursor.Pending.Count, Is.EqualTo(2));
                Assert.That(budget, Is.EqualTo(98));

                stream.Position = stream.Length;
                stream.Write(first, 2, 5); // The next pump ends inside the four-byte emoji.
                budget = 5;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out oversized), Is.Empty);
                Assert.That(oversized, Is.Zero);
                Assert.That(cursor.Offset, Is.EqualTo(7));
                Assert.That(cursor.Pending.Count, Is.EqualTo(7));
                Assert.That(budget, Is.Zero);

                stream.Position = stream.Length;
                stream.Write(first, 7, first.Length - 7);
                stream.Write(second, 0, second.Length);
                budget = first.Length - 7;
                var lines = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out oversized);
                Assert.That(lines, Is.EqualTo(new[] { "资源😀" }));
                Assert.That(oversized, Is.Zero);
                Assert.That(cursor.Offset, Is.EqualTo(first.Length));
                Assert.That(cursor.Pending, Is.Empty);
                Assert.That(budget, Is.Zero);

                budget = 2;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out oversized), Is.Empty);
                Assert.That(cursor.Offset, Is.EqualTo(first.Length + 2));
                Assert.That(cursor.Pending.Count, Is.EqualTo(2));
                budget = 100;
                lines = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out oversized);
                Assert.That(lines, Is.EqualTo(new[] { "第二行" }));
                Assert.That(oversized, Is.Zero);
                Assert.That(cursor.Offset, Is.EqualTo(first.Length + second.Length));
                Assert.That(cursor.Pending, Is.Empty);
                Assert.That(cursor.Discard, Is.False);
                Assert.That(budget, Is.EqualTo(100 - (second.Length - 2)));

                budget = 10;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 1, ref budget, out oversized), Is.Empty);
                Assert.That(budget, Is.EqualTo(10), "Already consumed bytes must not be reread on later pumps.");
            }
        }

        private sealed class CleanupProbe : IUPilotMonoHookPointProvider
        {
            internal readonly string Name;
            private readonly List<string> _calls;
            internal bool FailResult;
            internal bool Throw;
            internal bool RemainInstalled;
            internal int UninstallCalls;
            internal UPilotMonoHookContext LastContext;
            public bool IsInstalled { get; private set; } = true;

            internal CleanupProbe(string name, List<string> calls) { Name = name; _calls = calls; }
            public UPilotMonoHookSupport CheckSupport(UPilotMonoHookContext context) => UPilotMonoHookSupport.Supported();
            public UPilotMonoHookInstallResult Install(UPilotMonoHookContext context) => UPilotMonoHookInstallResult.Unchanged();
            public UPilotMonoHookInstallResult Uninstall(UPilotMonoHookContext context)
            {
                _calls.Add(Name);
                UninstallCalls++;
                LastContext = context;
                IsInstalled = RemainInstalled;
                if (Throw) throw new InvalidOperationException(Name);
                return FailResult ? UPilotMonoHookInstallResult.Failed(Name) : UPilotMonoHookInstallResult.Succeeded();
            }
        }
    }
}
