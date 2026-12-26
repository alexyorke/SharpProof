"""Summarize completed jobs from gh api --paginate --slurp in finish order."""

from datetime import datetime
import json
import sys


def timestamp(record, field):
    return datetime.fromisoformat(record[field].replace("Z", "+00:00"))


def seconds(start, end):
    return round((end - start).total_seconds())


def step_seconds(job, name):
    for step in job.get("steps") or ():
        if step["name"] == name and step.get("started_at") and step.get("completed_at"):
            return seconds(timestamp(step, "started_at"), timestamp(step, "completed_at"))
    return "—"


def report(pages):
    jobs = [job for page in pages for job in page["jobs"]
            if job.get("started_at") and job.get("completed_at") and job.get("conclusion") != "skipped"]
    if not jobs:
        print("No completed jobs to profile.")
        return
    origin = min(timestamp(job, "started_at") for job in jobs)
    print("## CI timings")
    print()
    print("Seconds from the first job start. Latest finishes appear first. "
          "Tooling and test times are included in each job's duration.")
    print()
    print("| Job | Start | Tooling | ci.sh | Duration | Finish |")
    print("| --- | ---: | ---: | ---: | ---: | ---: |")
    for job in sorted(jobs, key=lambda j: timestamp(j, "completed_at"), reverse=True):
        start, end = timestamp(job, "started_at"), timestamp(job, "completed_at")
        tooling = step_seconds(job, "Run ./.github/actions/setup-tooling")
        task = step_seconds(job, "./ci.sh " + job["name"])
        name = job["name"].replace("|", "\\|").replace("\n", " ")
        print(f"| {name} | {seconds(origin, start)} | {tooling} | {task} | "
              f"{seconds(start, end)} | {seconds(origin, end)} |")


if __name__ == "__main__":
    report(json.load(sys.stdin))
