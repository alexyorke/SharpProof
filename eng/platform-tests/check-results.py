"""Fails when a test fails that known-failures.txt does not list for this platform.

Usage: check-results.py <work folder> <runtime identifier>
"""
import collections
import fnmatch
import pathlib
import sys
import xml.etree.ElementTree as ElementTree

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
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
results = sorted((work / "results").glob("*.trx"))
for path in results:
    root = ElementTree.parse(path).getroot()
    methods = {}
    for test in root.iter(NS + "UnitTest"):
        method = test.find(NS + "TestMethod")
        methods[test.get("id")] = method.get("className").split(",")[0] + "." + method.get("name").split("(")[0]
    if not methods:
        problems.append(f"{path.stem} ran no tests")
    if root.find(NS + "ResultSummary").get("outcome") == "Aborted":
        problems.append(f"{path.stem} stopped before it finished")
    for result in root.iter(NS + "UnitTestResult"):
        outcome, name = result.get("outcome"), methods[result.get("testId")]
        if outcome != "Failed":
            totals["passed" if outcome == "Passed" else "skipped"] += 1
        elif name in known:
            known[name] += 1
            totals["known failures"] += 1
        else:
            totals["new failures"] += 1
            message = (result.findtext(f"{NS}Output/{NS}ErrorInfo/{NS}Message") or "").strip()
            problems.append(f"{name}: {result.get('testName')}\n      {message[:600]}")

if len(results) != 16:
    problems.append(f"expected results from 16 test projects, found {len(results)}")
print(f"{rid}: " + ", ".join(f"{count} {kind}" for kind, count in sorted(totals.items())))
for name in sorted(name for name, count in known.items() if not count):
    print(f"  no longer fails, so remove it from known-failures.txt: {name}")
for problem in problems:
    print("  PROBLEM " + problem)
sys.exit(1 if problems else 0)
