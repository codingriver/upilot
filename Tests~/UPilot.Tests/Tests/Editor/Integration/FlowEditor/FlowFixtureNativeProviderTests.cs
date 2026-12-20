using System;
using System.Collections;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CodingRiver.UPilot.Tests;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Editor.Tests
{
    public sealed class FixtureNativeProviderWindow : EditorWindow { }
    // Direct native-port tests prove real Unity calls/readbacks. Core ownership is covered separately.
    public sealed class FixtureNativeScenario
    {
        public readonly EditorWindowFixtureResources Provider;
        public string HostFacts = "{}", SessionFacts = "{}";
        public readonly string RunId = Guid.NewGuid().ToString("N"), ActivationId = Guid.NewGuid().ToString("N");
        private readonly string _acquisition, _close, _handle;
        private readonly string[] _frozenClose;
        private int _ordinal;
        public int GuardCalls;
        public FixtureNativeScenario(EditorWindowFixtureResources provider, string acquisition = "CreateOwned", string close = "CloseOwned",
            string handle = "", string[] frozenClose = null)
        { Provider = provider; _acquisition = acquisition; _close = close; _handle = handle; _frozenClose = frozenClose ?? Array.Empty<string>(); }
        private static XElement String(string value) => new("root", new XAttribute("type", "string"), value);
        public FlowNativeResourceRequest Request(FlowNativeResourceKind kind, string arguments = "{}")
        {
            var host = FlowJsonCodec.ParseObject("{}");
            FlowJsonCodec.SetProperty(host, "typeName", String(typeof(FixtureNativeProviderWindow).AssemblyQualifiedName));
            FlowJsonCodec.SetProperty(host, "acquisitionPolicy", String(_acquisition)); FlowJsonCodec.SetProperty(host, "closePolicy", String(_close));
            FlowJsonCodec.SetProperty(host, "windowHandle", String(_handle));
            var payload = FlowJsonCodec.ParseObject("{}");
            FlowJsonCodec.SetProperty(payload, "host", host); FlowJsonCodec.SetProperty(payload, "arguments", FlowJsonCodec.ParseObject(arguments));
            FlowJsonCodec.SetProperty(payload, "providerId", String(Provider.ProviderId)); FlowJsonCodec.SetProperty(payload, "uiSessionProviderId", String(Provider.UiProviderId));
            FlowJsonCodec.SetProperty(payload, "templateKey", String("ticket-" + _ordinal));
            FlowJsonCodec.SetProperty(payload, "hostFacts", FlowJsonCodec.ParseObject(HostFacts)); FlowJsonCodec.SetProperty(payload, "uiSessionFacts", FlowJsonCodec.ParseObject(SessionFacts));
            FlowJsonCodec.SetProperty(payload, "closeFrozenHandles", new XElement("root", new XAttribute("type", "array"), _frozenClose.Select(String)));
            return new FlowNativeResourceRequest(RunId, "native-provider-test", ActivationId,
                RunId + "/fixture/" + ActivationId + "/resource/" + kind + "/main", kind, FlowCanonicalJson.Write(payload), long.MaxValue);
        }
        public FlowNativeResourceObservation Call(FlowNativeResourceKind kind, FlowNativeResourceOperation operation, string arguments = "{}", bool expectVerified = true)
        {
            var request = Request(kind, arguments);
            var phase = new FlowCommittedResourcePhase(request, operation, ActivationId + "/fixture-phase/" + _ordinal++, kind == FlowNativeResourceKind.Host ? HostFacts : SessionFacts);
            var observed = Provider.ExecuteCommitted(phase, () => GuardCalls++);
            if (kind == FlowNativeResourceKind.Host) HostFacts = observed.FactsJson; else SessionFacts = observed.FactsJson;
            if (expectVerified) Assert.That(observed.Verified && observed.Terminal, Is.True, observed.NativeError?.ToString() ?? observed.ErrorCode);
            return observed;
        }
        public EditorWindow OwnedWindow => Resources.FindObjectsOfTypeAll<FixtureNativeProviderWindow>().SingleOrDefault(window => window != null
            && EditorWindowFixtureResources.WindowHandle(window) == FlowJsonSchema.Property(FlowJsonCodec.ParseObject(HostFacts), "windowHandle")?.Value);
    }
    public sealed class FlowFixtureNativeProviderTests
    {
        [UnityTest]
        public IEnumerator NewlyShownOwnedHostCentersAndAnExistingHostKeepsItsPosition()
        {
            var owner = new FixtureNativeScenario(new EditorWindowFixtureResources("placement-owner"));
            EditorWindow window = null;
            try
            {
                owner.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                owner.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create);
                window = owner.OwnedWindow;
                owner.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show);
                yield return null;

                var mainWindow = EditorGUIUtility.GetMainWindowPosition();
                Assert.That(Vector2.Distance(window.position.center, mainWindow.center), Is.LessThan(3f));

                var moved = window.position;
                moved.x -= 40;
                window.position = moved;
                yield return null;
                moved = window.position;
                Assert.That(Vector2.Distance(moved.center, mainWindow.center), Is.GreaterThan(20f));

                owner.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show);
                Assert.That(window.position, Is.EqualTo(moved));

                var borrower = new FixtureNativeScenario(new EditorWindowFixtureResources("placement-borrower"),
                    "BorrowExact", "Detach", EditorWindowFixtureResources.WindowHandle(window));
                borrower.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                borrower.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show);
                yield return null;
                Assert.That(window.position, Is.EqualTo(moved));

                owner.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned);
                Assert.That(window == null, Is.True);
            }
            finally
            {
                EditorWindowTestCleanup.Close(window);
            }
        }
    }
}
