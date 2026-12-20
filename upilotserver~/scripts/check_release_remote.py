#!/usr/bin/env python3
"""Confirm the release source and target have not changed on origin."""
from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import Request, urlopen


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--tag", required=True)
    args = parser.parse_args()
    try:
        repository = os.environ.get("GITHUB_REPOSITORY", "")
        token = os.environ.get("GH_TOKEN", "")
        api_root = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
        parsed = urlsplit(api_root)
        if (not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository)
                or not token or parsed.scheme != "https" or not parsed.hostname
                or parsed.username or parsed.password or parsed.query or parsed.fragment):
            raise ValueError("GitHub repository, API endpoint or token is invalid")
        if not re.fullmatch(r"[0-9a-f]{40}", args.source_commit):
            raise ValueError("Source commit must be a full lowercase SHA")
        if not re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", args.tag):
            raise ValueError("Release tag must use vMAJOR.MINOR.PATCH")
        main_ref, tag_ref = "refs/heads/main", "refs/tags/" + args.tag
        result = subprocess.run(["git", "ls-remote", "--refs", "origin", main_ref, tag_ref],
                                capture_output=True, text=True, encoding="utf-8", timeout=60, check=True)
        refs = {}
        for line in result.stdout.splitlines():
            sha, ref = line.split("\t", 1)
            if ref in refs:
                raise ValueError("Origin returned an ambiguous ref")
            refs[ref] = sha
        if refs.get(main_ref) != args.source_commit:
            raise ValueError("Origin main moved or cannot be verified")
        if tag_ref in refs:
            raise ValueError("Release tag already exists on origin")
        request = Request(f"{api_root}/repos/{repository}/releases/tags/{args.tag}",
                          headers={"Authorization": "Bearer " + token,
                                   "Accept": "application/vnd.github+json",
                                   "User-Agent": "UPilot-Release-Gate"})
        try:
            with urlopen(request, timeout=30):
                raise ValueError("GitHub Release already exists for this tag")
        except HTTPError as exc:
            if exc.code != 404:
                raise ValueError(f"Cannot verify GitHub Release absence: HTTP {exc.code}") from exc
        print(f"Verified origin main {args.source_commit}; {args.tag} and its Release do not exist")
        return 0
    except (OSError, ValueError, subprocess.SubprocessError, URLError) as exc:
        print(f"ERROR: release remote verification failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
