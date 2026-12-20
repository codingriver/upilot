using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiGestureContractTests
    {
        const string Prefix = "{\"backend\":\"ugui\",\"target\":{\"scenePath\":\"Assets/Scene.unity\",\"hierarchy\":[\"Root\"]},";
        [TestCase("\"direction\":\"up\"", true)]
        [TestCase("\"direction\":\"left\",\"distance\":1", false)]
        [TestCase("\"direction\":\"down\",\"steps\":1", false)]
        [TestCase("\"direction\":\"other\"", false)]
        public void SwipeValidationIsPure(string fields, bool valid)
        {
            var step = new RuntimeUiSwipeStep();
            Assert.That(step.Validate("", "", "", Prefix + fields + "}"), Does.Contain(valid ? "\"ok\":true" : "\"ok\":false"));
            var metadata = ((IFlowStepMetadataProvider)step).DescribeMetadata();
            Assert.That(metadata.resourceClaims, Does.Contain("runtimeUiInput"));
            Assert.That(metadata.allowedModes, Is.EqualTo(new[] { "play" }));
        }

        [Test]
        public void RejectsMissingOrMixedTargetsAndInvalidWindows()
        {
            void Reject(IFlowStep step, string fields) =>
                Assert.That(step.Validate("", "", "", Prefix + fields + "}"), Does.Contain("\"ok\":false"));
            Reject(new RuntimeUiDragStep(), "\"durationMs\":500");
            Reject(new RuntimeUiScrollStep(), "\"deltaY\":0");
            Reject(new RuntimeUiScrollToStep(), "\"mode\":\"item\",\"vertical\":0");
            Reject(new RuntimeUiScrollToStep(), "\"mode\":\"normalized\",\"horizontal\":2");
            Reject(new RuntimeUiDoubleClickStep(), "\"intervalMs\":300");
            Reject(new RuntimeUiLongPressStep(), "\"durationMs\":0");
            Reject(new RuntimeUiWaitStep(), "\"condition\":\"inViewport\"");
        }
    }
}
