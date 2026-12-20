# macOS candidate packaging

`Mac Server Candidate Validation` builds native Apple Silicon and Intel candidates on
GitHub Actions. These candidates are **ad-hoc signed and not notarized**. They do not
require an installed Python interpreter to run. This is packaging/protocol validation;
it is not Mac Unity installation, Editor acceptance, or a published release.

## Build and verify

Run on the requested native architecture with Python 3.11, the repository's frozen
runtime dependencies, and PyInstaller 6.22.3. Generate the declared Skill outputs first.
The build requires the exact checked-out commit and matching package/Python versions;
it does not change either version or publish anything.

```bash
python skills/upilot-mcp/scripts/render_skill_pack.py --write
python upilotserver~/deploy/build_server_macos.py \
  --architecture arm64 --commit "$(git rev-parse HEAD)" \
  --output-dir artifacts~/macos-build/dist --report artifacts~/macos-build/build.json
python upilotserver~/deploy/verify_macos_runtime.py \
  --archive artifacts~/macos-build/dist/upilot-mcp-server-<version>-macos-arm64.zip \
  --manifest artifacts~/macos-build/dist/manifest-macos-arm64.json \
  --architecture arm64 --commit "$(git rev-parse HEAD)" \
  --output-dir artifacts~/macos-runtime
```

Use `x64` for Intel. The archive contains `upilot-mcp-server/`, an executable worker,
its dependencies and manifest-declared Skills, and `bundle.json`. The `.zip.sha256`
file and candidate manifest bind the complete archive. Do not copy Windows native
bundle footer metadata into Mach-O or rename a Windows EXE as a Mac binary.

The ZIP preserves Unix modes and relative symbolic links. A generic extractor that
loses either property can break the worker. `macos_bundle.extract_bundle` is a bounded
reference verifier, not the production Unity installer. It rejects unsafe paths,
ambiguous member names, unsupported modes/types, hash mismatches and escaping/cyclic
links before publishing a restored directory. It never replaces an existing target.

For manual evaluation, restore with a Unix ZIP extractor that preserves symbolic
links and executable permissions, inspect the expected archive SHA256, then invoke
`upilot-mcp-server/upilot-mcp-server --version`. A manual extraction is not the same
as passing the full verifier. Gatekeeper can reject an unnotarized download; this
workflow does not remove quarantine attributes or claim trusted public distribution.

## Signing for public distribution

Local builds and the candidate workflow use ad-hoc signing. For public
distribution, Apple uses Developer ID to identify the publisher and notarization
to issue a Gatekeeper ticket. Sign the Mach-O worker and its embedded libraries
with Developer ID Application, enable the hardened runtime, include a secure
timestamp, and submit the final ZIP bytes. A ZIP carries signed code and can be
notarized. Apple cannot staple the ticket to the ZIP or to this standalone CLI
binary. A stapled disk image or installer package is a separate delivery option
if first launch must work offline.
[Apple: Creating distribution-signed code](https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac) ·
[Apple: Customizing the notarization workflow](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow)

The current Unity ZIP installer and candidate verifier require an observed ad-hoc
signature. To accept public builds, both need a Developer ID verification path
that binds the expected publisher and checks the signature before worker
execution. Keep the final ZIP digest bound to the manifest and verify Gatekeeper
with a quarantined download on a clean Mac. The build machine needs a Developer
ID Application certificate and corresponding private key, plus credentials for
Apple's notarization service.

## Actions evidence

The independent workflow runs automatically for matching development-branch pushes
and relevant pull requests, and supports manual dispatch once registered. It has
read-only repository permissions and does not touch the existing Windows release
workflow or tag/release policy.

- Build jobs: macOS 15 ARM64 and Intel; native OS/Python architecture, free space,
  read-only Darwin C ABI probe, targeted contracts, all Mach-O dependency architectures,
  minimum OS declarations, strict ad-hoc signatures and exact worker version.
- Fresh jobs: macOS 15 and 26 on both architectures, consuming the original ZIP bytes
  from the same workflow run. No binary is rebuilt in a verification job.
- Runtime evidence: archive/inventory/permissions/links, Unicode/space paths, isolated
  real HTTP/WS processes, simulated Bridge protocol, exact process/port observations,
  CLI compatibility and cleanup results. Only verifier-owned resources are stopped.

Artifact names contain purpose, target, commit and attempt. Candidate artifacts include
ZIP/checksum/manifest; separate build/runtime artifacts retain reports and failure logs.
They expire after 14 days. Download identified artifacts before expiry if evidence needs
longer retention. Observe every job's conclusion; an uploaded ZIP alone is not a passing
candidate. Reports explicitly identify simulated Bridge and `unityAcceptance=not_run`.

## C# installation and cache preparation

The production `Editor/Core/UPilotMacServerBundle*.cs` implementation reads the same
ZIP contract, validates the complete inventory and SHA256, restores permissions and
relative links, and prepares an immutable per-archive cache under
`~/Library/Caches/UPilot/RuntimeCache/macos/<architecture>/<archiveSha256>/`.
It checks worker architecture, ad-hoc signature and version before atomically publishing
its private staging directory. Concurrent attempts validate the winning directory;
warm preparation verifies the existing contents. Damaged caches are retained and
rejected. Read-only entry resolution never unpacks or repairs a cache.

The Unity integration retains the original distribution path in configuration and
uses the prepared worker for execution. It validates a downloaded bundle against the
accepted manifest and archive hash. Existing Windows bundle behavior is retained.
Preparation and verification run on workers under the caller's fixed deadline.
Managed process verification and stop behavior are described below.

`Tests~/MacDistribution.Tests~/MacDistribution.Tests.csproj` is a standalone .NET
test host linking these exact production source files. The Actions runtime matrix
tests actual Unix permissions, links, native ABI, cold/warm/concurrent preparation,
corruption rejection and controlled cancellation. It then installs the original
candidate ZIP through C# and passes that worker to `verify_macos_runtime.py
--prepared-worker` for real process/HTTP/stdio/simulated Bridge checks. The Python
verifier reads this prepared tree without unpacking it again or owning its cleanup.
Reports use `installer=externally_prepared_runtime`; the C# test report records the
installer source and its own cache scenarios. These tests do not run Unity.

```bash
dotnet test 'Tests~/MacDistribution.Tests~/MacDistribution.Tests.csproj' \
  --configuration Release --logger 'trx;LogFileName=mac-distribution.trx' \
  --results-directory artifacts~/mac-distribution
```

Mac-only cases skip on other hosts. The same-run candidate and native ABI cases
require the `UPILOT_TEST_*` inputs configured in the workflow; missing inputs in
Actions fail rather than count as passed. See the test project's README for details.

## Running from source and stopping a managed worker

For local development the Mac Editor can use the repository's Python environment
with `upilotserver~/run_upilot_mcp.py`. Both source workers and packaged workers
use the same Mac Manager stop contract. Diagnostics use Darwin kernel process
creation times and native argv boundaries, including arguments with spaces.

For a worker started by this Editor, the Manager keeps its private launch credential
in Unity SessionState and passes it to the child in its environment. After the
authenticated Bridge exchange, the launch receipt binds the worker's process
identity, Server instance and service lifetime. A stop request uses an HMAC over
the complete request body, including the original operation, deadline, instance,
lifetime and project. The HTTP service accepts it only on a loopback connection.
Admission closes on acceptance. The Manager observes the original process identity
and both ports before completing a stop or launching a replacement.

A Unity scripting Domain Reload retains the Editor session credential. A new Editor
process, a manually launched Server, or a worker whose original credential or
identity receipt is unavailable requires its owner to exit the previous service.
If the worker's event loop is completely hung, stop remains unconfirmed under the
original deadline, and a restart cannot launch a replacement on that evidence.
A dropped HTTP reply also leaves the Manager observing the original request.
A PID alone grants no authority to send a termination signal.

The targeted Python tests in `tests/test_managed_stop.py` and
`tests/test_darwin_process.py` exercise the running source worker on an Intel Mac,
including a simulated Bridge disconnect, an unread acknowledgement, process exit
and port release. A kernel-suspended test worker rejects the original request after
its deadline once the test resumes it.

The source worker also passed a real Manager start, scripting-domain reload,
restart on the original port pair, and final stop in the repository's Unity
2022.3.62f1 project on Intel macOS 15.7.5. Two targeted EditMode tests cover
protection of an unmanaged listener and observation of a restored stop receipt.
The local evidence index is `artifacts~/macos-unity-2022/lifecycle-summary.json`.
Earlier native candidate runtime results on macOS 15/26 are recorded in
[the candidate validation run](https://github.com/codingriver/upilot/actions/runs/46826377825). Formal release
aggregation and Developer ID signing/notarization remain separate distribution work.
