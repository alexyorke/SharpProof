#!/usr/bin/env python3
"""PR coverage gate: fail when a PR adds net lines under src/ without
declaring any newly exact declarations in its measurement table.

Syntactic check only (per coordinator decision): the truth of the numbers
is audit/review responsibility; this gate enforces that the measurement
table exists and declares gained > 0, or the PR is net-negative, or the
PR touches no src/ files (src-less exemption, e.g. CI-only or prose-only
PRs), or the PR explicitly declares a soundness-fix / bug-fix change class
AND adds regression test lines under src/*Tests/, src/SharpProof.HmInference/*Checks.cs, or tests/. No census/audit
replay is attempted.

Accepted gained declarations, in priority order (maximum wins):
  * "Declarations gained exactness: N ..." / "Declarations newly exact: N"
  * table rows whose label contains "gained" or "newly exact", first
    numeric cell after the label (e.g. "| Declarations newly exact | N |")
  * table rows labelled exactly "Gained", first numeric cell
  * "A -> B" deltas on gained/exact rows (after minus before, if positive)
"not measured" parses as no declaration (gained = 0 for the gate).

Accepted soundness/bug-fix exemption (requires added test lines > 0):
  * table row "| Change class | soundness-fix |" or "| Change class | bug-fix |"
  * line "Change class: soundness-fix" or "Change class: bug-fix"

Inputs: PR_BODY, BASE_SHA, HEAD_SHA environment variables (CI), or
--body-file / --base / --head / --numstat-file (local testing).
Exit 0 = pass, 1 = fail.
"""

import argparse
import os
import re
import subprocess
import sys

NUM = r"([0-9][0-9,]*)"


def gained_from_body(body: str) -> int:
    candidates: list[int] = []

    def add(match: re.Match | None) -> None:
        if match:
            candidates.append(int(match.group(1).replace(",", "")))

    # Value position only: label, optional "exactness", colon/bold, number.
    # Denominator guard (?![0-9,/]) rejects fractions like 3010/3048.
    for match in re.finditer(
        r"declarations\s+(?:gained|newly[- ]exact)(?:\s+exactness)?\s*[:\*]*\s*" + NUM + r"(?![0-9,/])",
        body,
        re.IGNORECASE,
    ):
        add(match)

    for line in body.splitlines():
        lowered = line.lower()
        if "|" not in line:
            continue
        if "gained" in lowered or "newly exact" in lowered or "newly-exact" in lowered:
            cell_values: list[int] = []
            split_cells = line.split("|")
            value_cells = split_cells[2:] if split_cells[0].strip() == "" else split_cells[1:]
            for cell in value_cells:
                found = re.search(r"(?<![0-9,/])" + NUM + r"(?![0-9,/])", cell)
                if found:
                    cell_values.append(int(found.group(1).replace(",", "")))
            if len(cell_values) == 1:
                candidates.append(cell_values[0])
            elif len(cell_values) > 1:
                # Before/after row: gained is last minus first.
                delta = cell_values[-1] - cell_values[0]
                if delta > 0:
                    candidates.append(delta)
        if "gained" in lowered or "newly exact" in lowered or "newly-exact" in lowered:
            for before, after in re.findall(
                r"(?<![0-9,/])" + NUM + r"\s*(?:→|->)\s*" + NUM + r"(?![0-9,/])", line
            ):
                delta = int(after.replace(",", "")) - int(before.replace(",", ""))
                if delta > 0:
                    candidates.append(delta)

    for match in re.finditer(
        r"\|\s*gained\s*\|\s*\*{0,2}" + NUM + r"(?![0-9,/])", body, re.IGNORECASE
    ):
        add(match)

    return max(candidates, default=0)


def is_test_project_path(path: str) -> bool:
    return path.startswith("tests/") or re.match(r"^src/[^/]*Tests/", path) is not None


def is_test_path(path: str) -> bool:
    return (
        is_test_project_path(path)
        or re.match(r"^src/SharpProof\.HmInference/[^/]*Checks\.cs$", path) is not None
    )


def has_soundness_or_bugfix_exemption(body: str) -> bool:
    if re.search(
        r"\|\s*change\s+class\s*\|\s*\*{0,2}\s*(?:(?:soundness|bug)[- ]fix|(?:test[- ])?perf(?:-fix)?)\s*\*{0,2}\s*\|",
        body,
        re.IGNORECASE,
    ):
        return True
    if re.search(
        r"^\s*(?:[-*]\s*)?\*{0,2}change\s+class\*{0,2}\s*:\s*\*{0,2}\s*(?:(?:soundness|bug)[- ]fix|(?:test[- ])?perf(?:-fix)?)\s*\*{0,2}\b",
        body,
        re.IGNORECASE | re.MULTILINE,
    ):
        return True
    return False


def parse_numstat(text: str) -> tuple[int, int, bool, bool, int]:
    total_net = 0
    src_net = 0
    src_touched = False
    prod_src_touched = False
    tests_added = 0
    for line in text.splitlines():
        parts = line.split("\t")
        if len(parts) < 3:
            continue
        added, deleted, path = parts[0], parts[1], parts[2]
        net = 0
        if added != "-":
            added_int = int(added)
            net += added_int
            if is_test_path(path):
                tests_added += added_int
        if deleted != "-":
            net -= int(deleted)
        total_net += net
        if path.startswith("src/"):
            src_touched = True
            src_net += net
            if not is_test_project_path(path):
                prod_src_touched = True
    return total_net, src_net, src_touched, prod_src_touched, tests_added


def git_numstat(base: str, head: str) -> str:
    result = subprocess.run(
        ["git", "diff", "--numstat", f"{base}...{head}"],
        check=True,
        capture_output=True,
        text=True,
    )
    return result.stdout


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--body-file", help="file containing the PR body")
    parser.add_argument("--base", default=os.environ.get("BASE_SHA", ""))
    parser.add_argument("--head", default=os.environ.get("HEAD_SHA", ""))
    parser.add_argument("--numstat-file", help="precomputed git numstat output (testing)")
    args = parser.parse_args()

    if args.body_file:
        with open(args.body_file, encoding="utf-8") as handle:
            body = handle.read()
    else:
        body = os.environ.get("PR_BODY", "")

    if args.numstat_file:
        with open(args.numstat_file, encoding="utf-8") as handle:
            numstat = handle.read()
    else:
        try:
            numstat = git_numstat(args.base, args.head)
        except (subprocess.CalledProcessError, FileNotFoundError) as error:
            print(f"FAIL: could not compute base...head diff ({error}).", file=sys.stderr)
            return 1

    total_net, src_net, src_touched, prod_src_touched, tests_added = parse_numstat(numstat)
    gained = gained_from_body(body)
    exemption = has_soundness_or_bugfix_exemption(body)

    print(f"whole-PR net lines: {total_net:+d}")
    print(f"src/ net lines: {src_net:+d} (src/ touched: {str(src_touched).lower()}, prod src/ touched: {str(prod_src_touched).lower()})")
    print(f"declared newly exact declarations: {gained}")
    print(f"test lines added: {tests_added}")
    print(f"declared soundness/bug-fix exemption: {str(exemption).lower()}")

    if not src_touched:
        print("PASS: src/-less exemption (no src/ files changed).")
        return 0
    if not prod_src_touched:
        print("PASS: test-only exemption (only src/*Tests/, tests/, or non-src/ files changed).")
        return 0
    if gained > 0:
        print("PASS: measurement table declares newly exact declarations > 0.")
        return 0
    if total_net <= 0:
        print("PASS: whole-PR net lines <= 0.")
        return 0
    if exemption and tests_added > 0:
        print("PASS: soundness/bug-fix exemption (explicit change class declared and regression tests added).")
        return 0

    print(
        "FAIL: net lines are positive, src/ is touched, and the PR body "
        "declares 0 newly exact declarations (or 'not measured').\n"
        "Add a measurement row such as "
        "'| Declarations newly exact | N |' with N > 0, reduce the PR to "
        "net <= 0 lines, declare '| Change class | soundness-fix |' (or "
        "'bug-fix') with added regression tests under src/*Tests/, "
        "src/SharpProof.HmInference/*Checks.cs, or tests/, or keep the change src/-less.",
        file=sys.stderr,
    )
    return 1


if __name__ == "__main__":
    sys.exit(main())
