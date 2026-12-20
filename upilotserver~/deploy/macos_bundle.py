"""Versioned Mac ZIP packaging and isolated verification, not a Unity installer.

The archive digest is checked by the caller against its trusted download record.
This module checks the complete payload against the archive-bound inventory.
It never repairs an existing installation or follows payload links while writing.
"""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import unicodedata
import zipfile

ROOT = "upilot-mcp-server"
METADATA = "bundle.json"
MAX_ENTRIES = 20_000
MAX_TOTAL_BYTES = 2 * 1024**3
MAX_FILE_BYTES = 512 * 1024**2
MAX_PATH_BYTES = 1024
MAX_METADATA_BYTES = 4 * 1024**2
_CHUNK = 1024 * 1024
_TYPES = {"file": stat.S_IFREG, "directory": stat.S_IFDIR, "symlink": stat.S_IFLNK}


def sha256(path: Path) -> str:
    with Path(path).open("rb") as stream:
        return _digest(stream, None)[0]


def _digest(stream, limit=MAX_FILE_BYTES):
    digest, size = hashlib.sha256(), 0
    while chunk := stream.read(_CHUNK):
        size += len(chunk)
        if limit is not None and size > limit:
            raise ValueError("Bundle member exceeds size limit")
        digest.update(chunk)
    return digest.hexdigest(), size


def _path(value):
    if (not isinstance(value, str) or not value or len(value.encode("utf-8")) > MAX_PATH_BYTES
            or "\\" in value or ":" in value or "\0" in value
            or any(part in {"", ".", ".."} for part in value.split("/"))):
        raise ValueError("Unsafe bundle path")
    return value


def _collision_key(value):
    return unicodedata.normalize("NFC", value).casefold()


def _unique_json(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate bundle metadata property")
        result[key] = value
    return result


def _json_bytes(metadata):
    return (json.dumps(metadata, ensure_ascii=False, sort_keys=True, indent=2, allow_nan=False) + "\n").encode("utf-8")


def _check_metadata(metadata):
    if not isinstance(metadata, dict):
        raise ValueError("Bundle metadata must be an object")
    if (type(metadata.get("schemaVersion")) is not int or metadata["schemaVersion"] != 1
            or metadata.get("format") != "zip-directory-v1" or metadata.get("platform") != "macos"
            or metadata.get("rootDirectory") != ROOT or metadata.get("architecture") not in {"arm64", "x64"}):
        raise ValueError("Unsupported bundle format or platform")
    for key in ("serverVersion", "upmVersion", "channel", "commitSha", "protocolVersion", "minOsVersion"):
        if not isinstance(metadata.get(key), str) or not metadata[key].strip():
            raise ValueError("Missing bundle identity: " + key)
    worker = _path(metadata.get("workerPath"))
    inventory = metadata.get("inventory")
    if not isinstance(inventory, list) or not inventory or len(inventory) + 2 > MAX_ENTRIES:
        raise ValueError("Invalid bundle inventory count")
    entries, keys, total = {}, {_collision_key(METADATA)}, 0
    for item in inventory:
        if not isinstance(item, dict):
            raise ValueError("Invalid inventory item")
        name = _path(item.get("path"))
        key = _collision_key(name)
        if key in keys:
            raise ValueError("Duplicate or conflicting bundle path")
        keys.add(key)
        kind = item.get("type")
        mode, size = item.get("mode"), item.get("sizeBytes")
        if kind not in _TYPES or type(mode) is not int or type(size) is not int or not 0 <= size <= MAX_FILE_BYTES:
            raise ValueError("Invalid member type, mode or size")
        allowed = {0o644, 0o755} if kind == "file" else {0o755} if kind == "directory" else {0o777}
        if mode not in allowed:
            raise ValueError("Unsupported member permissions")
        if kind == "file":
            if not isinstance(item.get("sha256"), str) or not re.fullmatch("[0-9a-f]{64}", item["sha256"]):
                raise ValueError("Invalid payload SHA256")
        elif kind == "directory" and size != 0:
            raise ValueError("Directory cannot contain data")
        elif kind == "symlink":
            target = item.get("target")
            if (not isinstance(target, str) or not target or "\0" in target or "\\" in target or ":" in target
                    or target.startswith("/") or len(target.encode("utf-8")) > MAX_PATH_BYTES
                    or len(target.encode("utf-8")) != size):
                raise ValueError("Unsafe symlink target")
        total += size
        if total > MAX_TOTAL_BYTES:
            raise ValueError("Bundle exceeds expanded size limit")
        entries[name] = item
    for name in entries:
        parts = name.split("/")
        for count in range(1, len(parts)):
            parent = entries.get("/".join(parts[:count]))
            if parent is None or parent["type"] != "directory":
                raise ValueError("Member parent is missing or is not a real directory")
    if worker not in entries or entries[worker]["type"] != "file" or entries[worker]["mode"] != 0o755:
        raise ValueError("Worker must be an executable regular file")
    for name, item in entries.items():
        if item["type"] == "symlink":
            _resolve_link(name, entries)
    return entries


def _resolve_link(name, entries):
    """Resolve components as POSIX does, including ../ *after* a linked directory."""
    pending, resolved, traversed = name.split("/"), [], set()
    while pending:
        component = pending.pop(0)
        if component in {"", "."}:
            continue
        if component == "..":
            if not resolved:
                raise ValueError("Symlink escapes bundle root")
            resolved.pop()
            continue
        current = "/".join([*resolved, component])
        item = entries.get(current)
        if item is None:
            raise ValueError("Dangling symlink")
        if item["type"] == "symlink":
            state = (current, tuple(pending))
            if state in traversed or len(traversed) >= 128:
                raise ValueError("Symlink cycle or excessive link traversal")
            traversed.add(state)
            pending = item["target"].split("/") + pending
        else:
            if pending and item["type"] != "directory":
                raise ValueError("Symlink traverses a regular file")
            resolved.append(component)
    if not resolved:
        raise ValueError("Symlink to the bundle root is not allowed")
    return "/".join(resolved)


def _info(name, kind, mode):
    info = zipfile.ZipInfo(name + ("/" if kind == "directory" else ""))
    info.create_system = 3
    info.external_attr = ((_TYPES[kind] | mode) << 16) | (0x10 if kind == "directory" else 0)
    info.compress_type = zipfile.ZIP_DEFLATED
    return info


def _scan(root):
    result = []
    total = 0
    def visit(directory):
        nonlocal total
        for path in sorted(directory.iterdir()):
            name = path.relative_to(root).as_posix()
            _path(name)
            attributes = path.lstat()
            mode = stat.S_IMODE(attributes.st_mode)
            item = {"path": name, "mode": mode, "sizeBytes": attributes.st_size}
            if stat.S_ISLNK(attributes.st_mode):
                target = os.readlink(path)
                item.update(type="symlink", mode=0o777, target=target, sizeBytes=len(target.encode("utf-8")))
            elif stat.S_ISDIR(attributes.st_mode):
                item.update(type="directory", sizeBytes=0)
            elif stat.S_ISREG(attributes.st_mode):
                # Windows cannot represent Unix executable modes; source POSIX
                # permissions are still required by write_bundle on macOS.
                if attributes.st_size > MAX_FILE_BYTES:
                    raise ValueError("Payload file exceeds size limit")
                total += attributes.st_size
                if total > MAX_TOTAL_BYTES + MAX_METADATA_BYTES:
                    raise ValueError("Directory exceeds expanded size limit")
                item.update(type="file", sha256=sha256(path))
            else:
                raise ValueError("Unsupported payload file type")
            result.append(item)
            if len(result) > MAX_ENTRIES:
                raise ValueError("Bundle exceeds entry count limit")
            if item["type"] == "directory":
                visit(path)
    visit(root)
    return result


def write_bundle(worker_dir: Path, archive: Path, metadata: dict) -> dict:
    """Write a new archive from a finalized, signed onedir; never modify source."""
    worker_dir, archive = Path(worker_dir), Path(archive)
    if not worker_dir.is_dir() or worker_dir.is_symlink():
        raise ValueError("Payload root must be a real directory")
    if archive.resolve().is_relative_to(worker_dir.resolve()):
        raise ValueError("Archive must be outside the payload")
    if (worker_dir / METADATA).exists() or (worker_dir / METADATA).is_symlink():
        raise ValueError("Payload already contains reserved bundle metadata")
    result = {**metadata, "schemaVersion": 1, "format": "zip-directory-v1", "platform": "macos",
              "rootDirectory": ROOT, "workerPath": metadata.get("workerPath", "upilot-mcp-server"),
              "inventory": _scan(worker_dir)}
    _check_metadata(result)
    encoded = _json_bytes(result)
    if len(encoded) > MAX_METADATA_BYTES:
        raise ValueError("Bundle metadata exceeds size limit")
    # Exclusive creation avoids replacing a previously verified release artifact.
    created = False
    try:
        with archive.open("xb") as output:
            created = True
            with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
                bundle.writestr(_info(ROOT, "directory", 0o755), b"")
                bundle.writestr(_info(ROOT + "/" + METADATA, "file", 0o644), encoded)
                for item in result["inventory"]:
                    info = _info(ROOT + "/" + item["path"], item["type"], item["mode"])
                    if item["type"] != "file":
                        bundle.writestr(info, item.get("target", "").encode("utf-8"))
                    else:
                        with (worker_dir / item["path"]).open("rb") as source, bundle.open(info, "w", force_zip64=True) as target:
                            shutil.copyfileobj(source, target, _CHUNK)
        read_bundle(archive)
        return result
    except BaseException:
        if created:
            archive.unlink(missing_ok=True)
        raise


def _read_open(bundle):
    infos = bundle.infolist()
    if len(infos) > MAX_ENTRIES:
        raise ValueError("Bundle exceeds entry count limit")
    by_name, keys, total = {}, set(), 0
    for info in infos:
        name = info.filename
        if info.orig_filename != name:
            raise ValueError("ZIP entry contains a truncated filename")
        canonical = name[:-1] if name.endswith("/") else name
        _path(canonical)
        key = _collision_key(canonical)
        if key in keys:
            raise ValueError("Duplicate or conflicting ZIP entry")
        keys.add(key)
        if info.create_system != 3 or info.flag_bits & 1 or info.compress_type not in {zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED}:
            raise ValueError("Unsupported ZIP encoding")
        if info.file_size > (MAX_METADATA_BYTES if name == ROOT + "/" + METADATA else MAX_FILE_BYTES):
            raise ValueError("ZIP member exceeds size limit")
        total += info.file_size
        if total > MAX_TOTAL_BYTES + MAX_METADATA_BYTES:
            raise ValueError("ZIP exceeds expanded size limit")
        by_name[name] = info
    meta_name = ROOT + "/" + METADATA
    if meta_name not in by_name:
        raise ValueError("Missing bundle metadata")
    encoded = bundle.read(by_name[meta_name])
    metadata = json.loads(encoded.decode("utf-8"), object_pairs_hook=_unique_json,
                          parse_constant=lambda _: (_ for _ in ()).throw(ValueError("Invalid JSON constant")))
    entries = _check_metadata(metadata)
    if encoded != _json_bytes(metadata):
        raise ValueError("Bundle metadata is not in canonical encoding")
    expected = {ROOT + "/": {"type": "directory", "mode": 0o755, "sizeBytes": 0},
                meta_name: {"type": "file", "mode": 0o644, "sizeBytes": len(encoded)}}
    for name, item in entries.items():
        expected[ROOT + "/" + name + ("/" if item["type"] == "directory" else "")] = item
    if by_name.keys() != expected.keys():
        raise ValueError("ZIP inventory does not match archive members")
    for name, item in expected.items():
        info = by_name[name]
        unix = (info.external_attr >> 16) & 0xFFFF
        if unix != _TYPES[item["type"]] | item["mode"] or info.file_size != item["sizeBytes"]:
            raise ValueError("ZIP type, permissions or size differs from inventory")
        with bundle.open(info) as stream:
            digest, size = _digest(stream, MAX_METADATA_BYTES if name == meta_name else MAX_FILE_BYTES)
        if size != info.file_size or (item["type"] == "file" and "sha256" in item and digest != item["sha256"]):
            raise ValueError("ZIP member content differs from inventory")
        if item["type"] == "symlink" and bundle.read(info) != item["target"].encode("utf-8"):
            raise ValueError("ZIP symlink target differs from inventory")
    return metadata


def read_bundle(archive: Path) -> dict:
    """Validate structure, identity, links, limits and all payload bytes."""
    with zipfile.ZipFile(archive) as bundle:
        return _read_open(bundle)


def verify_directory(root: Path, metadata: dict) -> None:
    """Verify exact extracted contents. POSIX modes are checked only on POSIX."""
    root = Path(root)
    expected = _check_metadata(metadata)
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Extracted root is not a real directory")
    actual = {item["path"]: item for item in _scan(root)}
    meta = actual.pop(METADATA, None)
    if meta is None or meta["type"] != "file" or meta["sizeBytes"] > MAX_METADATA_BYTES:
        raise ValueError("Missing or invalid extracted metadata")
    if (root / METADATA).read_bytes() != _json_bytes(metadata):
        raise ValueError("Extracted metadata differs from archive")
    if actual.keys() != expected.keys():
        raise ValueError("Extracted file set differs from inventory")
    if os.name == "posix" and (stat.S_IMODE(root.stat().st_mode) != 0o755 or meta["mode"] != 0o644):
        raise ValueError("Extracted root or metadata permissions differ")
    for name, item in expected.items():
        observed = actual[name]
        fields = ("type", "sizeBytes", "sha256") if item["type"] == "file" else ("type", "sizeBytes", "target") if item["type"] == "symlink" else ("type", "sizeBytes")
        if any(item.get(key) != observed.get(key) for key in fields) or (os.name == "posix" and item["mode"] != observed["mode"]):
            raise ValueError("Extracted member differs from inventory: " + name)


def extract_bundle(archive: Path, destination: Path) -> Path:
    """Prepare an absent destination; failure removes only this invocation's tree.

    This is an isolated validation utility, not the production Unity installer.
    Callers must choose a trusted, private destination parent (no shared attackers).
    """
    destination = Path(destination)
    with zipfile.ZipFile(archive) as bundle:
        metadata = _read_open(bundle)
        entries = _check_metadata(metadata)
        # mkdir, not exists-then-create: an existing path is never owned by us.
        destination.mkdir(mode=0o700)
        try:
            root = destination / ROOT
            root.mkdir(mode=0o755)
            os.chmod(root, 0o755)
            for name, item in sorted(entries.items(), key=lambda pair: (pair[0].count("/"), pair[0])):
                path = root / name
                if item["type"] == "directory":
                    path.mkdir(mode=0o755)
                    os.chmod(path, 0o755)
                elif item["type"] == "file":
                    with bundle.open(ROOT + "/" + name) as source, path.open("xb") as target:
                        shutil.copyfileobj(source, target, _CHUNK)
                    os.chmod(path, item["mode"])
            (root / METADATA).write_bytes(_json_bytes(metadata))
            os.chmod(root / METADATA, 0o644)
            for name, item in entries.items():
                if item["type"] == "symlink":
                    target = _resolve_link(name, entries)
                    os.symlink(item["target"], root / name, target_is_directory=entries[target]["type"] == "directory")
            verify_directory(root, metadata)
            return root / metadata["workerPath"]
        except BaseException:
            shutil.rmtree(destination)
            raise
