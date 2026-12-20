// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Linq;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Real built-in read-only validators registered through the same explicit project-action SDK.
    /// These are package examples, not evidence of external project pipeline integration.</summary>
    internal sealed class AssetBuiltinValidationAction : AssetProjectAction<AssetVerificationParameters>
    {
        private readonly string mode;
        internal AssetBuiltinValidationAction(string mode) { this.mode = mode; }
        public override AssetProjectActionInfo Describe() => new AssetProjectActionInfo {
            id = mode == "subassets" ? "builtin.verify_subasset_identities" : "builtin.verify_sprite_replacement",
            version = "1", label = mode == "subassets" ? "验证资源和子资源身份" : "验证 Sprite 替换后置条件",
            parameterSchema = AssetExecutionJson.Schema<AssetVerificationParameters>(), supportsPreview = false,
            modes = new[] { "EditMode" }, executionTimeoutSeconds = 120,
            effects = "Read-only supported asset/Prefab validation", knownIndirectEffects = "Temporary Prefab contents are loaded and released; no save",
            outputs = "Verified in-memory identity rows", triggersImport = false, triggersCompilation = false, callsExternal = false,
            inputScope = "Explicit frozen Assets paths; this built-in callback is read-only",
            outputScope = "In-memory verified identity/result rows only; no assets or reports written",
            cancellation = "Stop at original operation boundary; release only owned Prefab contents; no retry"
        };
        protected override void Validate(AssetVerificationParameters p)
        {
            p.mode = mode;
            p.paths = AssetOperationAssets.Expand(p.paths, p.recursive,
                path => mode == "subassets" || path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
            if (p.paths.Length == 0) throw new ArgumentException("Validation action requires at least one supported asset.");
            p.recursive = false;
            if (mode == "sprite_replacement" && (p.source == null || p.target == null)) throw new ArgumentException("Explicit source and target Sprite identities required.");
        }
        protected override IEnumerator Preview(AssetOperationContext context, AssetVerificationParameters p) { yield break; }
        protected override IEnumerator Execute(AssetOperationContext context, AssetVerificationParameters p) =>
            new AssetVerificationAdapter().Preview(context, AssetExecutionJson.Write(p));
        protected override IEnumerator Verify(AssetOperationContext context, AssetVerificationParameters p)
        {
            context.Boundary();
            if (!p.paths.All(path => context.Items.Any(row => row.assetPath == path && row.status == "verified")))
                throw new InvalidOperationException("Registered validator did not produce verified evidence for every frozen path.");
            yield break;
        }
    }
}
