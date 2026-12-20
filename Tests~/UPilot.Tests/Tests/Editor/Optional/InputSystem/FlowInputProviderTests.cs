using System;
using System.Linq;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Providers.InputSystem.Tests
{
    public sealed class FlowInputProviderTests
    {
        [Test]
        public void ConstructionAndUnsupportedKeyDoNotAcquireNativeResources()
        {
            var backend = new ControlledBackend();
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                Assert.That(session.TryPressKey(KeyCode.None), Is.False);
                Assert.That(backend.SetupCount, Is.Zero);
                Assert.That(backend.CreateCount, Is.Zero);
                Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.NotAcquired));
            }
            Assert.That(backend.TeardownCount, Is.Zero);
        }

        [Test]
        public void RepeatedReadinessAndDisposeAcquireAndReleaseOneFixture()
        {
            var backend = new ControlledBackend();
            var session = new FlowInputSession(new InputSystemFlowInputDriver(backend));
            try
            {
                session.EnsureReady();
                session.EnsureReady();
                Assert.That(session.IsReady, Is.True);
                Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Pending));
                Assert.That(backend.SetupCount, Is.EqualTo(1));
                Assert.That(backend.CreateCount, Is.EqualTo(1));
            }
            finally { session.Dispose(); }
            session.Dispose();
            Assert.That(backend.TeardownCount, Is.EqualTo(1));
            Assert.That(session.IsReady, Is.False);
            Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Released));
        }

        [Test]
        public void ThrowingSetupRemainsUnverifiedAndIsNeverReplayedOrBlindlyTornDown()
        {
            var expected = new InvalidOperationException("setup gate failure");
            var backend = new ControlledBackend { SetupFailure = expected };
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                ExpectFailure("set up the input fixture");
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.EnsureReady()), Is.SameAs(expected));
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.EnsureReady()), Is.SameAs(expected));
                Assert.That(backend.SetupCount, Is.EqualTo(1));
                Assert.That(backend.CreateCount, Is.Zero);
                Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Unverified));
            }
            Assert.That(backend.TeardownCount, Is.Zero);
        }

        [Test]
        public void DeviceCreationFailureReleasesConfirmedFixtureAndKeepsOriginalFailure()
        {
            var expected = new InvalidOperationException("device creation failure");
            var backend = new ControlledBackend { CreateFailure = expected };
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                ExpectFailure("create the input devices");
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.EnsureReady()), Is.SameAs(expected));
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.EnsureReady()), Is.SameAs(expected));
                Assert.That(backend.TeardownCount, Is.EqualTo(1));
                Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Released));
            }
            Assert.That(backend.CreateCount, Is.EqualTo(1));
            Assert.That(backend.TeardownCount, Is.EqualTo(1));
        }

        [Test]
        public void InitializationAndCleanupFailurePreservePrimaryCauseAndFailedRelease()
        {
            var expected = new InvalidOperationException("device creation primary");
            var backend = new ControlledBackend
            {
                CreateFailure = expected,
                TeardownFailure = new InvalidOperationException("cleanup secondary"),
            };
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                ExpectFailure("create the input devices");
                ExpectFailure("release the input fixture");
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.EnsureReady()), Is.SameAs(expected));
                Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Failed));
                Assert.That(expected.StackTrace, Does.Contain(nameof(ControlledBackend.CreateDevices)));
            }
            Assert.That(backend.TeardownCount, Is.EqualTo(1));
        }

        [Test]
        public void KeyDispatchFailureIsNotReplayedAndStillReleasesOwnedFixture()
        {
            var expected = new InvalidOperationException("uncertain dispatch");
            var backend = new ControlledBackend { KeyFailure = expected };
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                ExpectFailure("dispatch a key");
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.TryPressKey(KeyCode.A)), Is.SameAs(expected));
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.TryPressKey(KeyCode.A)), Is.SameAs(expected));
                Assert.That(backend.KeyCount, Is.EqualTo(1));
                Assert.That(session.IsReady, Is.False);
            }
            Assert.That(backend.TeardownCount, Is.EqualTo(1));
        }

        [Test]
        public void TextDispatchFailureIsNotRetried()
        {
            var expected = new InvalidOperationException("uncertain text dispatch");
            var backend = new ControlledBackend { TextFailure = expected };
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                ExpectFailure("dispatch text");
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.SendText("abc")), Is.SameAs(expected));
                Assert.That(Assert.Throws<InvalidOperationException>(() => session.SendText("abc")), Is.SameAs(expected));
                Assert.That(backend.TextCount, Is.EqualTo(1));
            }
        }

        [Test]
        public void ThrowingReleaseReportsFailureAndIsNotRepeated()
        {
            var expected = new InvalidOperationException("release failure");
            var backend = new ControlledBackend { TeardownFailure = expected };
            var session = new FlowInputSession(new InputSystemFlowInputDriver(backend));
            session.EnsureReady();
            ExpectFailure("release the input fixture");
            Assert.That(Assert.Throws<InvalidOperationException>(() => session.Dispose()), Is.SameAs(expected));
            session.Dispose();
            Assert.That(backend.TeardownCount, Is.EqualTo(1));
            Assert.That(session.ReleaseState, Is.EqualTo(FlowInputReleaseState.Failed));
        }

        [TestCase(KeyCode.A, Key.A)]
        [TestCase(KeyCode.LeftControl, Key.LeftCtrl)]
        public void ExistingKeyMappingDispatchesOneNativeKey(KeyCode source, Key expected)
        {
            var backend = new ControlledBackend();
            using (var session = new FlowInputSession(new InputSystemFlowInputDriver(backend)))
            {
                Assert.That(session.TryPressKey(source), Is.True);
                Assert.That(backend.KeyCount, Is.EqualTo(1));
                Assert.That(backend.LastKey, Is.EqualTo(expected));
            }
        }

        [Test]
        public void NativeSessionDeliversTextAndRestoresOriginalKeyboard()
        {
            Keyboard previous = Keyboard.current;
            string received = string.Empty;
            var driver = new InputSystemFlowInputDriver();
            using (var session = new FlowInputSession(driver))
            {
                session.EnsureReady();
                Keyboard owned = driver.Keyboard;
                owned.onTextInput += OnText;
                try
                {
                    session.SendText("ab");
                    Assert.That(session.TryPressKey(KeyCode.A), Is.True);
                    Assert.That(received, Is.EqualTo("ab"));
                    Assert.That(owned.aKey.isPressed, Is.False);
                }
                finally { owned.onTextInput -= OnText; }
            }
            Assert.That(driver.ReleaseState, Is.EqualTo(FlowInputReleaseState.Released));
            Assert.That(Keyboard.current, Is.SameAs(previous));
            void OnText(char value) => received += value;
        }

        [Test]
        public void BaseAssemblyHasNoOptionalSdkAndProviderHasNoLegacyFlowDependency()
        {
            string[] editorReferences = typeof(FlowInputSession).Assembly.GetReferencedAssemblies().Select(item => item.Name).ToArray();
            Assert.That(editorReferences, Does.Not.Contain("UPilot.Flow"));
            Assert.That(editorReferences, Does.Not.Contain("UPilot.Editor"));
            Assert.That(editorReferences.Any(name => name.StartsWith("Unity.InputSystem", StringComparison.Ordinal)), Is.False);
            Assert.That(editorReferences.Any(name => name.StartsWith("Unity.UI.TestFramework", StringComparison.Ordinal)), Is.False);
            Assert.That(editorReferences.Any(name => name.StartsWith("nunit", StringComparison.OrdinalIgnoreCase)), Is.False);
            string[] providerReferences = typeof(InputSystemFlowInputDriver).Assembly.GetReferencedAssemblies().Select(item => item.Name).ToArray();
            Assert.That(providerReferences, Does.Not.Contain("UPilot.Flow"));
            Assert.That(providerReferences, Does.Not.Contain("UPilot.Editor"));
        }

        private static void ExpectFailure(string operation) =>
            LogAssert.Expect(LogType.Exception, new Regex("(?s)" + Regex.Escape("Flow InputSystem failed to " + operation + ".")
                + @".*System\.InvalidOperationException: .*ControlledBackend\."));

        private sealed class ControlledBackend : IInputSystemBackend
        {
            public int SetupCount, CreateCount, TeardownCount, KeyCount, TextCount;
            public Exception SetupFailure, CreateFailure, TeardownFailure, KeyFailure, TextFailure;
            public Key LastKey;
            public Keyboard Keyboard => null;
            public Mouse Mouse => null;
            public void SetUpFixture() { SetupCount++; if (SetupFailure != null) throw SetupFailure; }
            public void CreateDevices() { CreateCount++; if (CreateFailure != null) throw CreateFailure; }
            public void TearDownFixture() { TeardownCount++; if (TeardownFailure != null) throw TeardownFailure; }
            public void PressKey(Key key) { KeyCount++; LastKey = key; if (KeyFailure != null) throw KeyFailure; }
            public void SendText(string text) { TextCount++; if (TextFailure != null) throw TextFailure; }
        }
    }
}
