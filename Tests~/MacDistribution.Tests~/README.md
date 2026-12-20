# macOS distribution contract tests

This ordinary `dotnet test` project links the production `Editor/Core/UPilotMacServerBundle*.cs`
and `MonotonicProbeBudget.cs` sources directly. It has no UnityEngine references and does not
establish Unity compilation, EditMode acceptance, or a real Unity Bridge connection.

```powershell
dotnet test 'Tests~/MacDistribution.Tests~/MacDistribution.Tests.csproj' --configuration Release --logger 'trx;LogFileName=mac-distribution.trx' --results-directory artifacts~/mac-distribution
```

Portable tests inspect real ZIP bytes with malicious inventory, payload, path and link fixtures.
Actual POSIX permissions, links, installation, concurrent callers and cache reuse require macOS.
Cancellation and expiry tests suspend the production installer inside its verification callback,
with explicit start/release gates on worker threads and a fixed observation deadline.

The Actions candidate test additionally consumes these explicit inputs:

- `UPILOT_TEST_MAC_ARCHIVE`, `UPILOT_TEST_MAC_MANIFEST`, `UPILOT_TEST_MAC_COMMIT`: the same run's immutable candidate ZIP, target manifest and source SHA.
- `UPILOT_TEST_VERIFIER_PYTHON`: Python executable from the locked verification environment.
- `UPILOT_TEST_VERIFIER_OUTPUT`: retained report directory.
- `UPILOT_TEST_MAC_ABI`: native C preflight JSON for comparison with production Darwin stat layout.

Each installation uses its own Unicode/space temporary HOME. The final executable is installed
by the linked C# implementation, reused without modification, then passed to the normal Python
runtime verifier through `--prepared-worker`. That verifier exercises HTTP/stdio and a simulated
Bridge. Finally, corruption is introduced only into the test-owned cache and must be rejected
without repair or replacement. Input artifacts and user installations are never modified.
