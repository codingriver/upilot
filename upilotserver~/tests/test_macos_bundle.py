"""Portable archive attacks plus real POSIX permission/link round trips."""
from contextlib import nullcontext
import hashlib
import importlib.util
import os
from pathlib import Path
import stat
import zipfile

import pytest

SPEC = importlib.util.spec_from_file_location("macos_bundle", Path(__file__).resolve().parents[1] / "deploy/macos_bundle.py")
bundle = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bundle)


def metadata():
    return {"schemaVersion": 1, "format": "zip-directory-v1", "platform": "macos",
            "rootDirectory": bundle.ROOT, "architecture": "arm64", "minOsVersion": "15.0",
            "serverVersion": "1.2.3", "upmVersion": "1.2.3", "channel": "release",
            "commitSha": "a" * 40, "protocolVersion": "1", "workerPath": "worker"}


def file_entry(name, content=b"payload", mode=0o644):
    return {"path": name, "type": "file", "mode": mode, "sizeBytes": len(content),
            "sha256": hashlib.sha256(content).hexdigest()}


def directory(name):
    return {"path": name, "type": "directory", "mode": 0o755, "sizeBytes": 0}


def link(name, target):
    return {"path": name, "type": "symlink", "mode": 0o777, "sizeBytes": len(target.encode()), "target": target}


def write_fixture(path, entries=(), mutate=None, data=None):
    doc = metadata()
    doc["inventory"] = [file_entry("worker", b"worker", 0o755), *entries]
    payloads = {"worker": b"worker", **(data or {})}
    with zipfile.ZipFile(path, "w") as archive:
        pairs = [(bundle._info(bundle.ROOT, "directory", 0o755), b""),
                 (bundle._info(bundle.ROOT + "/bundle.json", "file", 0o644), bundle._json_bytes(doc))]
        for item in doc["inventory"]:
            content = item["target"].encode() if item["type"] == "symlink" else b"" if item["type"] == "directory" else payloads.get(item["path"], b"payload")
            pairs.append((bundle._info(bundle.ROOT + "/" + item["path"], item["type"], item["mode"]), content))
        if mutate:
            mutate(pairs)
        for info, content in pairs:
            archive.writestr(info, content)
    return doc


def test_portable_exact_inventory_roundtrip_and_corruption(tmp_path):
    archive = tmp_path / "bundle.zip"
    expected = write_fixture(archive, [directory("资源 space"), file_entry("资源 space/a.txt")])
    assert bundle.read_bundle(archive) == expected
    worker = bundle.extract_bundle(archive, tmp_path / "isolated")
    assert worker.read_bytes() == b"worker"
    root = worker.parent
    bundle.verify_directory(root, expected)
    (root / "资源 space/a.txt").write_bytes(b"corruption")
    with pytest.raises(ValueError, match="differs"):
        bundle.verify_directory(root, expected)


def test_existing_destination_is_never_modified(tmp_path):
    archive = tmp_path / "bundle.zip"
    write_fixture(archive)
    destination = tmp_path / "existing"
    destination.mkdir()
    marker = destination / "keep"
    marker.write_bytes(b"unchanged")
    with pytest.raises(FileExistsError):
        bundle.extract_bundle(archive, destination)
    assert marker.read_bytes() == b"unchanged"


@pytest.mark.parametrize("name", ["../escape", "/absolute", "C:/drive", "a\\b", "a//b", "a/./b", "bundle.json", "BUNDLE.JSON"])
def test_rejects_unsafe_or_reserved_inventory_paths(tmp_path, name):
    archive = tmp_path / "bad.zip"
    write_fixture(archive, [file_entry(name)])
    with pytest.raises(ValueError):
        bundle.read_bundle(archive)


@pytest.mark.parametrize("target", ["/outside", "../../outside", "missing", "self", "C:/outside", "a\\b"])
def test_rejects_invalid_links_without_creating_them(tmp_path, target):
    archive = tmp_path / "bad.zip"
    write_fixture(archive, [link("self", target)])
    with pytest.raises(ValueError):
        bundle.extract_bundle(archive, tmp_path / "destination")
    assert not (tmp_path / "destination").exists()


def test_rejects_cycle_and_entries_below_symlink(tmp_path):
    for index, entries in enumerate(([link("a", "b"), link("b", "a")],
                                     [directory("dir"), link("alias", "dir"), file_entry("alias/file")])):
        archive = tmp_path / f"bad{index}.zip"
        write_fixture(archive, entries)
        with pytest.raises(ValueError):
            bundle.read_bundle(archive)


def test_resolves_parent_after_link_not_before_it(tmp_path):
    # alias -> deep/nested; alias/../file means deep/file, not root/file.
    entries = [directory("deep"), directory("deep/nested"), file_entry("deep/file"),
               link("alias", "deep/nested"), link("good", "alias/../file")]
    archive = tmp_path / "valid.zip"
    write_fixture(archive, entries)
    assert bundle.read_bundle(archive)["inventory"][-1]["target"] == "alias/../file"


@pytest.mark.parametrize("mode", [0o4755, 0o2755, 0o777, 0o600])
def test_rejects_unapproved_permissions(tmp_path, mode):
    archive = tmp_path / "bad.zip"
    write_fixture(archive, [file_entry("file", mode=mode)])
    with pytest.raises(ValueError, match="permissions"):
        bundle.read_bundle(archive)


@pytest.mark.parametrize("mutation", ["extra", "missing", "mode", "type", "hash", "duplicate", "unicode", "case", "link_data", "metadata_duplicate"])
def test_zip_entries_must_match_inventory(tmp_path, mutation):
    def mutate(pairs):
        if mutation == "extra":
            pairs.append((bundle._info(bundle.ROOT + "/extra", "file", 0o644), b"extra"))
        elif mutation == "missing":
            pairs.pop()
        elif mutation == "mode":
            pairs[2][0].external_attr = (stat.S_IFREG | 0o644) << 16
        elif mutation == "type":
            pairs[2][0].external_attr = (stat.S_IFIFO | 0o755) << 16
        elif mutation == "hash":
            pairs[2] = (pairs[2][0], b"differ")
        elif mutation == "duplicate":
            pairs.append(pairs[2])
        elif mutation in {"unicode", "case"}:
            names = ("é", "e\u0301") if mutation == "unicode" else ("X", "x")
            pairs.extend((bundle._info(bundle.ROOT + "/" + n, "file", 0o644), b"") for n in names)
        elif mutation == "link_data":
            pairs[-1] = (pairs[-1][0], b"bogus!")
        elif mutation == "metadata_duplicate":
            pairs[1] = (pairs[1][0], pairs[1][1].replace(b'"schemaVersion": 1', b'"schemaVersion": 1, "schemaVersion": 1'))
    archive = tmp_path / "bad.zip"
    with pytest.warns(UserWarning) if mutation == "duplicate" else nullcontext():
        write_fixture(archive, [link("alias", "worker")], mutate)
    with pytest.raises(ValueError):
        bundle.read_bundle(archive)


@pytest.mark.parametrize("limit,value", [("MAX_ENTRIES", 2), ("MAX_TOTAL_BYTES", 3), ("MAX_FILE_BYTES", 3), ("MAX_METADATA_BYTES", 3), ("MAX_PATH_BYTES", 5)])
def test_limits_reject_before_creating_destination(tmp_path, monkeypatch, limit, value):
    archive = tmp_path / "bundle.zip"
    write_fixture(archive)
    monkeypatch.setattr(bundle, limit, value)
    with pytest.raises(ValueError):
        bundle.extract_bundle(archive, tmp_path / "output")
    assert not (tmp_path / "output").exists()


def test_extraction_failure_cleans_only_owned_destination(tmp_path, monkeypatch):
    archive = tmp_path / "bundle.zip"
    write_fixture(archive)
    sibling = tmp_path / "retained"
    sibling.write_bytes(b"keep")
    def fail(*args):
        raise RuntimeError("controlled verification failure")
    monkeypatch.setattr(bundle, "verify_directory", fail)
    with pytest.raises(RuntimeError, match="controlled"):
        bundle.extract_bundle(archive, tmp_path / "owned")
    assert not (tmp_path / "owned").exists()
    assert sibling.read_bytes() == b"keep"


def test_canonical_metadata_and_executable_worker_are_required(tmp_path):
    def padded_metadata(pairs):
        pairs[1] = (pairs[1][0], pairs[1][1] + b" ")
    archive = tmp_path / "padded.zip"
    write_fixture(archive, mutate=padded_metadata)
    with pytest.raises(ValueError, match="canonical"):
        bundle.read_bundle(archive)
    def unexecutable(pairs):
        pairs[1] = (pairs[1][0], pairs[1][1].replace(b'"mode": 493', b'"mode": 420'))
    archive = tmp_path / "not-executable.zip"
    write_fixture(archive, mutate=unexecutable)
    with pytest.raises(ValueError, match="executable"):
        bundle.read_bundle(archive)


def test_maximum_inventory_count_still_verifies_extracted_metadata(tmp_path, monkeypatch):
    # Three ZIP entries: root, bundle.json, worker. Metadata is not payload.
    monkeypatch.setattr(bundle, "MAX_ENTRIES", 3)
    archive = tmp_path / "small.zip"
    doc = write_fixture(archive)
    worker = bundle.extract_bundle(archive, tmp_path / "output")
    bundle.verify_directory(worker.parent, doc)


@pytest.mark.skipif(os.name != "posix", reason="Real POSIX links and modes run in the macOS Actions matrix")
def test_writer_preserves_framework_links_and_executable_permissions(tmp_path):
    source = tmp_path / "source"
    source.mkdir(mode=0o755)
    worker = source / "worker"
    worker.write_bytes(b"worker")
    worker.chmod(0o755)
    for name in ("Framework", "Framework/Versions", "Framework/Versions/A"):
        (source / name).mkdir(mode=0o755)
    binary = source / "Framework/Versions/A/binary"
    binary.write_bytes(b"binary")
    binary.chmod(0o644)
    (source / "Framework/Versions/Current").symlink_to("A", target_is_directory=True)
    (source / "Framework/binary").symlink_to("Versions/Current/binary")
    (source / "Framework/Versions/A/back").symlink_to("../../../worker")
    archive = tmp_path / "bundle.zip"
    doc = bundle.write_bundle(source, archive, metadata())
    actual = bundle.extract_bundle(archive, tmp_path / "output").parent
    assert (actual / "Framework/binary").read_bytes() == b"binary"
    assert os.readlink(actual / "Framework/Versions/A/back") == "../../../worker"
    assert stat.S_IMODE((actual / "worker").stat().st_mode) == 0o755
    assert bundle.read_bundle(archive) == doc
    (actual / "worker").chmod(0o644)
    with pytest.raises(ValueError, match="differs"):
        bundle.verify_directory(actual, doc)


@pytest.mark.skipif(os.name != "posix", reason="POSIX writer mode requirements are validated on macOS")
def test_writer_preserves_existing_archive_and_source(tmp_path):
    source = tmp_path / "source"
    source.mkdir()
    (source / "worker").write_bytes(b"worker")
    (source / "worker").chmod(0o755)
    archive = tmp_path / "existing.zip"
    archive.write_bytes(b"retained")
    with pytest.raises(FileExistsError):
        bundle.write_bundle(source, archive, metadata())
    assert archive.read_bytes() == b"retained"
    assert not (source / "bundle.json").exists()
