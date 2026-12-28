"""Give older PR runs first access to runners without waiting for test results."""

import json
import os
import subprocess
import time


def api(path):
    endpoint = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/{path}"
    return json.loads(subprocess.check_output(["gh", "api", endpoint], timeout=10))


def admit(run_number, fetch=api, clock=time.monotonic, sleep=time.sleep):
    # Only one plan polls. Bound its runner use even if an older job cannot
    # start, and never use a scheduling problem to skip any validation.
    start = clock()
    deadline = start + 180
    try:
        page = fetch("workflows/ci.yml/runs?event=pull_request&per_page=100")
        older = sorted((run["run_number"], run["id"]) for run in page["workflow_runs"]
                       if run["run_number"] < run_number and run["status"] in ("queued", "in_progress"))
        for number, run_id in older:
            # Once a run drains its queue it cannot add more matrix jobs.
            # Ignore plans still waiting to enter this same concurrency group.
            while True:
                if clock() >= deadline:
                    print("::warning::PR admission wait reached three minutes. Releasing all lanes.")
                    return
                jobs = fetch(f"runs/{run_id}/jobs?per_page=100")["jobs"]
                waiting = [job for job in jobs if job["name"] != "plan" and job["status"] == "queued"]
                if not waiting:
                    break
                remaining = max(0, deadline - clock())
                print(f"CI #{number} has {len(waiting)} queued jobs. Waiting for starts.", flush=True)
                sleep(min(10, remaining))
    except (OSError, subprocess.SubprocessError, ValueError, KeyError, TypeError) as error:
        print(f"::warning::Runner queue unavailable ({type(error).__name__}). Releasing all lanes.")
        return
    print(f"Checked {len(older)} earlier PR runs in {clock() - start:.1f}s. Releasing all lanes.")


if __name__ == "__main__":
    admit(int(os.environ["GITHUB_RUN_NUMBER"]))
