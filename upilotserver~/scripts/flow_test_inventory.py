"""Inventory source ownership separately from actual Unity-discovered test leaves."""
import argparse
import hashlib
import json
from pathlib import Path
import re


def test_identity(assembly, full_name, mode):
    """Authored identity, independent of project, discovery domain and run receipt."""
    if not assembly or not full_name or not mode:
        return None
    authored = dict(assembly=assembly.removesuffix(".dll"), fullName=full_name, mode=mode)
    encoded = json.dumps(authored, sort_keys=True, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    return dict(**authored, stableId="test-" + hashlib.sha256(encoded).hexdigest())


def inventory(root, discoveries=(), decisions=None, results=()):
    package = root / "Tests~/UPilot.Tests"
    definitions = {}
    by_guid = {}
    for path in sorted(package.rglob("*.asmdef")):
        value = json.loads(path.read_text(encoding="utf-8-sig"))
        definitions[path.parent] = (path, value)
        meta = path.with_suffix(path.suffix + ".meta")
        if meta.exists():
            match = re.search(r"^guid: (\S+)", meta.read_text(), re.M)
            if match:
                by_guid[match[1]] = (path, value)
    for path in package.rglob("*.asmref"):
        reference = json.loads(path.read_text())["reference"]
        target = by_guid.get(reference.removeprefix("GUID:")) if reference.startswith("GUID:") else next(
            (entry for entry in definitions.values() if entry[1]["name"] == reference), None)
        if target is None:
            raise ValueError("Unresolved asmref: " + str(path))
        definitions[path.parent] = target
    sources = []
    texts = {}
    for path in sorted(package.rglob("*.cs")):
        owner = next((definitions[parent] for parent in path.parents if parent in definitions), None)
        if owner is None:
            raise ValueError("Source without an assembly owner: " + str(path))
        definition_path, definition = owner
        meta = path.with_suffix(".cs.meta")
        text = path.read_text(encoding="utf-8-sig")
        namespace = re.search(r"\bnamespace\s+([\w.]+)", text)
        fixtures = [((namespace[1] + ".") if namespace else "") + name
                    for name in re.findall(r"\bclass\s+(\w+)", text)]
        bases = {}
        for declaration in re.finditer(r"\bclass\s+(\w+)(?:\s*<[^>{}]+>)?\s*:\s*([^{}]+)\{", text):
            name = ((namespace[1] + ".") if namespace else "") + declaration[1]
            bases[name] = [re.sub(r"<.*", "", value).strip()
                           for value in declaration[2].split(",") if value.strip()]
        texts[path.relative_to(root).as_posix()] = text
        sources.append(dict(source=path.relative_to(root).as_posix(), assembly=definition["name"],
                            asmdef=definition_path.relative_to(root).as_posix(),
                            sourceSha256=hashlib.sha256(path.read_bytes()).hexdigest(),
                            metaSha256=hashlib.sha256(meta.read_bytes()).hexdigest() if meta.exists() else None,
                            mode="EditMode" if definition.get("includePlatforms") == ["Editor"] else "Runner-defined",
                            constraints=definition.get("defineConstraints", []),
                            versionDefines=definition.get("versionDefines", []),
                            sourceConditions=sorted(set(re.findall(r"^\s*#if\s+(.+)$", text, re.M))),
                            # Lexical count only: helpers/attributes/parameterized leaves are not interchangeable.
                            lexicalTestAttributeCount=len(re.findall(r"\[\s*(?:Test|TestCase|TestCaseSource|UnityTest)(?=[\s\](])", text)),
                            declaredTypes=fixtures,
                            declaredBases=bases,
                            disposition="retain-csharp", discoveryStatus="not-correlated"))
    definitions_by_name = {value["name"]: value for _, value in definitions.values()}

    def accessible_assemblies(assembly):
        pending, seen = [assembly], set()
        while pending:
            current = pending.pop()
            if current in seen:
                continue
            seen.add(current)
            for reference in definitions_by_name.get(current, {}).get("references", []):
                if reference.startswith("GUID:"):
                    target = by_guid.get(reference.removeprefix("GUID:"))
                    reference = target[1]["name"] if target else reference
                if reference in definitions_by_name:
                    pending.append(reference)
        return seen

    def method_sources(fixture, assembly, method):
        pending, seen, found = [(fixture, assembly)], set(), []
        allowed = accessible_assemblies(assembly)
        while pending:
            name, owner = pending.pop()
            if (name, owner) in seen:
                continue
            seen.add((name, owner))
            for item in sources:
                if item["assembly"] != owner or name not in item["declaredTypes"]:
                    continue
                item["discoveryStatus"] = "fixture-observed"
                if re.search(r"\b" + re.escape(method) + r"\s*(?:<[^>]+>)?\s*\(", texts[item["source"]]):
                    found.append(item["source"])
                for base in item["declaredBases"].get(name, []):
                    qualified = base if "." in base else name.rsplit(".", 1)[0] + "." + base
                    for parent in sources:
                        if parent["assembly"] in allowed and qualified in parent["declaredTypes"]:
                            pending.append((qualified, parent["assembly"]))
        return sorted(set(found))

    observed = []
    for path in discoveries:
        raw = path.read_bytes()
        envelope = json.loads(raw)
        data = envelope.get("result", envelope).get("data", {})
        mode = data.get("testMode") or envelope.get("args", {}).get("testMode")
        for leaf in data.get("selectedTests", []):
            method = leaf["fullName"][len(leaf["fixture"]) + 1:].split("(", 1)[0]
            declarations = method_sources(leaf["fixture"], leaf["assembly"].removesuffix(".dll"), method)
            observed.append(dict(**leaf, evidence=str(path.relative_to(root)),
                                 evidenceSha256=hashlib.sha256(raw).hexdigest(),
                                 selectionDomain=data.get("selectionDomain"),
                                 selectionSnapshotId=data.get("selectionSnapshotId"),
                                 requestedProject=envelope.get("requestedProject"),
                                 testIdentity=test_identity(leaf["assembly"], leaf["fullName"], mode),
                                 sourceCandidates=declarations,
                                 sourceResolution="method-candidate" if declarations else "external-or-unresolved"))
    outcomes = []
    for path in results:
        raw = path.read_bytes()
        envelope = json.loads(raw)
        records = [run.get("result") for run in envelope.get("runs", [])]
        if not records:
            records = [envelope.get("result", {}).get("data", envelope.get("result", {}))]
        for data in records:
            if not isinstance(data, dict):
                continue
            for leaf in data.get("results", []):
                # leafKey retains the Runner assembly prefix. Never invent one from
                # a globally unique-looking method name across SelectionA/B or projects.
                assembly = (leaf.get("leafKey") or "").split("/", 1)[0]
                if not assembly.endswith(".dll"):
                    assembly = None
                outcomes.append(dict(testName=leaf.get("testName"), leafKey=leaf.get("leafKey"),
                                     requestedProject=envelope.get("requestedProject") or envelope.get("projectPath") or envelope.get("project"),
                                     testIdentity=test_identity(assembly, leaf.get("testName"), data.get("testMode")),
                                     status=leaf.get("testStatus"), runGuid=data.get("runGuid"),
                                     terminal=data.get("terminal"), resultAuthoritative=data.get("resultAuthoritative"),
                                     cleanupSucceeded=data.get("cleanupSucceeded"),
                                     cleanupResourcesReleased=data.get("cleanupResourcesReleased"),
                                     evidence=path.relative_to(root).as_posix(),
                                     evidenceSha256=hashlib.sha256(raw).hexdigest()))
    result = dict(schemaVersion=2, sourceRoot="Tests~/UPilot.Tests", sourceCount=len(sources),
                assemblyCount=len({item[1]["name"] for item in definitions.values()}),
                countSemantics="Source/lexical-attribute counts are not test method or parameterized leaf counts.",
                identitySemantics="testIdentity hashes assembly/fullName/mode only; project, runGuid, leafKey and discovery domain remain separate. Missing identity facts stay null. Assembly migrations are explicit below, not retroactive changes to old reports.",
                historicalContractDenominators={"samples": 45, "actions": 65},
                sources=sources, discoveryObservations=observed, executionObservations=outcomes,
                discoveryUniqueLeafCounts={project: len({(item["assembly"], item["fullName"])
                    for item in observed if item["requestedProject"] == project})
                    for project in sorted({item["requestedProject"] for item in observed if item["requestedProject"]})},
                assemblyMigrations={
                    "UPilot.Lifecycle.Core.Tests": "UPilot.Flow.Core.Tests",
                    "UPilot.Flow.Yaml.Editor.Tests": "UPilot.Flow.Core.Tests",
                    "UPilot.Flow.Selectors.Editor.Tests": "UPilot.Flow.Core.Tests",
                    **{name: "UPilot.Editor.Tests" for name in (
                        "UPilot.Flow.Editor.Tests", "UPilot.Flow.Unity.Editor.Tests", "UPilot.Flow.IMGUI.Editor.Tests",
                        "UPilot.Flow.UIToolkit.Editor.Tests", "UPilot.Flow.UIToolkit.Selectors.Editor.Tests")}},
                businessMigrations=[
                    dict(original="ClickAction_OnLoginButton_UpdatesStatusLabel", flowCase="pilot-01-login",
                         assertions=["username alice", "password secret", "actual login click", "status equals Welcome alice", "owned window cleanup"],
                         disposition="pending-equivalence", evidence=[]),
                    dict(original="FocusSetValueAndAssertActions_WorkOnLoginWindow", flowCase="pilot-02-input-assertions",
                         assertions=["value equals bob", "login enabled"],
                         retainedProbes=["focused element identity", "disabled state"], disposition="pending-equivalence", evidence=[]),
                    dict(original="AssertVisibleTextAndWaitActions_WorkOnLoginWindow", flowCase="pilot-02-input-assertions",
                         assertions=["login visible", "status equals Idle", "status contains Id", "toast hidden"],
                         retainedProbes=["native wait", "toast wait_for_element"], disposition="pending-equivalence", evidence=[])])
    if decisions:
        by_original = {item["original"]: item for item in decisions.get("businessMigrations", [])}
        for item in result["businessMigrations"]:
            item.update(by_original.get(item["original"], {}))
        result["historicalFailureDispositions"] = decisions.get("historicalFailureDispositions", [])
        result["configurationMatrix"] = decisions.get("configurationMatrix", [])
        result["validationEvidence"] = decisions.get("validationEvidence", [])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--discovery", type=Path, action="append", default=[])
    parser.add_argument("--results", type=Path, action="append", default=[])
    parser.add_argument("--decisions", type=Path, help="Reviewed migration dispositions; never inferred from a passing count.")
    parser.add_argument("--output", type=Path, default=Path("Logs/UPilot/Reports/Flow-Test-Consolidation-TestMap.json"))
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    decisions = json.loads(args.decisions.read_text(encoding="utf-8")) if args.decisions else None
    result = inventory(root, [path.resolve() for path in args.discovery], decisions,
                       [path.resolve() for path in args.results])
    output = root / args.output
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(json.dumps({"sources": result["sourceCount"], "assemblies": result["assemblyCount"], "output": str(output)}))


if __name__ == "__main__":
    main()
