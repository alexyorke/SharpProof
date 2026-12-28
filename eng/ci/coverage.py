"""Pass a successful ./ci.sh coverage result between jobs in the same CI run."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys


def expected_shards():
    lanes = json.loads(subprocess.check_output(["bash", "./ci.sh", "--list"]))
    return {"coverage-lines-" + lane for lane in lanes if lane != "self-apply"}


def fingerprint(root, expected):
    # Each artifact contains a single shard. Include the relative paths so
    # moving or substituting a shard invalidates the result, too.
    files = sorted(root.rglob("lines.tsv"))
    if len(files) != len(expected) or {p.relative_to(root).parts[0] for p in files} != expected:
        raise ValueError("Expected one lines.tsv per coverage lane: " + ", ".join(sorted(expected)))
    digest = hashlib.sha256()
    for path in files:
        if not path.stat().st_size:
            raise ValueError(f"Empty coverage shard: {path}")
        digest.update(path.relative_to(root).as_posix().encode() + b"\0")
        digest.update(hashlib.sha256(path.read_bytes()).digest())
    return digest.hexdigest()


def output(name, value):
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
        print(f"{name}={json.dumps(value)}", file=stream)


def main(command):
    expected = expected_shards()
    if command == "ready":
        available = {a["name"] for a in json.load(sys.stdin)["artifacts"] if not a["expired"]}
        output("ready", expected <= available)
        return

    root = Path("artifacts/coverage")
    inputs = fingerprint(root, expected)
    summary = root / "summary.md"
    uncovered = root / "uncovered-lines.txt"
    if command == "record":
        # The workflow only reaches this step after the canonical gate passes.
        if uncovered.read_bytes():
            raise ValueError("Cannot reuse a merge with uncovered lines")
        output("coverage", {"inputs": inputs, "summary": summary.read_text(encoding="utf-8")})
    elif command == "verify":
        result = json.loads(os.environ.get("MERGED_COVERAGE") or "{}")
        if os.environ["GITHUB_RUN_ATTEMPT"] == "1" and result.get("inputs") == inputs:
            summary.write_text(result["summary"], encoding="utf-8")
            uncovered.write_bytes(b"")
            output("reused", True)
    else:
        raise ValueError(f"Unknown command: {command}")


if __name__ == "__main__":
    main(sys.argv[1])
