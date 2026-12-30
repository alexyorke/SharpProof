"""Fails when a test fails that known-failures.txt does not list for this platform.

Usage: check-results.py <work folder> <runtime identifier> [expected projects]
The optional third argument is a comma-separated project list for split runs
that execute only some of the projects; empty means all 16.
"""
import collections
import fnmatch
import pathlib
import sys
import xml.etree.ElementTree as ElementTree

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
# Windows cannot print every character of a failure message otherwise.
sys.stdout.reconfigure(encoding="utf-8")
work, rid = pathlib.Path(sys.argv[1]), sys.argv[2]

known = {}
for line in (pathlib.Path(__file__).parent / "known-failures.txt").read_text(encoding="utf-8").splitlines():
    if line.strip() and not line.startswith("#"):
        platforms, test = line.split()
        if any(fnmatch.fnmatchcase(rid, platform) for platform in platforms.split(",")):
            known[test] = 0

problems = []
if (work / "not-built.txt").exists():
    problems += [f"{name} did not build" for name in (work / "not-built.txt").read_text().split()]
totals = collections.Counter()
seen = set()
# A project writes one file for each .NET version it tests.
for path in sorted((work / "results").glob("*/*.trx")):
    root = ElementTree.parse(path).getroot()
    methods = {}
    for test in root.iter(NS + "UnitTest"):
        method = test.find(NS + "TestMethod")
        methods[test.get("id")] = method.get("className").split(",")[0] + "." + method.get("name").split("(")[0]
    if not methods:
        problems.append(f"{path.parent.name} ran no tests")
    # The tests that never finished are missing from the file, so only these entries show them.
    for info in root.iter(NS + "RunInfo"):
        if info.get("outcome") == "Error":
            problems.append(f"{path.parent.name} did not finish: {(info.findtext(NS + 'Text') or '').strip()[:600]}")
    for result in root.iter(NS + "UnitTestResult"):
        outcome, name = result.get("outcome"), methods[result.get("testId")]
        seen.add(name)
        if outcome != "Failed":
            totals["passed" if outcome == "Passed" else "skipped"] += 1
        elif name in known:
            known[name] += 1
            totals["known failures"] += 1
        else:
            totals["new failures"] += 1
            message = (result.findtext(f"{NS}Output/{NS}ErrorInfo/{NS}Message") or "").strip()
            problems.append(f"{name}: {result.get('testName')}\n      {message[:600]}")

projects = {path.parent.name for path in (work / "results").glob("*/*.trx")}
expected = set(sys.argv[3].split(",")) if len(sys.argv) > 3 and sys.argv[3] else None
if expected is not None:
    if projects != expected:
        problems.append(f"expected results from {', '.join(sorted(expected))}, found {', '.join(sorted(projects))}")
elif len(projects) != 16:
    problems.append(f"expected results from 16 test projects, found {len(projects)}: {', '.join(sorted(projects))}")
print(f"{rid}: " + ", ".join(f"{count} {kind}" for kind, count in sorted(totals.items())))
for name in sorted(name for name, count in known.items() if not count and name in seen):
    print(f"  no longer fails, so remove it from known-failures.txt: {name}")
for problem in problems:
    print("  PROBLEM " + problem)
sys.exit(1 if problems else 0)
