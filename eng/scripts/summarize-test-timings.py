"""Report the slowest VSTest cases in one CI job's TRX files."""

import html
from pathlib import Path
import sys
import xml.etree.ElementTree as ET


def read_results(path):
    root = ET.parse(path).getroot()
    fixtures = {
        test.get("id"): method.get("className", "").rsplit(".", 1)[-1]
        for test in root.findall(".//{*}UnitTest")
        if (method := test.find("{*}TestMethod")) is not None
    }
    for result in root.findall(".//{*}UnitTestResult"):
        duration = result.get("duration")
        if not duration:
            continue
        hours, minutes, seconds = duration.split(":")
        elapsed = int(hours) * 3600 + int(minutes) * 60 + float(seconds)
        fixture = fixtures.get(result.get("testId"), "")
        name = result.get("testName", "")
        if fixture:
            name = f"{fixture}.{name}"
        yield elapsed, path.stem, name, result.get("outcome", "")


def cell(value):
    # Test names can contain source snippets, newlines, and Markdown table separators.
    text = " ".join(value.split())
    if len(text) > 180:
        text = text[:177] + "..."
    return html.escape(text).replace("|", "&#124;")


def summarize(directory, lane):
    print(f"## Slowest tests in {lane}")
    print()
    results = []
    for path in sorted(directory.glob("*.trx")):
        try:
            results.extend(read_results(path))
        except (ET.ParseError, OSError, ValueError) as error:
            print(f"Could not read {cell(path.name)}. {cell(str(error))}")
            print()

    if not results:
        print("No test timings were recorded.")
        return

    print(f"Individual durations for {len(results):,} tests. Parallel tests can overlap.")
    print()
    print("| Duration | Project | Test | Outcome |")
    print("| ---: | --- | --- | --- |")
    for seconds, project, name, outcome in sorted(results, reverse=True)[:10]:
        print(f"| {seconds:.3f} s | {cell(project)} | <code>{cell(name)}</code> | {cell(outcome)} |")


if __name__ == "__main__":
    summarize(Path(sys.argv[1]), sys.argv[2])
