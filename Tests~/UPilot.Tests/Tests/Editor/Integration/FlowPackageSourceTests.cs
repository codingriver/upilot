using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowPackageSourceTests
    {
        private const string Root = "Packages/io.github.codingriver.upilot.tests/Tests/Flow";

        [TestCase("Packages/example/Scenes/Test.unity")]
        [TestCase("Assets/Scenes/Test.unity")]
        public void SceneSelectorsAcceptLogicalAssetPaths(string path)
        {
            Assert.DoesNotThrow(() => FlowTargetService.ValidateScene(path, null));
        }

        [TestCase("Packages/Test.unity")]
        [TestCase("Packages/example/../Test.unity")]
        [TestCase("Packages/example//Test.unity")]
        [TestCase("C:/Scenes/Test.unity")]
        public void SceneSelectorsRejectMalformedPaths(string path)
        {
            Assert.Throws<FormatException>(() => FlowTargetService.ValidateScene(path, null));
        }

        [TestCase("Cases/Core/output-binding.flow.json", "json")]
        [TestCase("Suites/NativeSmoke.flow.yaml", "yaml")]
        [TestCase("Suites/Grouping/BattleSmoke.flow.yaml", "yaml")]
        public async Task RegisteredLocalPackageSourcesCanBeDiscoveredReadAndValidated(string relative, string format)
        {
            var paths = FlowSourcePaths.Capture();
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string source = Root + "/" + relative;
            try
            {
                var discovered = await FlowExecutionService.DiscoverFlowSourcesAsyncCore(project, Root, null,
                    CancellationToken.None, CancellationToken.None,
                    (path, token) => Task.FromResult(new FlowSourceCatalogFile { sourcePath = path }),
                    () => Array.Empty<FlowSourceCatalogFile>(), includeCode: false, sourcePaths: paths);
                Assert.That(discovered.complete, Is.True);
                Assert.That(discovered.files.Select(file => file.sourcePath), Does.Contain(source));
                var validated = await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest {
                    sourcePath = source, sourceFormat = format });
                Assert.That(validated.ok, Is.True, string.Join("; ", validated.diagnostics.Select(d => d.code + ":" + d.message)));
                Assert.That(validated.sourcePath, Is.EqualTo(source));
                Assert.That(validated.sourceSha256, Has.Length.EqualTo(64));
                Assert.That(validated.document.selection, Is.Not.Empty);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected package-source cancellation: " + error); }
        }

        [Test]
        public void MigratedSceneScriptAndRuntimeThemeRemainImportable()
        {
            const string assets = "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets";
            string scriptPath = AssetDatabase.GUIDToAssetPath("43230a1f8f61d014b99e2c9e2e8a4025");
            var script = AssetDatabase.LoadAssetAtPath<MonoScript>(scriptPath);
            Assert.That(script, Is.Not.Null);
            Assert.That(script.GetClass(), Is.EqualTo(typeof(UPilotMonoLifecycleProbe)));
            Assert.That(Resources.Load<ThemeStyleSheet>("UPilotRuntimeUiAcceptanceTheme"), Is.Not.Null);
            string scenePath = assets + "/Scenes/upilot-acceptance.unity";
            var active = SceneManager.GetActiveScene();
            var scene = SceneManager.GetSceneByPath(scenePath);
            bool opened = !scene.IsValid() || !scene.isLoaded;
            if (opened) scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            try
            {
                var objects = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).ToArray();
                Assert.That(objects.Sum(item => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(item.gameObject)), Is.Zero);
                Assert.That(objects.SelectMany(item => item.GetComponents<UPilotMonoLifecycleProbe>()).Count(), Is.EqualTo(1));
            }
            finally
            {
                if (opened) EditorSceneManager.CloseScene(scene, true);
                if (active.IsValid() && active.isLoaded) SceneManager.SetActiveScene(active);
            }
        }

        [Test]
        public void ScanDirectorySelectionRoundTripsRegisteredPhysicalAndLogicalRoots()
        {
            const string root = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/Suites";
            var paths = FlowSourcePaths.Capture();
            Assert.That(paths.SelectDirectory(Application.dataPath), Is.EqualTo("Assets"));
            Assert.That(paths.SelectDirectory(paths.Resolve(root)), Is.EqualTo(root));
            Assert.That(paths.SelectDirectory(root), Is.EqualTo(root));
            Assert.Throws<ArgumentException>(() => paths.SelectDirectory(root + "/NativeSmoke.flow.yaml"));
            Assert.Throws<ArgumentException>(() => paths.SelectDirectory("Packages/not.registered"));
            Assert.Throws<ArgumentException>(() => paths.SelectDirectory("Assets/.."));
        }

        [Test]
        public async Task RegisteredRootsRejectTraversalAndUnregisteredPackages()
        {
            string temporary = Path.Combine(Path.GetTempPath(), "upilot-package-paths-" + Guid.NewGuid().ToString("N"));
            string project = Path.Combine(temporary, "project"), package = Path.Combine(temporary, "external-package");
            await Task.Run(() => { Directory.CreateDirectory(Path.Combine(project, "Assets")); Directory.CreateDirectory(package); });
            try
            {
                var paths = new FlowSourcePaths(project, new[] { new KeyValuePair<string, string>("test.package", package) });
                Assert.That(paths.Resolve("Packages/test.package/case.flow.json"), Is.EqualTo(Path.Combine(package, "case.flow.json")));
                Assert.Throws<ArgumentException>(() => paths.Resolve("Packages/not.registered/case.flow.json"));
                Assert.Throws<ArgumentException>(() => paths.Resolve("Packages/test.package/../outside.flow.json"));
                Assert.Throws<ArgumentException>(() => paths.Resolve("Assets/../outside.flow.json"));
                Assert.Throws<ArgumentException>(() => paths.Resolve(Path.Combine(package, "case.flow.json")));
            }
            finally { await Task.Run(() => Directory.Delete(temporary, true)); }
        }

        [TestCase("Packages/not.registered/group.stepgroup.json")]
        [TestCase("Packages/not.registered/../other/group.stepgroup.json")]
        [TestCase("Assets/../Packages/not.registered/group.stepgroup.json")]
        public async Task StepGroupsCannotAliasOrEscapeRegisteredPackageRoots(string path)
        {
            var paths = FlowSourcePaths.Capture();
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string plan = "{\"caseDefinitions\":[{\"caseId\":\"example\",\"normal\":{\"kind\":\"StepGroup\",\"nodeId\":\"group\",\"path\":"
                + FlowValue.String(path).valueJson + "}}]}";
            var rejection = await Task.Run(() => Assert.Throws<FlowArgumentValidationException>(
                () => new FlowStepGroupExpander(project, default, null, paths.Resolve).Expand(plan)));
            Assert.That(rejection.Code, Is.EqualTo("FLOW_STEPGROUP_PATH_INVALID"));
            Assert.That(rejection.FieldPath, Is.EqualTo(path));
        }

        [TestCase(Root)]
        [TestCase("Assets/Tests/Flow")]
        public async Task PackageCatalogCacheRetainsLogicalPathsWithoutMakingThemExecutionEvidence(string root)
        {
            string temporary = Path.Combine(Path.GetTempPath(), "upilot-package-cache-" + Guid.NewGuid().ToString("N"));
            await Task.Run(() => Directory.CreateDirectory(Path.Combine(temporary, "Assets")));
            try
            {
                var cache = new FlowSourceCatalogCache(temporary);
                Assert.That(cache.NormalizeRoot(root), Is.EqualTo(root));
                Assert.Throws<InvalidDataException>(() => cache.NormalizeRoot("Packages/test.package/../outside"));
                Assert.That(cache.ReadMemory(), Is.Null);
                string json = root + "/Cases/example.flow.json", yaml = root + "/Suites/example.flow.yaml";
                await cache.SaveAsync(new FlowSourceCatalogCache.Snapshot {
                    rootDirectory = root, scanComplete = true,
                    paths = new[] { json, yaml.Replace('/', '\\') },
                    files = new[] {
                        new FlowSourceCatalogCache.Entry { sourcePath = json, sourceFormat = "json" },
                        new FlowSourceCatalogCache.Entry { sourcePath = yaml.Replace('/', '\\'), sourceFormat = "yaml" }
                    }
                });
                foreach (string invalid in new[] { root + "Sibling/outside.flow.json", root + "/../outside.flow.json", root + "/invalid.json" })
                    Assert.Throws<InvalidDataException>(() => cache.SaveAsync(new FlowSourceCatalogCache.Snapshot {
                        rootDirectory = root, paths = new[] { invalid }
                    }));
                cache.ForgetMemory();
                var restored = await cache.LoadAsync(root);
                Assert.That(restored.rootDirectory, Is.EqualTo(root));
                Assert.That(restored.paths, Is.EqualTo(new[] { json, yaml }));
                Assert.That(restored.files.Select(file => file.sourcePath), Is.EqualTo(new[] { json, yaml }));
                Assert.That(restored.files.All(file => file.Restore().unvalidated), Is.True);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cache cancellation: " + error); }
            finally { await Task.Run(() => Directory.Delete(temporary, true)); }
        }
    }
}
