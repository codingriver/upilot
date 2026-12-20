# Flow execution-cost validation

Use this procedure only for execution-cost changes or requested measurements.
Follow [canonical acceptance and project identity](../../upilot-acceptance/references/acceptance.md) and the
[Flow Skill](../../../../skills/upilot-flow/SKILL.md) for plan execution. Paths are repository-relative.

For Flow execution-cost work, freeze the authored plan, inputs, budgets and environment before editing.
Use `Tests~/UPilot.Tests/Tests/Flow/Cases/Core/flow-execution-cost-contracts.flow.json` for direct
contracts, `flow-execution-mode-boundary.flow.json` for repeated mode/reload boundaries, and
`flow-execution-cost.flow.json` for the same short/long repeated benchmark before and after changes.
These plans use the official Flow owner; they do not authorize resets or service maintenance.
Collect full declared artifacts and the original terminal Operation result. The read-only
`scripts/flow_execution_cost_report.py BEFORE AFTER --before-status BEFORE_STATUS --after-status AFTER_STATUS --output RESULT`
verifies bytes/hashes, plan shape, complete Case outcomes, cleanup and evidence, then compares
admission-to-cleanup and admission-to-next-admission timings. Preserve dropped-sample and history-growth
results; local callback speed alone cannot establish end-to-end improvement. Only then run the
targeted representative business cases required by the change, retaining their original assertions and budgets.
