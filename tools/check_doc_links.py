#!/usr/bin/env python3
"""Check that relative links and #anchors in the repository's markdown files resolve.

    python3 tools/check_doc_links.py        (or: just docs-check)

External links (http, https, mailto) are not fetched. Exit code 1 when a link is broken.
Anchors follow GitHub's slug rule closely enough for this repository (lower case, punctuation
dropped, spaces to hyphens).
"""

from __future__ import annotations

import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SKIP_DIRS = {"node_modules", ".git", ".nuxt", ".output", "bin", "obj", "venv", "dist", "storage", "test-results"}
LINK = re.compile(r"\]\(([^)\s]+)\)")
HEADING = re.compile(r"^#{1,6}\s+(.*)")
INLINE_CODE = re.compile(r"`[^`\n]*`")


def prose(text: str) -> str:
    """The text without fenced code blocks and inline code spans, which are not rendered as links (e.g. the task
    mention grammar `@[label](kind:id)`)."""
    lines, in_code = [], False
    for line in text.splitlines():
        if line.lstrip().startswith("```"):
            in_code = not in_code
            continue
        if not in_code:
            lines.append(INLINE_CODE.sub("", line))
    return "\n".join(lines)


def slug(heading: str) -> str:
    text = re.sub(r"[^\w\- ]", "", heading.strip().lower())
    return text.replace(" ", "-")


def anchors(path: Path, cache: dict[Path, set[str]]) -> set[str]:
    if path not in cache:
        found: set[str] = set()
        in_code = False
        for line in path.read_text(encoding="utf-8", errors="ignore").splitlines():
            if line.lstrip().startswith("```"):
                in_code = not in_code
                continue
            match = None if in_code else HEADING.match(line)
            if match:
                found.add(slug(match.group(1)))
        cache[path] = found
    return cache[path]


def markdown_files() -> list[Path]:
    files = []
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS and not d.startswith(".")]
        files += [Path(dirpath) / f for f in filenames if f.endswith(".md")]
    return sorted(files)


def main() -> int:
    cache: dict[Path, set[str]] = {}
    broken = []
    files = markdown_files()
    for file in files:
        text = prose(file.read_text(encoding="utf-8", errors="ignore"))
        for match in LINK.finditer(text):
            link = match.group(1)
            if re.match(r"^(https?:|mailto:)", link) or link == "#":
                continue
            if link.startswith("file:"):
                broken.append((file, link, "absolute file:// link"))
                continue
            path, _, anchor = link.partition("#")
            target = (file.parent / path).resolve() if path else file
            if path and not target.exists():
                broken.append((file, link, "missing file"))
            elif anchor and target.suffix == ".md" and target.is_file() and anchor.lower() not in anchors(target, cache):
                broken.append((file, link, "missing anchor"))
    for file, link, why in broken:
        print(f"{file.relative_to(ROOT)}: {link} ({why})")
    print(f"{len(files)} markdown files, {len(broken)} broken links")
    return 1 if broken else 0


if __name__ == "__main__":
    sys.exit(main())
