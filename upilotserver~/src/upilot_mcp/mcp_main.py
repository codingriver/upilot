from __future__ import annotations

import asyncio
import argparse
import json
import logging
import os
import sys
import atexit

from .env import getenv
from .version import version_payload
from .daily_logs import DailyLogHandler
from .config import SERVER_LOG_LEVEL
from .diagnostic_logs import LOG_LEVELS, ProjectLogFilter, RepeatDiagnosticFilter


def _setup_logging() -> None:
    """Install one stderr/file route for the Server process and its HTTP stack."""
    root = logging.getLogger()
    if any(isinstance(f, ProjectLogFilter) for h in root.handlers for f in h.filters):
        return

    log_level = SERVER_LOG_LEVEL

    fmt = logging.Formatter(
        "[%(asctime)s] %(name)s %(levelname)s  %(message)s",
        datefmt="%Y-%m-%d %H:%M:%S",
    )
    # Capture the project level at startup. Even at Exception, errors reach stderr.
    threshold = min(LOG_LEVELS[log_level], logging.ERROR)
    diagnostics = RepeatDiagnosticFilter()
    atexit.register(diagnostics.flush)

    stderr_handler = logging.StreamHandler(sys.stderr)
    stderr_handler.addFilter(ProjectLogFilter(log_level, console=True))
    stderr_handler.setFormatter(fmt)
    stderr_handler.addFilter(diagnostics)
    handlers = [stderr_handler]

    log_file = getenv("UPILOT_LOG_FILE", "")
    if log_file:
        file_handler = DailyLogHandler(log_file)
        file_handler.addFilter(ProjectLogFilter(log_level))
        file_handler.setFormatter(fmt)
        file_handler.addFilter(diagnostics)
        handlers.append(file_handler)

    # FastMCP initializes the process root at import. Replace its default sink
    # here. Third-party protocol DEBUG logs can contain entire payloads.
    logging.basicConfig(level=max(logging.INFO, threshold), handlers=handlers, force=True)
    for name in ("upilot", "upilot_mcp"):
        logging.getLogger(name).setLevel(threshold)


def _cli() -> None:
    """Console script entry point (used by pip install / uvx)."""
    if "--version" in sys.argv[1:]:
        payload = version_payload()
        print(
            f"upilot-mcp {payload['server_version']} "
            f"channel={payload['build_channel']} "
            f"commit={payload['build_commit'] or 'unknown'} "
            f"protocol={payload['protocol_version']}"
        )
        return
    if len(sys.argv) > 1 and sys.argv[1] == "compile":
        parser = argparse.ArgumentParser(prog="upilot compile")
        parser.add_argument("--project", required=True, help="Unity project root to attach and compile.")
        parser.add_argument("--http-port", type=int, default=None, help="Override the project HTTP MCP port.")
        parser.add_argument("--timeout", type=float, default=600.0, help="Compile timeout in seconds.")
        args = parser.parse_args(sys.argv[2:])
        from .compile_driver import run_compile_driver

        result = run_compile_driver(
            args.project,
            http_port=args.http_port,
            timeout_s=max(1.0, args.timeout),
        )
        print(json.dumps(result, ensure_ascii=False, indent=2))
        raise SystemExit(0 if result.get("ok") else 1)
    from .mcp_stdio_server import main
    _setup_logging()
    try:
        asyncio.run(main())
    finally:
        if "--unity-pid" in sys.argv[1:]:
            # Unity can close its pipe readers before Server cleanup finishes.
            # Drain output here so Python's final flush cannot change exit 0 to 120.
            for stream in (sys.stdout, sys.stderr):
                if stream is None or stream.closed:
                    continue
                try:
                    stream.flush()
                except OSError:
                    with open(os.devnull, "w") as sink:
                        os.dup2(sink.fileno(), stream.fileno())


if __name__ == "__main__":
    _cli()
