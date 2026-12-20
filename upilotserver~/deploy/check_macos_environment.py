#!/usr/bin/env python3
"""Bounded, non-publishing Mac CI preflight; no Unity or service is started."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import time
import traceback


def run(*args: str) -> str:
    return subprocess.run(args, check=True, capture_output=True, text=True, timeout=30).stdout.strip()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--architecture", choices=("arm64", "x64"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "status": "failed", "expectedArchitecture": args.architecture,
              "commitSha": os.environ.get("GITHUB_SHA", ""), "runId": os.environ.get("GITHUB_RUN_ID", ""),
              "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT", ""),
              "imageVersion": os.environ.get("ImageVersion", ""), "imageOS": os.environ.get("ImageOS", ""),
              "pythonVersion": platform.python_version(), "pythonArchitecture": platform.machine(),
              "unityAcceptance": "not_run", "notarized": False}
    started = time.monotonic()
    try:
        if sys.platform != "darwin":
            raise RuntimeError("Mac environment validation requires a macOS runner")
        expected = "arm64" if args.architecture == "arm64" else "x86_64"
        report.update(osVersion=run("sw_vers", "-productVersion"), kernelArchitecture=run("uname", "-m"),
                      availableDiskBytes=shutil.disk_usage(args.output.parent).free,
                      memoryBytes=int(run("sysctl", "-n", "hw.memsize")))
        if platform.machine() != expected or report["kernelArchitecture"] != expected:
            raise RuntimeError("Runner/Python architecture differs from requested native build")
        if int(report["osVersion"].split(".")[0]) < 15:
            raise RuntimeError("This validation targets macOS 15 or newer")
        if report["availableDiskBytes"] < 3 * 1024 ** 3:
            raise RuntimeError("Less than 3 GiB available for isolated Server packaging checks")
        probe = args.output.parent / "macos-abi-probe"
        run("xcrun", "clang", "-Wall", "-Wextra", "-Werror", "-o", str(probe),
            str(Path(__file__).with_name("macos_abi_probe.c")))
        report["nativeAbi"] = json.loads(run(str(probe.resolve())))
        if report["nativeAbi"]["startSeconds"] <= 0 or report["nativeAbi"]["startMicroseconds"] >= 1_000_000:
            raise RuntimeError("Native process creation identity is invalid")
        report["status"] = "passed"
    except Exception as exc:
        report["error"] = {"type": type(exc).__name__, "message": str(exc), "traceback": traceback.format_exc()}
        if isinstance(exc, (subprocess.CalledProcessError, subprocess.TimeoutExpired)):
            def decode(value):
                return value.decode("utf-8", errors="replace") if isinstance(value, bytes) else value or ""
            report["commandOutput"] = decode(exc.stdout) + "\n" + decode(exc.stderr)
        print(f"Mac environment validation failed: {exc}", file=sys.stderr)
        traceback.print_exc()
    finally:
        report["elapsedSeconds"] = round(time.monotonic() - started, 3)
        args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return 0 if report["status"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
