#!/usr/bin/env python3
"""Fingerprint the Foundry prompt-agent provisioning sources."""

import hashlib
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[4]


def configuration_files(root):
    agents = root / "scripts/utilities/agents"
    files = [root / "scripts/utilities/create-foundry-agents.sh"]
    files.extend(path for path in agents.rglob("*")
                 if path.is_file() and path.suffix in {".py", ".sh"})
    return sorted(files, key=lambda path: path.relative_to(root).as_posix())


def fingerprint(root, files=None, model_router=""):
    digest = hashlib.sha256()
    # Router availability is environment state, not source; include it so a newly
    # available router re-applies the content agents. Empty keeps older hashes stable.
    if model_router:
        digest.update(f"model-router:{model_router}".encode("utf-8"))
        digest.update(b"\0")
    paths = files if files is not None else configuration_files(root)
    for path in sorted(paths, key=lambda item: item.relative_to(root).as_posix()):
        digest.update(path.relative_to(root).as_posix().encode("utf-8"))
        digest.update(b"\0")
        digest.update(path.read_bytes())
        digest.update(b"\0")
    return digest.hexdigest()


if __name__ == "__main__":
    print(fingerprint(ROOT, model_router=sys.argv[1].strip() if len(sys.argv) > 1 else ""))
