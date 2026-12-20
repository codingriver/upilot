#!/usr/bin/env python3
"""Build a non-publishing, ad-hoc signed native macOS Server candidate."""
from __future__ import annotations

import argparse
import importlib.metadata
import json
import os
from pathlib import Path
import platform
import posixpath
import re
import subprocess
import sys
import tempfile
import time
import traceback

import macos_build_support as shared
from macos_bundle import read_bundle, write_bundle

MIN_OS = "15.0"
WORKER_NAME = "upilot-mcp-server"
ARCHITECTURES = {"arm64": "arm64", "x64": "x86_64"}
MACHO_MAGICS = {bytes.fromhex(value) for value in
                ("feedface", "cefaedfe", "feedfacf", "cffaedfe", "cafebabe", "bebafeca", "cafebabf", "bfbafeca")}


def execute(arguments: list[str], *, env: dict | None = None, timeout: int = 120) -> subprocess.CompletedProcess:
    return subprocess.run(arguments, cwd=shared.SERVER_ROOT, env=env, capture_output=True,
                          text=True, check=True, timeout=timeout)


def command_output(result: subprocess.CompletedProcess | subprocess.SubprocessError) -> str:
    def text(value):
        return value.decode("utf-8", errors="replace") if isinstance(value, bytes) else value or ""
    return text(getattr(result, "stdout", None)) + "\n" + text(getattr(result, "stderr", None))


def validate_host(architecture: str) -> None:
    if architecture not in ARCHITECTURES:
        raise ValueError("Unsupported macOS architecture")
    if platform.system() != "Darwin" or platform.machine() != ARCHITECTURES[architecture]:
        raise ValueError("macOS candidates require native Darwin Python matching the requested architecture")
    version = platform.mac_ver()[0]
    if version_tuple(version) < version_tuple(MIN_OS):
        raise ValueError("macOS candidate build requires macOS 15 or newer")
    # -i tolerates the absent translation key on Intel. Rosetta reports 1.
    if architecture == "x64" and execute(["/usr/sbin/sysctl", "-in", "sysctl.proc_translated"]).stdout.strip() not in {"", "0"}:
        raise ValueError("x64 candidates require Intel hardware, not a translated Apple Silicon process")


def version_tuple(value: str) -> tuple[int, int, int]:
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+){0,2}", value):
        raise ValueError("Invalid macOS version: " + value)
    parts = [int(part) for part in value.split(".")]
    return tuple((parts + [0, 0])[:3])


def read_version() -> str:
    version, upm = shared.read_pyproject_version(), shared.read_upm_version()
    if version != upm or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        raise ValueError("Server and UPM versions must be identical semantic versions")
    return version


def macho_files(root: Path) -> list[Path]:
    files = []
    for path in sorted(root.rglob("*")):
        if path.is_symlink():
            # Never inspect or sign an external target, including a dangling link.
            path.resolve(strict=True).relative_to(root.resolve())
            continue
        if path.is_file():
            with path.open("rb") as stream:
                if stream.read(4) in MACHO_MAGICS:
                    files.append(path)
    return files


def normalize_modes(root: Path) -> None:
    # chmod affects only this build's new directory, and never follows symlinks.
    root.chmod(0o755)
    for path in root.rglob("*"):
        if path.is_symlink():
            path.resolve(strict=True).relative_to(root.resolve())
        elif path.is_dir():
            path.chmod(0o755)
        elif path.is_file():
            path.chmod(0o755 if path.stat().st_mode & 0o111 else 0o644)
        else:
            raise ValueError("Unsupported filesystem member in PyInstaller output")


def minimum_macos(load_commands: str) -> str:
    versions = []
    for block in re.split(r"(?m)^Load command \d+\s*$", load_commands):
        if re.search(r"(?m)^\s*cmd LC_BUILD_VERSION\s*$", block):
            target = re.search(r"(?m)^\s*platform\s+(\S+)\s*$", block)
            minimum = re.search(r"(?m)^\s*minos\s+(\S+)\s*$", block)
            if target is None or target.group(1).lower() not in {"1", "macos"} or minimum is None:
                raise ValueError("Mach-O has invalid or non-macOS LC_BUILD_VERSION")
            versions.append(minimum.group(1))
        elif re.search(r"(?m)^\s*cmd LC_VERSION_MIN_MACOSX\s*$", block):
            minimum = re.search(r"(?m)^\s*version\s+(\S+)\s*$", block)
            if minimum is None:
                raise ValueError("Mach-O has invalid LC_VERSION_MIN_MACOSX")
            versions.append(minimum.group(1))
    if len(versions) != 1:
        raise ValueError("Expected one macOS minimum version command in a thin Mach-O")
    version_tuple(versions[0])
    return versions[0]


def system_library(path: str) -> bool:
    # Native macOS shared-cache install names. Do not trust arbitrary /Library trees.
    path = posixpath.normpath(path)
    return any(path.startswith(root + "/") for root in ("/usr/lib", "/System/Library"))


def load_paths(commands: str, command: str, field: str) -> list[str]:
    result = []
    for block in re.split(r"(?m)^Load command \d+\s*$", commands):
        if re.search(r"(?m)^\s*cmd " + re.escape(command) + r"\s*$", block):
            match = re.search(r"(?m)^\s*" + field + r" (.+) \(offset \d+\)\s*$", block)
            if match is None:
                raise ValueError("Malformed Mach-O " + command)
            result.append(match.group(1))
    return result


def dependency_evidence(path: Path, root: Path, commands: str, listing: str, worker_commands: str) -> dict:
    """Check relocatable load paths; dyld observations separately prove exercised loads."""
    rpaths = load_paths(commands, "LC_RPATH", "path")
    identities = load_paths(commands, "LC_ID_DYLIB", "name")
    libraries = []
    lines = listing.splitlines()
    if not lines or not lines[0].rstrip().endswith(":"):
        raise ValueError("Missing otool dependency header")
    for line in lines[1:]:
        if not line.strip():
            continue
        match = re.fullmatch(r"\s+(.+?) \(compatibility version [^,]+, current version [^)]+\)", line)
        if match is None:
            raise ValueError("Unrecognized otool dependency output")
        libraries.append(match.group(1))
    if identities:
        if len(identities) != 1 or not libraries or libraries[0] != identities[0]:
            raise ValueError("Mach-O dylib identity differs from dependency listing")
        libraries = libraries[1:]

    def expand(value, loader):
        for token, base in (("@loader_path", loader.parent), ("@executable_path", root)):
            if value == token or value.startswith(token + "/"):
                resolved = (base / value[len(token):].lstrip("/")).resolve()
                if not resolved.is_relative_to(root.resolve()):
                    raise ValueError("Mach-O load path escapes the relocated bundle")
                return resolved
        if system_library(value):
            return None  # Shared-cache system libraries need not exist as disk files.
        raise ValueError("Mach-O contains an external or unsupported load path: " + value)

    expanded = [(item, expand(item, path)) for item in rpaths]
    inherited = [(item, expand(item, root / WORKER_NAME))
                 for item in load_paths(worker_commands, "LC_RPATH", "path")]
    records = []
    for library in libraries:
        if library.startswith("@rpath/"):
            suffix = library[len("@rpath/"):]
            candidates = []
            for raw, base in [*expanded, *inherited]:
                candidate = posixpath.join(raw, suffix) if base is None else str(base / suffix)
                if base is None:
                    if not system_library(candidate):
                        raise ValueError("Mach-O rpath dependency escapes a system root")
                    candidates.append(candidate)
                else:
                    resolved = Path(candidate).resolve()
                    if not resolved.is_relative_to(root.resolve()):
                        raise ValueError("Mach-O rpath dependency escapes the bundle")
                    if resolved.is_file():
                        candidates.append(resolved.relative_to(root.resolve()).as_posix())
            if not candidates:
                raise ValueError("Mach-O rpath dependency has no bundled/system candidate: " + library)
            records.append({"installName": library, "candidates": candidates})
        else:
            resolved = expand(library, path)
            if resolved is not None and not resolved.is_file():
                raise ValueError("Missing bundled Mach-O dependency: " + library)
            records.append({"installName": library, "resolved": library if resolved is None else
                            resolved.relative_to(root.resolve()).as_posix()})
    return {"dependencies": records, "rpaths": rpaths, "otoolLibraries": listing, "otoolLoadCommands": commands}


def sign_and_verify(root: Path, architecture: str, *, evidence: list | None = None) -> list[dict]:
    files = macho_files(root)
    if root / WORKER_NAME not in files:
        raise ValueError("PyInstaller worker is missing or is not Mach-O")
    # Sign inner binaries first. Never append data or alter binary content afterwards.
    for path in sorted(files, key=lambda item: (-len(item.parts), str(item))):
        execute(["/usr/bin/codesign", "--force", "--sign", "-", str(path)])
    commands = {path: execute(["/usr/bin/otool", "-l", str(path)]).stdout for path in files}
    if evidence is None:
        evidence = []
    for path in files:
        listing = execute(["/usr/bin/otool", "-L", str(path)]).stdout
        record = {"path": path.relative_to(root).as_posix(), "architecture": architecture,
                  "otoolLibraries": listing, "otoolLoadCommands": commands[path], "signatureVerified": False}
        evidence.append(record)
        observed = execute(["/usr/bin/lipo", "-archs", str(path)]).stdout.split()
        record["observedArchitectures"] = observed
        if observed != [ARCHITECTURES[architecture]]:
            raise ValueError(f"Mach-O architecture mismatch: {path.relative_to(root)}: {observed}")
        minimum = minimum_macos(commands[path])
        if version_tuple(minimum) > version_tuple(MIN_OS):
            raise ValueError(f"Mach-O requires macOS newer than {MIN_OS}: {path.relative_to(root)}")
        execute(["/usr/bin/codesign", "--verify", "--strict", "--verbose=2", str(path)])
        signature = execute(["/usr/bin/codesign", "--display", "--verbose=4", str(path)])
        if not re.search(r"(?m)^Signature=adhoc\s*$", signature.stdout + "\n" + signature.stderr):
            raise ValueError("Expected an explicitly verified ad-hoc signature")
        record.update(minOsVersion=minimum, sha256=shared.sha256(path), signatureVerified=True)
        record.update(dependency_evidence(path, root, commands[path], listing, commands[root / WORKER_NAME]))
    return evidence


def build_worker(work: Path, architecture: str, version: str, commit: str, *, log_path: Path | None = None) -> Path:
    skill_root = shared.REPO_ROOT / "skills/upilot-mcp"
    resources = shared.collect_skill_resources(skill_root)
    build_info = work / "upilot_build_info.json"
    build_info.write_text(json.dumps({"server_version": version, "build_channel": "release",
                                      "build_commit": commit}), encoding="utf-8")
    environment = os.environ.copy()
    environment.update(UPILOT_SERVER_VERSION=version, UPILOT_BUILD_CHANNEL="release", UPILOT_BUILD_COMMIT=commit,
                       MACOSX_DEPLOYMENT_TARGET=MIN_OS)
    command = [sys.executable, "-m", "PyInstaller", "--noconfirm", "--clean", "--onedir",
               "--name", WORKER_NAME, "--target-arch", ARCHITECTURES[architecture],
               "--distpath", str(work / "dist"),
               "--workpath", str(work / "build"), "--specpath", str(work),
               "--paths", str(shared.SERVER_ROOT / "src"),
               "--add-data", f"{build_info}{os.pathsep}upilot_mcp", "--copy-metadata", "mcp",
               "--collect-data", "mcp", "--collect-submodules", "mcp.server",
               "--collect-submodules", "mcp.shared", "--hidden-import", "mcp.types",
               "--collect-all", "websockets"]
    command.extend(shared.skill_data_arguments(skill_root, resources))
    command.append(str(shared.SERVER_ROOT / "run_upilot_mcp.py"))
    log_path = log_path or work / "pyinstaller.log"
    try:
        result = execute(command, env=environment, timeout=1200)
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
        log_path.write_text(command_output(error), encoding="utf-8")
        raise
    log_path.write_text(command_output(result), encoding="utf-8")
    root = work / "dist" / WORKER_NAME
    if not root.is_dir() or root.is_symlink():
        raise ValueError("PyInstaller did not produce an ordinary onedir directory")
    normalize_modes(root)
    return root


def write_candidate_manifest(archive: Path, architecture: str, version: str, commit: str) -> Path:
    digest = shared.sha256(archive)
    archive.with_suffix(".zip.sha256").write_text(f"{digest}  {archive.name}\n", encoding="utf-8")
    manifest = {"upmVersion": version, "serverVersion": version, "protocolVersion": "1",
                "channel": "release", "commitSha": commit, "minCompatibleUpm": version,
                "minCompatibleServer": version, "candidate": True, "signing": "ad-hoc", "notarized": False,
                "downloads": [{"platform": "macos", "architecture": architecture,
                               "format": "zip-directory-v1", "minOsVersion": MIN_OS,
                               "fileName": archive.name, "url": archive.name,
                               "sizeBytes": archive.stat().st_size, "sha256": digest}]}
    update_protocol = shared.coordinated_update_protocol_version()
    if update_protocol is not None:
        manifest["upilotUpdateProtocolVersion"] = update_protocol
    path = archive.parent / f"manifest-macos-{architecture}.json"
    path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return path


def build(architecture: str, commit: str, output: Path, report: dict) -> None:
    validate_host(architecture)
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("--commit must be a complete lowercase Git SHA")
    actual_commit = execute(["git", "-C", str(shared.REPO_ROOT), "rev-parse", "HEAD"]).stdout.strip()
    if actual_commit != commit:
        raise ValueError("Requested commit does not match the checked-out source")
    version = read_version()
    output.mkdir(parents=True, exist_ok=True)
    archive = output / f"upilot-mcp-server-{version}-macos-{architecture}.zip"
    if any(path.exists() or path.is_symlink() for path in (archive, archive.with_suffix(".zip.sha256"),
                                     output / f"manifest-macos-{architecture}.json")):
        raise FileExistsError("Candidate assets already exist; choose a fresh output directory")
    identity = shared.version_output(version, "release", commit)
    report.update(serverVersion=version, upmVersion=version, commitSha=commit,
                  host={"os": platform.mac_ver()[0], "architecture": platform.machine(),
                        "python": platform.python_version()}, versionOutputExpected=identity,
                  pyinstallerVersion=importlib.metadata.version("pyinstaller"))
    with tempfile.TemporaryDirectory(prefix="upilot-macos-build-") as temporary:
        work = Path(temporary)
        log_path = output / f"pyinstaller-macos-{architecture}.log"
        report["buildLog"] = str(log_path.resolve())
        worker_dir = build_worker(work, architecture, version, commit, log_path=log_path)
        report["machO"] = []
        sign_and_verify(worker_dir, architecture, evidence=report["machO"])
        clean = {key: value for key, value in os.environ.items()
                 if key not in {"PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV", "UPILOT_SERVER_VERSION",
                                "UPILOT_BUILD_CHANNEL", "UPILOT_BUILD_COMMIT"}}
        observed = execute([str(worker_dir / WORKER_NAME), "--version"], env=clean, timeout=30).stdout.strip()
        if observed != identity:
            raise ValueError("Bundled worker --version differs from frozen build identity")
        report["versionOutput"] = observed
        metadata = {"schemaVersion": 1, "platform": "macos", "architecture": architecture,
                    "minOsVersion": MIN_OS, "serverVersion": version, "upmVersion": version,
                    "channel": "release", "commitSha": commit, "protocolVersion": "1",
                    "workerPath": WORKER_NAME, "versionOutput": identity,
                    "candidate": True, "signing": "ad-hoc", "notarized": False}
        written = write_bundle(worker_dir, archive, metadata)
        if read_bundle(archive) != written:
            raise ValueError("Candidate archive metadata did not round-trip")
        manifest = write_candidate_manifest(archive, architecture, version, commit)
        report.update(archive=str(archive.resolve()), archiveSha256=shared.sha256(archive),
                      archiveSizeBytes=archive.stat().st_size, manifest=str(manifest.resolve()),
                      workerSha256=shared.sha256(worker_dir / WORKER_NAME), passed=True)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--architecture", choices=ARCHITECTURES, required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args(argv)
    report = {"schemaVersion": 1, "candidate": True, "signing": "ad-hoc", "notarized": False,
              "unityAcceptance": "not_run", "UnityNotRun": True, "platform": "macos",
              "architecture": args.architecture, "passed": False}
    started = time.monotonic()
    try:
        build(args.architecture, args.commit, args.output_dir.resolve(), report)
        return 0
    except Exception as error:
        report["error"] = {"type": type(error).__name__, "message": str(error), "traceback": traceback.format_exc()}
        if isinstance(error, (subprocess.CalledProcessError, subprocess.TimeoutExpired)):
            report["commandOutput"] = command_output(error)
        print(f"macOS candidate build failed: {error}", file=sys.stderr)
        traceback.print_exc()
        return 1
    finally:
        report["elapsedSeconds"] = round(time.monotonic() - started, 3)
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
