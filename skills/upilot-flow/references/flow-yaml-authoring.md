# Author Flow cases in YAML

Native YAML can express the same supported control nodes and policies as native
JSON. Use [control-flow authoring](flow-control-flow-authoring.md) and
[policies and fixtures](flow-policies-fixtures.md) for complete advanced examples;
these do not change the distinct concise-action YAML importer contract below.

Read [the shared Flow contract](automation-steps.md) and
[the JSON walkthrough](flow-json-authoring.md) for the common Case, Selection,
binding and validation model. JSON is the default for new cases; choose YAML when
requested or preferred by the project. YAML changes how a plan is written, not
who executes it or when its parameters must be checked.

[Case design](flow-case-authoring.md) and [Suite composition](flow-suite-authoring.md)
apply equally to native YAML. The complete multi-Case example is
[shipping-suite.flow.yaml](../assets/flow-authoring/shipping-suite.flow.yaml),
equivalent to its JSON sibling. Concise action YAML retains its separate importer.

## Use the complete native YAML example

[shipping.flow.yaml](../assets/flow-authoring/shipping.flow.yaml) expresses the
same native FlowPlan v2 definition as
[shipping.flow.json](../assets/flow-authoring/shipping.flow.json). Both use the
teaching [shipping Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt).
Reuse compiled project Steps first. Deliberately add/compile the teaching Steps
only if needed; installing this Skill does not register them or run the example.

Save the file as `Assets/FlowCases/shipping.flow.yaml`, or another path under the
configured Flow Runner case root. The default root is `Assets`. The lowercase
`.flow.yaml` suffix enables discovery; plain `.yaml` and `.flow.yml` do not.

The full native document includes `format: upilot.flow`, `schemaVersion: 2`,
`budget`, `caseDefinitions` and `suite`. Its Case `shipping-fee` defines a
Normal quote/assert sequence and an empty Finally because these teaching Steps
own no resources. The two Selection input sets are:

```yaml
suite:
  - selectionId: shipping/below
    caseId: shipping-fee
    inputs:
      subtotal: 9999
      expectedFee: 800
  - selectionId: shipping/threshold
    caseId: shipping-fee
    inputs:
      subtotal: 10000
      expectedFee: 0
```

This excerpt is not a standalone plan; copy the complete asset. Native v2 uses
`suite[].inputs` for these data sets and does not accept `dataRows`, `rowId`
or `rowIds`. Case parameter schema/defaults and Step argument schemas have the
same meaning in JSON and YAML.

The quote has explicit static `subtotal: 0`, `baseFee: 800`, `freeFrom: 10000`
arguments, with `subtotal` overridden by a Case input binding. The assertion has
valid static `actual: 0` and `expected: 0` arguments, then binds the real values:

```yaml
bindings:
  actual:
    output:
      nodeId: quote
      scope: currentCase
      path: /fee
  expected:
    input:
      name: expectedFee
```

Required static fields must remain schema-valid even when bound. Known input
values are checked during preflight; an unknown future output is recorded in
`deferredChecks` and its real value checked by the executor before consumption.
An expected/actual mismatch belongs in the assertion Step's execution, not in
its pure parameter validation.

The complete sample keeps explicit Action/cleanup timeouts and a 500000 ms total
cap, including the framework's dispatch, evidence and reporting reserves. YAML
does not bypass the compiler's whole-plan budget verification.

## Write predictable JSON-compatible YAML

Use UTF-8, one document, spaces for indentation, string mapping keys and ordinary
JSON-compatible values. The native reader rejects duplicate keys, merge keys,
anchors/aliases, explicit YAML tags and multiple documents. Do not use these to
share nodes or parameter blocks.

Unquoted `true` and `false` are booleans; `null` or an empty scalar is null;
JSON-shaped numeric tokens are numbers. Quoted scalars remain strings. Quote a
value such as `"10000"` only when the target schema expects a string: the quote
Step requires an integer. Avoid YAML-specific numeric or boolean spellings and
implicit date assumptions. Preserve integer minor currency units in this example.

Native YAML import owns `source` and `sourceMap`; do not author these reserved
metadata fields into the YAML. The importer records source identity and location
mapping. The authored JSON/YAML examples have equivalent test semantics; their
raw file hashes and imported source metadata are different and need not match.

## Validate the exact YAML source

Discover the current semantic tools, then call `unity_flow_validate`:

```json
{
  "request": {
    "sourceFormat": "yaml",
    "sourcePath": "Assets/FlowCases/shipping.flow.yaml"
  }
}
```

Use exactly one source path or source text. Add
`"selectionIds": ["shipping/below"]` to validate only that authored Selection;
omitted/null means all, while `[]` and unknown IDs are errors. The C# equivalent
is the same awaited `ValidateFlowSourceAsync` request with `sourceFormat = "yaml"`.

The source validator uses the native YAML importer, then the same FlowPlan
compiler and Step argument-validation contract as JSON. It checks YAML syntax,
native plan definitions, static schemas and decidable effective business-parameter
rules. It does not execute Steps or create a run. Read `ok`, `started`,
`argumentsComplete`, `deferredChecks`, execution capability and diagnostic
stage/code/path as described in [the JSON guide](flow-json-authoring.md).
YAML diagnostics include source line/column when available; zero means unknown.

A manual Flow Runner scan catalogs the file; validation failures remain visible.
Explicitly revalidate after correction. Execution still requires the ordinary
fresh admission and one official Start followed by observation of original IDs.
Valid syntax and a valid parameter combination do not establish a passing run.

## Distinguish native plans from concise action YAML

UPilot also supports a concise `steps/action` YAML authoring form, with action
aliases, optional fixtures and inline/CSV/JSON data. It is a different input
grammar from this guide's native `caseDefinitions/suite` YAML. A `.flow.yaml`
suffix identifies a candidate file; renaming a concise example does not turn it
into a native plan accepted by the source validator.

For concise action YAML, use the dedicated aggregate `unity_flow_yaml_import`
contract `upilot.flow.yaml-import/4`. Supply exact selected `sources` with their
paths, Base64 bytes and SHA256 digests, plus
`options.configurationPolicy=project-defaults`; follow the current tool schema
and [the YAML client reference](flow.md). Freeze external data paths, bytes and
hashes, selected data, fixture policy and complete budgets. Do not infer directory
selection, reread mutable data after import, or build a separate Case execution loop.

Native YAML byte import has contract `upilot.flow.yaml-import/3` and
`sourceFormat=native-yaml`. These version numbers identify the current two input
contracts; they do not mean that native YAML should be rewritten as concise YAML.
An import never starts a run or acquires a fixture. Inspect diagnostics and the
complete returned authored plan, validate that plan through the official Flow
contract, then submit it once when execution is requested. Source receipts,
frozen data and returned Case/Selection identities must remain consistent.

Choose the native teaching YAML when learning direct JSON/YAML equivalence.
Choose concise action YAML only when its registered mappings and dedicated import
workflow are appropriate. Neither requires NUnit attributes to describe a Flow Case.
