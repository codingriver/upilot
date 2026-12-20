using System.Collections;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowLocatorScopeTestWindow : EditorWindow { }

    public sealed class FlowLocatorScopeTests
    {
        [Test]
        public void SelectorAncestorsStayInsideTheSuppliedRoot()
        {
            var outer = new VisualElement { name = "outer" };
            var root = new VisualElement { name = "scope" };
            var child = new Label("Inside") { name = "inside" };
            child.AddToClassList("item");
            outer.Add(root);
            root.Add(child);
            var finder = new ElementFinder();
            var compiler = new SelectorCompiler();

            foreach (string selector in new[] { "#inside", ".item", "Label", "#scope > #inside", "#scope .item" })
                Assert.That(finder.Find(compiler.Compile(selector), root, false).Element, Is.SameAs(child), selector);
            Assert.That(finder.Find(compiler.Compile("#scope"), root, false).Element, Is.SameAs(root));
            foreach (string selector in new[] { "#outer #inside", "#outer > #scope > #inside", "#outer #scope" })
                Assert.That(finder.Exists(compiler.Compile(selector), root, false), Is.False, selector);
        }

        [UnityTest]
        public IEnumerator MissingElementDoesNotMatchSiblingOrOtherWindowPanel()
        {
            FlowLocatorScopeTestWindow first = null, second = null;
            try
            {
                first = ScriptableObject.CreateInstance<FlowLocatorScopeTestWindow>();
                second = ScriptableObject.CreateInstance<FlowLocatorScopeTestWindow>();
                var scope = new VisualElement { name = "scope" };
                var local = new Label("Local") { name = "local" };
                scope.Add(local);
                first.rootVisualElement.Add(scope);
                first.rootVisualElement.Add(new Label("Sibling") { name = "sibling" });
                second.rootVisualElement.Add(new Label("Other window") { name = "other-window" });
                first.Show();
                second.Show();
                yield return null;
                Assert.That(first.rootVisualElement.panel, Is.Not.Null);
                Assert.That(second.rootVisualElement.panel, Is.Not.Null);
                Assert.That(second.rootVisualElement.panel, Is.Not.SameAs(first.rootVisualElement.panel));

                var finder = new ElementFinder();
                var compiler = new SelectorCompiler();
                Assert.That(finder.Find(compiler.Compile("#local"), scope, false).Element, Is.SameAs(local));
                Assert.That(finder.Exists(compiler.Compile("#sibling"), scope, false), Is.False);
                Assert.That(finder.Exists(compiler.Compile("#other-window"), scope, false), Is.False);
                Assert.That(finder.Exists(compiler.Compile("#other-window"), first.rootVisualElement, false), Is.False);
                Assert.That(finder.Exists(compiler.Compile("#other-window"), second.rootVisualElement, false), Is.True);
            }
            finally
            {
                if (second != null) second.Close();
                if (first != null) first.Close();
            }
        }
    }
}
