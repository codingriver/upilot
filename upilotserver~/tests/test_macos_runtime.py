"""Portable verifier contracts; actual Mach-O/OS/Bridge evidence requires Mac Actions."""
from copy import deepcopy
import importlib.util
import json
from pathlib import Path
import queue
import subprocess
import sys
import threading

import pytest


@pytest.fixture
def verifier():
    path = Path(__file__).resolve().parents[1] / "deploy/verify_macos_runtime.py"
    spec = importlib.util.spec_from_file_location("macos_runtime_test", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def candidate(tmp_path, verifier):
    archive = tmp_path / "upilot-mcp-server-1.2.3-macos-arm64.zip"
    archive.write_bytes(b"final published archive bytes")
    checksum = verifier.digest(archive)
    archive.with_name(archive.name + ".sha256").write_text(f"{checksum}  {archive.name}\n", encoding="utf-8")
    metadata = {"serverVersion": "1.2.3", "upmVersion": "1.2.3", "channel": "release", "commitSha": "a" * 40,
                "protocolVersion": "1", "platform": "macos", "architecture": "arm64", "minOsVersion": "15.0",
                "signing": "ad-hoc", "notarized": False, "candidate": True}
    manifest = {**metadata, "downloads": [{"platform": "macos", "architecture": "arm64",
        "fileName": archive.name, "format": "zip-directory-v1", "minOsVersion": "15.0",
        "sizeBytes": archive.stat().st_size, "sha256": checksum}]}
    manifest_path = tmp_path / "manifest-macos-arm64.json"
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    return archive, manifest_path, manifest, metadata


def test_final_archive_identity_binds_hash_target_and_source(verifier, tmp_path):
    archive, path, manifest, metadata = candidate(tmp_path, verifier)
    result = verifier.validate_asset_identity(archive, path, "arm64", "a" * 40, metadata)
    assert result["archiveSha256"] == verifier.digest(archive)
    archive.write_bytes(b"replaced after build")
    with pytest.raises(ValueError, match="hash"):
        verifier.validate_asset_identity(archive, path, "arm64", "a" * 40, metadata)


@pytest.mark.parametrize("problem", ["duplicate", "wrong-platform", "wrong-arch", "commit", "protocol",
                                      "version", "minimum-os", "hash", "size", "filename", "format",
                                      "sidecar", "notarized", "signature", "not-candidate"])
def test_mismatched_or_ambiguous_candidate_is_rejected(verifier, tmp_path, problem):
    archive, path, manifest, metadata = candidate(tmp_path, verifier)
    entry = manifest["downloads"][0]
    if problem == "duplicate":
        manifest["downloads"].append(deepcopy(entry))
    elif problem == "wrong-platform":
        entry["platform"] = "windows"
    elif problem == "wrong-arch":
        metadata["architecture"] = "x64"
    elif problem == "commit":
        metadata["commitSha"] = manifest["commitSha"] = "b" * 40
    elif problem == "protocol":
        manifest["protocolVersion"] = "different"
    elif problem == "version":
        metadata["upmVersion"] = manifest["upmVersion"] = "1.2.4"
    elif problem == "minimum-os":
        entry["minOsVersion"] = "16.0"
    elif problem == "hash":
        entry["sha256"] = "0" * 64
    elif problem == "size":
        entry["sizeBytes"] += 1
    elif problem == "filename":
        entry["fileName"] = "different.zip"
    elif problem == "format":
        entry["format"] = "guessed-zip"
    elif problem == "sidecar":
        archive.with_name(archive.name + ".sha256").write_text("0" * 64 + "  wrong.zip\n", encoding="utf-8")
    elif problem == "notarized":
        manifest["notarized"] = metadata["notarized"] = True
    elif problem == "signature":
        manifest["signing"] = metadata["signing"] = "Developer ID"
    else:
        manifest["candidate"] = metadata["candidate"] = False
    path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError):
        verifier.validate_asset_identity(archive, path, "arm64", "a" * 40, metadata)


@pytest.mark.parametrize("key,value", [("candidate", 1), ("notarized", 0)])
def test_candidate_boolean_markers_reject_integers(verifier, tmp_path, key, value):
    archive, path, manifest, metadata = candidate(tmp_path, verifier)
    manifest[key] = metadata[key] = value
    path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="declaration"):
        verifier.validate_asset_identity(archive, path, "arm64", "a" * 40, metadata)


def dyld_fixture(tmp_path):
    worker = tmp_path / "package space/upilot-mcp-server"
    python = worker.parent / "_internal/Python.framework/Versions/3.11/Python"
    python.parent.mkdir(parents=True)
    worker.write_bytes(b"worker")
    python.write_bytes(b"runtime")
    log = "\n".join(f"dyld[123]: <01234567-89AB-CDEF-0123-456789ABCDEF> {path}" for path in (
        worker, python, "/usr/lib/libSystem.B.dylib", "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation"))
    return worker, log


def test_loaded_library_evidence_covers_actual_worker_python_and_system(verifier, tmp_path):
    worker, log = dyld_fixture(tmp_path)
    evidence = verifier.validate_loaded_libraries(log + "\nApplication diagnostic\n", worker, worker.parent)
    assert evidence["scope"] == "version_startup_only"
    assert evidence["lazyToolDependencies"] == "not_exercised"
    assert [item["scope"] for item in evidence["images"]] == ["bundle", "bundle", "system", "system"]


@pytest.mark.parametrize("path", ["/opt/homebrew/lib/libssl.dylib", "/Library/Frameworks/Python.framework/Python",
    "/Library/Apple/System/Library/unverified.dylib", "/usr/lib/../../opt/external.dylib"])
def test_loaded_libraries_reject_external_images_even_with_valid_startup_evidence(verifier, tmp_path, path):
    worker, log = dyld_fixture(tmp_path)
    with pytest.raises(ValueError):
        verifier.validate_loaded_libraries(log + "\ndyld: loaded: " + path, worker, worker.parent)


def test_missing_or_malformed_dyld_evidence_is_not_success(verifier, tmp_path):
    worker, log = dyld_fixture(tmp_path)
    for text in ("", "dyld[123]: <malformed> /usr/lib/libSystem.B.dylib", log.splitlines()[0]):
        with pytest.raises(ValueError):
            verifier.validate_loaded_libraries(text, worker, worker.parent)


def test_lsof_observations_keep_both_owners_and_ipv6(verifier):
    text = "p431\nf8\nn127.0.0.1:8011\nf9\nn[::1]:8765\np433\nf7\nn*:8011\n"
    assert verifier.parse_lsof_listeners(text) == {8011: {431, 433}, 8765: {431}}


@pytest.mark.parametrize("text", ["n*:8011\n", "pzero\n", "p5\nnmissing-port\n", "p5\nn*:70000\n", "xunknown\n"])
def test_incomplete_os_evidence_is_not_empty_success(verifier, text):
    with pytest.raises(ValueError):
        verifier.parse_lsof_listeners(text)


def test_fixed_deadline_reserves_cleanup_without_renewal(verifier):
    current = [100.0]
    budget = verifier.Deadline(30, reserve=10, clock=lambda: current[0])
    assert budget.remaining() == 20
    current[0] = 121
    with pytest.raises(TimeoutError):
        budget.remaining()
    assert budget.remaining(cleanup=True) == 9
    current[0] = 131
    with pytest.raises(TimeoutError):
        budget.remaining(cleanup=True)


def test_owned_cleanup_does_not_touch_an_unregistered_live_child(verifier):
    # Both children acknowledge that they are suspended on an unreleased stdin
    # gate. A timing delay or immediately completed process would not prove this.
    command = [sys.executable, "-c", "import sys; print('started', flush=True); sys.stdin.buffer.read(1)"]
    children = verifier.Children(verifier.Deadline(20, reserve=10))
    owned = children.start(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    other = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    acknowledgements = queue.Queue()
    threads = [threading.Thread(target=lambda p=p: acknowledgements.put((p.pid, p.stdout.readline())), daemon=True)
               for p in (owned, other)]
    try:
        for thread in threads:
            thread.start()
        assert {acknowledgements.get(timeout=5), acknowledgements.get(timeout=5)} == {
            (owned.pid, b"started\r\n" if sys.platform == "win32" else b"started\n"),
            (other.pid, b"started\r\n" if sys.platform == "win32" else b"started\n")}
        assert owned.poll() is None and other.poll() is None
        cleanup = children.cleanup()
        assert len(cleanup) == 1 and cleanup[0]["pid"] == owned.pid and cleanup[0]["exited"]
        assert other.poll() is None, "unregistered process must retain its blocked stdin gate"
    finally:
        for process in (owned, other):
            if process.poll() is None:
                process.stdin.write(b"x")
                process.stdin.flush()
                process.wait(timeout=5)
            process.stdin.close()
            process.stdout.close()
        for thread in threads:
            thread.join(timeout=1)


def test_report_always_records_unsupported_host_without_claiming_unity(verifier, tmp_path, monkeypatch):
    monkeypatch.setattr(verifier, "ROOT", tmp_path)
    monkeypatch.setattr(verifier.sys, "platform", "win32")
    report = verifier.verify_with_report(tmp_path / "missing.zip", tmp_path / "missing.json", "arm64",
                                         "a" * 40, tmp_path / "artifacts~/runtime")
    saved = json.loads((Path(report["artifacts"]) / "summary.json").read_text(encoding="utf-8"))
    assert saved["passed"] is False and saved["bridge"] == "simulated"
    assert saved["unityAcceptance"] == "not_run" and saved["notarization"] == "not_run"
    assert saved["error"]["type"] == "OSError" and saved["childCleanup"] == []


def test_child_environment_drops_source_and_loader_overrides(verifier, tmp_path, monkeypatch):
    for key in ("UPILOT_SERVER_VERSION", "UPILOT_PROJECT_PATH", "PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV",
                "DYLD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "CONDA_PREFIX"):
        monkeypatch.setenv(key, "host-only")
    environment = verifier.isolated_environment(tmp_path)
    assert not any(environment.get(key) == "host-only" for key in environment)
    assert environment["HOME"] == str(tmp_path / "home")
    assert environment["PATH"] == "/usr/bin:/bin:/usr/sbin:/sbin"


def test_rpc_decoder_accepts_json_and_sse_but_not_empty_evidence(verifier):
    result = {"jsonrpc": "2.0", "id": 1, "result": {"ok": True}}
    data = json.dumps(result).encode()
    assert verifier.decode_rpc(data) == result
    assert verifier.decode_rpc(b"event: message\r\ndata: " + data + b"\r\n\r\n") == result
    with pytest.raises(ValueError, match="no JSON"):
        verifier.decode_rpc(b"event: keepalive\n\n")


def test_prepared_input_is_verified_without_reextracting_or_mutating(verifier, tmp_path):
    from types import SimpleNamespace
    root = tmp_path / "installed"
    root.mkdir()
    worker = root / "worker"
    worker.write_bytes(b"verified worker")
    calls = []
    def forbid_extract(*args):
        raise AssertionError("An installer-owned input must not be extracted again")
    metadata = {"workerPath": "worker"}
    bundle = SimpleNamespace(extract_bundle=forbid_extract,
                             verify_directory=lambda path, value: calls.append((path, value)))
    observed = verifier.select_verified_worker(bundle, tmp_path / "input.zip", metadata,
                                                tmp_path / "temporary", worker)
    assert observed == (worker.resolve(), root.resolve())
    assert calls == [(root, metadata)] and worker.read_bytes() == b"verified worker"
    with pytest.raises(ValueError, match="absolute"):
        verifier.select_verified_worker(bundle, tmp_path / "input.zip", metadata,
                                        tmp_path / "temporary", Path("relative/worker"))
    with pytest.raises(ValueError, match="differs"):
        verifier.select_verified_worker(bundle, tmp_path / "input.zip", {"workerPath": "different"},
                                        tmp_path / "temporary", worker)


def test_prepared_input_verification_failure_propagates_without_removal(verifier, tmp_path):
    from types import SimpleNamespace
    worker = tmp_path / "worker"
    worker.write_bytes(b"retain damaged cache")
    def reject(*args):
        raise ValueError("Controlled corrupt cache")
    with pytest.raises(ValueError, match="corrupt cache"):
        verifier.select_verified_worker(SimpleNamespace(verify_directory=reject), tmp_path / "input.zip",
                                        {"workerPath": "worker"}, tmp_path / "temporary", worker)
    assert worker.read_bytes() == b"retain damaged cache"
