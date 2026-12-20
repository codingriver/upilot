"""Check the shipped tracing lesson through the canonical Editor. Validation only, never Start."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys


REPO = Path(__file__).resolve().parents[2]
SOURCE = "skills/upilot-flow/assets/flow-authoring/scoped-observations.flow.json"


def validate(request, label, port):
    command = [sys.executable, str(Path(__file__).with_name("p0_acceptance_call.py")), "--project", "UPilotTest",
               "--port", str(port), "--tool", "unity_flow_validate", "--args", json.dumps({"request": request}),
               "--output", f"skill-scoped-example-{label}.json"]
    run = subprocess.run(command, cwd=REPO, env={**os.environ, "PYTHONPATH": str(REPO / "upilotserver~/src")},
                         capture_output=True, text=True, encoding="utf-8")
    if run.returncode:
        raise SystemExit(f"Canonical validation unavailable; inspect the original observation: {run.stdout.strip()}")
    receipt = Path(json.loads(run.stdout)["path"])
    result = json.loads(receipt.read_text(encoding="utf-8"))["result"]
    print(f"{label}: {receipt}")
    if not result["ok"] or result["data"].get("started") is not False:
        raise SystemExit("Validation did not return a no-start result")
    return result["data"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, required=True, help="Verified canonical project's MCP HTTP port")
    args = parser.parse_args()
    plan = json.loads((REPO / SOURCE).read_text(encoding="utf-8"))
    actual = validate({"sourceFormat": "json", "sourcePath": "Packages/io.github.codingriver.upilot/" + SOURCE},
                      "positive", args.port)
    if actual.get("ok") is not True or not actual.get("planHash"):
        raise SystemExit(f"Example failed actual Step preflight: {actual.get('diagnostics')}")
    case = next(case for case in plan["caseDefinitions"] if case["caseId"] == "zero")
    release = next(node for node in case["normal"]["children"] if node["stepId"] == "upilot.tracer_uninstall")
    release["bindings"]["sessionId"]["output"]["path"] = "/missingSession"
    negative = validate({"sourceFormat": "json", "sourceText": json.dumps(plan)}, "bad-output", args.port)
    if negative.get("ok") is not False or not any(d.get("code") == "FLOW_OUTPUT_UNDECLARED"
                                                   for d in negative.get("diagnostics", [])):
        raise SystemExit(f"Expected original compiler to reject the undeclared output: {negative.get('diagnostics')}")
    print("Valid plan and invalid binding distinguished. No execution, probe installation or timing was tested.")


if __name__ == "__main__":
    main()
