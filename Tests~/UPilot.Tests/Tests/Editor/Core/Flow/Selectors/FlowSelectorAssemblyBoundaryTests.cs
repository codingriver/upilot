using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // These pure parsers must work without the old runner, Unity types or optional providers.
    public sealed class FlowSelectorAssemblyBoundaryTests
    {
        [Test]
        public void SelectorChildAndPseudoCoordinatesRetainTheirOriginalMeaning()
        {
            var expression = new SelectorCompiler().Compile("#panel > .item:first-child");
            Assert.That(expression.Segments.Count, Is.EqualTo(3));
            Assert.That(expression.Segments[0].TokenType, Is.EqualTo(SelectorTokenType.Id));
            Assert.That(expression.Segments[1].Combinator, Is.EqualTo(SelectorCombinator.Child));
            Assert.That(expression.Segments[2].TokenType, Is.EqualTo(SelectorTokenType.Pseudo));
        }


    }
}
