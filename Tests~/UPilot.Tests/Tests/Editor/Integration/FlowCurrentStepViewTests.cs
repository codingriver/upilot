using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowCurrentStepViewTests
    {
        private const string Prefix = "[测试] [6/12]";

        [TestCase(-1, "—")]
        [TestCase(0, "00:00")]
        [TestCase(9, "00:09")]
        [TestCase(65, "01:05")]
        [TestCase(3599, "59:59")]
        [TestCase(3600, "1:00:00")]
        [TestCase(3661, "1:01:01")]
        [TestCase(90000, "25:00:00")]
        public void FormatsElapsedTimeWithoutWrappingAtAnHourOrADay(long seconds, string expected)
        {
            Assert.That(FlowCurrentStepView.FormatElapsed(seconds), Is.EqualTo(expected));
        }

        [Test]
        public void FitsEachWidthFromTheFullTitleAndKeepsTheProgress()
        {
            const string title = "途中锁敌与接回原路点";
            string Fit(int width) => FlowCurrentStepView.FitTitle(Prefix, title, width, text => text.Length);

            Assert.That(Fit(Prefix.Length + 7), Is.EqualTo(Prefix + " 途中锁..."));
            Assert.That(Fit(Prefix.Length + 4), Is.EqualTo(Prefix + " ..."));
            Assert.That(Fit(Prefix.Length), Is.EqualTo(Prefix));
            Assert.That(Fit(Prefix.Length + 1 + title.Length), Is.EqualTo(Prefix + " " + title));
            Assert.That(FlowCurrentStepView.FitTitle(Prefix, "", 100, text => text.Length), Is.EqualTo(Prefix));
        }

        [TestCase("🚀🚀后续很长的测试名", "🚀")]
        [TestCase("e\u0301e\u0301后续很长的测试名", "e\u0301")]
        public void TruncationPreservesCompleteTextElements(string title, string first)
        {
            string result = FlowCurrentStepView.FitTitle(Prefix, title, Prefix.Length + 7, text => text.Length);
            Assert.That(result, Is.EqualTo(Prefix + " " + first + "..."));
        }
    }
}
