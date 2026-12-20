#if (UNITY_6000_3 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_3) || (UNITY_6000_4 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_4)
using System;
using System.Collections;
using System.Reflection;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowNUnitContinuationTests
    {
        private static string InvocationRefusal()
        {
            var type = typeof(FlowNUnit).Assembly.GetType("CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework.FlowNUnitInvocationProvider", true);
            object source = type.GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            return (string)type.GetMethod("CheckStartInvocation").Invoke(source, null);
        }
        // Observed inside the real Runner; no context is installed/copied by these tests.
        private sealed class Client : IFlowContinuationClient
        {
            internal int Starts, Continues;
            internal bool HoldSuppression;
            internal IDisposable HeldSuppression;
            internal readonly object Context = TestContext.CurrentTestExecutionContext;
            internal readonly object Method = TestContext.CurrentTestExecutionContext.CurrentTest;
            internal readonly object Result = TestContext.CurrentTestExecutionContext.CurrentResult;
            internal readonly FlowStartReceipt Receipt = new(FlowStartStatus.Accepted, "original-suite", "original-operation", "original-commit");
            private void Original()
            {
                Assert.That(TestContext.CurrentTestExecutionContext, Is.SameAs(Context));
                Assert.That(TestContext.CurrentTestExecutionContext.CurrentTest, Is.SameAs(Method));
                Assert.That(TestContext.CurrentTestExecutionContext.CurrentResult, Is.SameAs(Result));
                Assert.That(InvocationRefusal(), Is.Empty);
            }
            public FlowContinuationObservation StartOnce()
            {
                Original(); Starts++;
                using (FlowFixtureInvocationProviders.SuppressInvocation()) Assert.That(InvocationRefusal(), Is.Not.Empty);
                Assert.That(InvocationRefusal(), Is.Empty);
                if (HoldSuppression) HeldSuppression = FlowFixtureInvocationProviders.SuppressInvocation();
                return new FlowContinuationObservation(Receipt, false, "Running", "");
            }
            public FlowContinuationObservation ContinueOriginal()
            { Original(); Continues++; return new FlowContinuationObservation(Receipt, true, "Succeeded", ""); }
            public FlowContinuationObservation ObserveOriginal() => throw new InvalidOperationException("Unexpected extra observation call.");
        }
        [UnityTest]
        public IEnumerator RealUnityTestOwnsExactlyOneStartAndOneOriginalContinuation()
        {
            var client = new Client();
            yield return FlowNUnit.Run(client);
            Assert.That(client.Starts, Is.EqualTo(1)); Assert.That(client.Continues, Is.EqualTo(1));
            Assert.That(InvocationRefusal(), Is.Not.Empty, "Stamp never survives the original MoveNext call.");
        }
        [UnityTest]
        public IEnumerator LateSuppressionDisposeCannotRegrantOriginalInvocation()
        {
            var client = new Client { HoldSuppression = true };
            try
            {
                yield return FlowNUnit.Run(client);
                client.HeldSuppression.Dispose();
                Assert.That(InvocationRefusal(), Is.Not.Empty);
                Assert.That(client.Starts, Is.EqualTo(1)); Assert.That(client.Continues, Is.EqualTo(1));
            }
            finally { client.HeldSuppression?.Dispose(); }
        }
        [Test]
        public void OrdinaryNUnitTestCannotBorrowUnityTestContinuation()
        {
            var client = new Client(); var continuation = FlowNUnit.Run(client);
            try
            {
                Assert.That(() => continuation.MoveNext(), Throws.TypeOf<InvalidOperationException>()
                    .With.Message.EqualTo("FLOW_NUNIT_REAL_EDITMODE_UNITYTEST_REQUIRED"));
                Assert.That(client.Starts, Is.Zero); Assert.That(client.Continues, Is.Zero);
            }
            finally { (continuation as IDisposable)?.Dispose(); }
        }
    }
}
#endif
