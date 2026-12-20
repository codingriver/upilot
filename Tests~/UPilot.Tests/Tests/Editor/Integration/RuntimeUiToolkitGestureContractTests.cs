using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiToolkitGestureContractTests
    {
        static void Check(IFlowStep step, string fields = "", bool valid = true,
            string backend = "uitoolkit", string element = "shop")
        {
            string json = "{'backend':'" + backend + "','target':{'scenePath':'Assets/Test.unity','hierarchy':['Root']}" +
                (element == null ? "" : ",'elementName':'" + element + "'") +
                (fields == "" ? "" : "," + fields) + "}";
            Assert.That(step.Validate("", "", "", json.Replace((char)39, (char)34)),
                Does.Contain(valid ? "\"ok\":true" : "\"ok\":false"), json);
        }

        [Test] public void AllGesturesValidateWithoutSceneAccess()
        {
            Check(new RuntimeUiDragStep(), "'endElementName':'slot'");
            Check(new RuntimeUiSwipeStep(), "'direction':'up'");
            Check(new RuntimeUiScrollStep(), "'deltaY':-1");
            Check(new RuntimeUiScrollToStep(), "'mode':'item','itemElementName':'row'");
            Check(new RuntimeUiLongPressStep());
            Check(new RuntimeUiDoubleClickStep());
        }

        [Test] public void AllObservationsSupportWaitAndAssert()
        {
            foreach (var step in new IFlowStep[] { new RuntimeUiWaitStep(), new RuntimeUiAssertStep() })
            {
                foreach (string key in new[] { "scrollVelocityX", "scrollVelocityY", "horizontalNormalizedPosition", "verticalNormalizedPosition" })
                    Check(step, "'condition':'" + key + "','expected':0");
                Check(step, "'condition':'scrollSettled'");
                foreach (string key in new[] { "inViewport", "fullyInViewport" })
                    Check(step, "'condition':'" + key + "','scrollElementName':'container'");
            }
        }

        [Test] public void MissingAndBlankNamesFail()
        {
            Check(new RuntimeUiLongPressStep(), "", false, element: null);
            Check(new RuntimeUiSwipeStep(), "'direction':'up'", false, element: " ");
            Check(new RuntimeUiDragStep(), "'endElementName':''", false);
        }

        [Test] public void BackendSpecificTargetsCannotMix()
        {
            Check(new RuntimeUiLongPressStep(), "", false, "ugui");
            Check(new RuntimeUiDragStep(), "'endElementName':'slot'", false, "ugui", null);
            Check(new RuntimeUiScrollToStep(), "'mode':'item','itemTarget':{'hierarchy':['Root']}", false);
        }

        [Test] public void InvalidGestureBoundsFail()
        {
            Check(new RuntimeUiSwipeStep(), "'direction':'up','distance':1", false);
            Check(new RuntimeUiDoubleClickStep(), "'intervalMs':300", false);
            Check(new RuntimeUiScrollStep(), "'deltaX':0", false);
            Check(new RuntimeUiLongPressStep(), "'durationMs':0", false);
        }

        [Test] public void PositioningModesAreExclusive()
        {
            Check(new RuntimeUiScrollToStep(), "'mode':'normalized','vertical':1");
            Check(new RuntimeUiScrollToStep(), "'mode':'item','vertical':1,'itemElementName':'a'", false);
            Check(new RuntimeUiScrollToStep(), "'mode':'normalized','itemElementName':'a'", false);
        }

        [Test] public void OnlyViewportConditionsTakeAList()
        {
            Check(new RuntimeUiWaitStep(), "'condition':'inViewport'", false);
            Check(new RuntimeUiAssertStep(), "'condition':'scrollSettled','scrollElementName':'list'", false);
        }

        [Test] public void TmpRemainsUnsupportedAndUguiStillValid()
        {
            Check(new RuntimeUiWaitStep(), "'condition':'scrollSettled'", false, "tmp", null);
            Check(new RuntimeUiLongPressStep(), "", false, "tmp", null);
            Check(new RuntimeUiLongPressStep(), "", true, "ugui", null);
        }

        [Test] public void ModeResourceAndMetadataArePreserved()
        {
            var info = ((IFlowStepMetadataProvider)new RuntimeUiDragStep()).DescribeMetadata();
            Assert.That(info.allowedModes, Is.EqualTo(new[] { "play" }));
            Assert.That(info.resourceClaims, Does.Contain("runtimeUiInput"));
            Assert.That(info.argumentSchema, Does.Contain("endElementName"));
            Assert.That(info.outputSchema, Does.Contain("releaseVerified"));
        }
    }
}
