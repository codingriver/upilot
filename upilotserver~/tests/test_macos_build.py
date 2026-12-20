"""Cross-platform build contract tests; real signing/runtime checks run on Actions macOS."""
import importlib.util
import json
from pathlib import Path
import subprocess
from types import SimpleNamespace

import pytest


@pytest.fixture
def builder(monkeypatch):
    deploy = Path(__file__).resolve().parents[1] / "deploy"
    monkeypatch.syspath_prepend(str(deploy))
    spec = importlib.util.spec_from_file_location("test_macos_candidate_builder", deploy / "build_server_macos.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def macho(root, relative="upilot-mcp-server"):
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(bytes.fromhex("cffaedfe") + b"fixture")
    return path


def load_commands(minimum="14.0", target="1"):
    return f"Load command 4\n      cmd LC_BUILD_VERSION\n platform {target}\n    minos {minimum}\n      sdk 15.0\n"


def test_host_rejects_cross_compilation_before_building(builder, monkeypatch):
    monkeypatch.setattr(builder.platform, "system", lambda: "Windows")
    with pytest.raises(ValueError, match="native Darwin"):
        builder.validate_host("arm64")
    monkeypatch.setattr(builder.platform, "system", lambda: "Darwin")
    monkeypatch.setattr(builder.platform, "machine", lambda: "x86_64")
    with pytest.raises(ValueError, match="matching"):
        builder.validate_host("arm64")
    monkeypatch.setattr(builder.platform, "mac_ver", lambda: ("14.7", (), ""))
    with pytest.raises(ValueError, match="15 or newer"):
        builder.validate_host("x64")
    monkeypatch.setattr(builder.platform, "mac_ver", lambda: ("15.0", (), ""))
    monkeypatch.setattr(builder, "execute", lambda command: SimpleNamespace(stdout="1\n"))
    with pytest.raises(ValueError, match="Intel hardware"):
        builder.validate_host("x64")


@pytest.mark.parametrize("text", ["", load_commands(target="2"), load_commands() + load_commands(),
                                  load_commands(minimum="invalid")])
def test_minimum_version_rejects_missing_foreign_or_ambiguous_commands(builder, text):
    with pytest.raises(ValueError):
        builder.minimum_macos(text)


def test_legacy_macos_minimum_load_command_is_supported(builder):
    assert builder.minimum_macos("Load command 1\n cmd LC_VERSION_MIN_MACOSX\n version 10.13\n sdk 15.0\n") == "10.13"


@pytest.mark.parametrize("failure", ["architecture", "minimum", "signature", "codesign_exit"])
def test_verification_rejects_invalid_dependency_even_when_worker_is_valid(builder, tmp_path, monkeypatch, failure):
    macho(tmp_path)
    dependency = macho(tmp_path, "_internal/libdependency.dylib")
    calls = []

    def execute(command, **kwargs):
        calls.append(command)
        is_dependency = command[-1] == str(dependency)
        if "lipo" in command[0]:
            output = "x86_64" if is_dependency and failure == "architecture" else "arm64"
        elif "otool" in command[0]:
            output = (command[-1] + ":\n") if "-L" in command else load_commands("16.0" if is_dependency and failure == "minimum" else "14.0")
        elif "--display" in command:
            return SimpleNamespace(stdout="", stderr="Signature=DeveloperID\n" if is_dependency and failure == "signature"
                                   else "Signature=adhoc\n")
        else:
            if "--verify" in command and is_dependency and failure == "codesign_exit":
                raise subprocess.CalledProcessError(1, command, stderr="invalid signature")
            output = ""
        return SimpleNamespace(stdout=output, stderr="")

    monkeypatch.setattr(builder, "execute", execute)
    with pytest.raises((ValueError, subprocess.CalledProcessError)):
        builder.sign_and_verify(tmp_path, "arm64")
    assert any(command[-1] == str(dependency) for command in calls)


def test_signing_checks_all_macho_files_and_records_exact_hashes(builder, tmp_path, monkeypatch):
    worker = macho(tmp_path)
    library = macho(tmp_path, "_internal/lib.dylib")
    (tmp_path / "data.txt").write_text("not a binary")
    calls = []

    def execute(command, **kwargs):
        calls.append(command)
        output = "arm64\n" if "lipo" in command[0] else ((command[-1] + ":\n") if "-L" in command else load_commands()) if "otool" in command[0] else ""
        return SimpleNamespace(stdout=output, stderr="Signature=adhoc\n" if "--display" in command else "")

    monkeypatch.setattr(builder, "execute", execute)
    records = builder.sign_and_verify(tmp_path, "arm64")
    assert {item["path"] for item in records} == {"upilot-mcp-server", "_internal/lib.dylib"}
    assert {item["sha256"] for item in records} == {builder.shared.sha256(worker)}
    signed = [command[-1] for command in calls if "--force" in command]
    assert signed == [str(library), str(worker)]
    assert all(item["signatureVerified"] for item in records)


def test_static_dependencies_resolve_bundle_rpath_and_keep_system_cache_names(builder, tmp_path):
    worker = macho(tmp_path)
    library = macho(tmp_path, "_internal/libdependency.dylib")
    commands = load_commands() + "Load command 5\n cmd LC_RPATH\n path @loader_path/_internal (offset 12)\n"
    listing = (str(worker) + ":\n\t@rpath/libdependency.dylib (compatibility version 1.0.0, current version 1.0.0)\n"
               "\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1.0.0)\n")
    evidence = builder.dependency_evidence(worker, tmp_path, commands, listing, commands)
    assert evidence["dependencies"][0]["candidates"] == ["_internal/libdependency.dylib"] * 2
    assert evidence["dependencies"][1]["resolved"] == "/usr/lib/libSystem.B.dylib"
    assert evidence["otoolLibraries"] == listing


@pytest.mark.parametrize("dependency", ["/opt/homebrew/lib/libssl.dylib", "/usr/local/lib/libssl.dylib",
    "/System/Library/../../Library/Frameworks/Python", "@loader_path/../escape.dylib", "@rpath/missing.dylib"])
def test_static_dependencies_reject_host_paths_escape_and_missing_candidates(builder, tmp_path, dependency):
    worker = macho(tmp_path)
    commands = load_commands() + "Load command 5\n cmd LC_RPATH\n path @loader_path (offset 12)\n"
    listing = str(worker) + f":\n\t{dependency} (compatibility version 1.0.0, current version 1.0.0)\n"
    with pytest.raises(ValueError):
        builder.dependency_evidence(worker, tmp_path, commands, listing, commands)


def test_candidate_manifest_has_one_target_hash_and_explicit_nonpublication_status(builder, tmp_path, monkeypatch):
    archive = tmp_path / "upilot-mcp-server-1.2.3-macos-arm64.zip"
    archive.write_bytes(b"final signed archive bytes")
    monkeypatch.setattr(builder.shared, "coordinated_update_protocol_version", lambda: 1)
    manifest = builder.write_candidate_manifest(archive, "arm64", "1.2.3", "a" * 40)
    data = json.loads(manifest.read_text())
    assert manifest.name == "manifest-macos-arm64.json"
    assert data["candidate"] is True and data["notarized"] is False and data["signing"] == "ad-hoc"
    assert data["serverVersion"] == data["upmVersion"] == "1.2.3"
    assert data["channel"] == "release" and data["upilotUpdateProtocolVersion"] == 1
    assert len(data["downloads"]) == 1
    item = data["downloads"][0]
    assert item["format"] == "zip-directory-v1" and item["architecture"] == "arm64"
    assert item["sha256"] == builder.shared.sha256(archive)
    assert item["sizeBytes"] == archive.stat().st_size
    assert archive.with_suffix(".zip.sha256").read_text() == f'{item["sha256"]}  {archive.name}\n'


def test_worker_build_freezes_identity_and_uses_manifest_declared_skills(builder, tmp_path, monkeypatch):
    resource = tmp_path / "skills/upilot-flow/SKILL.md"
    resources_seen, calls = [], []
    monkeypatch.setattr(builder.shared, "collect_skill_resources", lambda root: [resource])

    def skill_arguments(root, resources):
        resources_seen.extend(resources)
        return ["--add-data", "declared-skills-fixture"]

    monkeypatch.setattr(builder.shared, "skill_data_arguments", skill_arguments)

    def execute(command, **kwargs):
        calls.append((command, kwargs))
        worker = tmp_path / "dist/upilot-mcp-server/upilot-mcp-server"
        worker.parent.mkdir(parents=True)
        worker.write_bytes(b"fixture")
        return SimpleNamespace(stdout="built", stderr="")

    monkeypatch.setattr(builder, "execute", execute)
    builder.build_worker(tmp_path, "x64", "1.2.3", "a" * 40)
    command, kwargs = calls[0]
    assert resources_seen == [resource]
    assert "--onedir" in command and "--onefile" not in command
    assert command[command.index("--target-arch") + 1] == "x86_64"
    # PyInstaller's default is ad-hoc; an explicit '-' selects its hardened-runtime branch.
    assert "--codesign-identity" not in command
    assert kwargs["env"]["MACOSX_DEPLOYMENT_TARGET"] == "15.0"
    assert json.loads((tmp_path / "upilot_build_info.json").read_text()) == {
        "server_version": "1.2.3", "build_channel": "release", "build_commit": "a" * 40}


def test_version_drift_is_rejected_without_editing_source(builder, monkeypatch):
    monkeypatch.setattr(builder.shared, "read_pyproject_version", lambda: "1.2.3")
    monkeypatch.setattr(builder.shared, "read_upm_version", lambda: "1.2.4")
    with pytest.raises(ValueError, match="identical"):
        builder.read_version()


def test_pyinstaller_timeout_preserves_captured_bytes_and_original_exception(builder, tmp_path, monkeypatch):
    monkeypatch.setattr(builder.shared, "collect_skill_resources", lambda root: [])
    timeout = subprocess.TimeoutExpired(["PyInstaller"], 1200, output=b"last completed phase", stderr=b"partial error\xff")

    def execute(*args, **kwargs):
        raise timeout

    monkeypatch.setattr(builder, "execute", execute)
    log = tmp_path / "preserved-build.log"
    with pytest.raises(subprocess.TimeoutExpired) as observed:
        builder.build_worker(tmp_path, "arm64", "1.2.3", "a" * 40, log_path=log)
    assert observed.value is timeout
    assert log.read_text(encoding="utf-8") == "last completed phase\npartial error\ufffd"


def test_main_failure_retains_report_and_never_claims_unity_or_notarization(builder, tmp_path, monkeypatch):
    def fail(*args):
        raise subprocess.CalledProcessError(1, ["codesign"], stderr="controlled signature failure")

    monkeypatch.setattr(builder, "build", fail)
    report = tmp_path / "report.json"
    assert builder.main(["--architecture", "arm64", "--commit", "a" * 40, "--output-dir", str(tmp_path),
                         "--report", str(report)]) == 1
    data = json.loads(report.read_text())
    assert data["passed"] is False and data["candidate"] is True
    assert data["unityAcceptance"] == "not_run" and data["notarized"] is False
    assert "controlled signature failure" in data["commandOutput"]
