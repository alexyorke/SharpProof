"""Tooling regressions with real Git/PowerShell and mocked external work.

Run tests/tooling/run.sh on the Docker host with the prepared tooling image.
No .NET build, test campaign, network access, or nested Docker is required.
"""

import concurrent.futures
import fcntl
import functools
import hashlib
import http.server
import importlib.util
import json
import os
from pathlib import Path
import re
import selectors
import shutil
import signal
import subprocess
import sys
import tarfile
import tempfile
import textwrap
import threading
import time
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
GIT = shutil.which("git")

spec = importlib.util.spec_from_file_location("release_trust", REPOSITORY / "eng/scripts/Check-ReleaseTrust.py")
release_trust = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release_trust)


class ReleaseTrustTests(unittest.TestCase):
    def setUp(self):
        self.sha = "a" * 40
        self.workflow = {"id": 7, "path": ".github/workflows/ci.yml", "state": "active"}
        self.run = {"id": 10, "workflow_id": 7, "path": self.workflow["path"],
                    "head_sha": self.sha, "head_branch": "master", "event": "push",
                    "repository": {"id": 42}, "head_repository": {"id": 42},
                    "status": "completed", "conclusion": "success"}

    def test_accepts_exact_canonical_success(self):
        release_trust.validate_run(self.run, self.workflow, self.sha, 42)

    def test_rejects_forged_pending_failed_and_wrong_commit_runs(self):
        for change in ({"head_sha": "b" * 40}, {"workflow_id": 8},
                       {"path": ".github/workflows/impostor.yml"}, {"head_branch": "Master"},
                       {"event": "pull_request"}, {"repository": {"id": 43}},
                       {"head_repository": {"id": 43}}, {"status": "in_progress"},
                       {"conclusion": "failure"}, {"conclusion": "cancelled"}):
            with self.subTest(change=change), self.assertRaises(ValueError):
                release_trust.validate_run(dict(self.run, **change), self.workflow, self.sha, 42)

    def test_dispatch_and_forks_cannot_authorize_publication(self):
        for repository, event in (("other/SharpProof", "push"),
                                  (release_trust.REPOSITORY, "workflow_dispatch")):
            with self.subTest(event=event), self.assertRaises(ValueError):
                release_trust.check(self.sha, "refs/tags/v1.0.0", repository, event,
                                    lambda route: self.fail("Must reject before API access"))

    def test_latest_attempt_must_pass_and_commit_must_be_on_master(self):
        def fetch(route):
            if route == "":
                return {"full_name": release_trust.REPOSITORY, "default_branch": "master", "id": 42}
            if route.startswith("compare/"):
                return {"status": "ahead", "merge_base_commit": {"sha": self.sha}}
            if "/runs?" in route:
                return {"workflow_runs": [dict(self.run, id=9), self.run]}
            if route == "actions/runs/10":
                return dict(self.run, conclusion="failure")
            return self.workflow
        with self.assertRaisesRegex(ValueError, "Latest CI attempt"):
            release_trust.check(self.sha, "refs/tags/v1.0.0", release_trust.REPOSITORY, "push", fetch)
        def diverged(route):
            return {"status": "diverged"} if route.startswith("compare/") else fetch(route)
        with self.assertRaisesRegex(ValueError, "not an ancestor"):
            release_trust.check(self.sha, "refs/tags/v1.0.0", release_trust.REPOSITORY, "push", diverged)


class CiAdmissionTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location("admission", REPOSITORY / "eng/ci/admit.py")
        self.admission = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.admission)
        self.now = 0

    def wait(self, seconds):
        self.now += seconds

    def test_only_plans_queue_and_every_lane_still_runs_after_the_plan(self):
        workflow = (REPOSITORY / ".github/workflows/ci.yml").read_text()
        plan, lanes = workflow.split("\n  lanes:\n")
        self.assertIn("cancel-in-progress: ${{ github.event_name == 'pull_request' }}", plan)
        self.assertIn("github.event_name == 'pull_request' && 'ci-pr-admission'", plan)
        self.assertIn("      queue: max\n", plan)
        self.assertIn("run: python3 eng/ci/admit.py", plan)
        self.assertTrue(lanes.startswith("    needs: plan\n"))
        self.assertNotIn("max-parallel:", lanes)

    def test_waits_for_older_jobs_to_start_but_never_for_their_completion(self):
        calls = []

        def fetch(path):
            calls.append(path)
            if path == "workflows/ci.yml/runs?event=pull_request&per_page=100":
                return {"workflow_runs": [
                    dict(run_number=n, id=n + 100, status=status) for n, status in
                    [(5, "queued"), (4, "in_progress"), (3, "queued"), (2, "in_progress"), (1, "completed")]]}
            if path == "runs/102/jobs?per_page=100":
                return {"jobs": [dict(name="worker-b", status="queued" if self.now == 0 else "in_progress")]}
            self.assertEqual("runs/103/jobs?per_page=100", path)
            return {"jobs": [dict(name="plan", status="queued"), dict(name="build", status="completed")]}

        self.admission.admit(4, fetch, lambda: self.now, self.wait)
        self.assertEqual(10, self.now)
        self.assertEqual(4, len(calls))

    def test_unavailable_or_stuck_queue_releases_the_matrix(self):
        def offline(path):
            raise subprocess.TimeoutExpired("gh", 10)

        def stuck(path):
            if path.startswith("workflows/"):
                return {"workflow_runs": [dict(run_number=1, id=101, status="queued")]}
            return {"jobs": [dict(name="projects", status="queued")]}

        self.admission.admit(2, offline, lambda: self.now, self.wait)
        self.assertEqual(0, self.now)
        self.admission.admit(2, stuck, lambda: self.now, self.wait)
        self.assertEqual(180, self.now)


class CiTimingTests(unittest.TestCase):
    def report(self, pages):
        return subprocess.run(
            [sys.executable, str(REPOSITORY / "eng/ci/timings.py")],
            input=json.dumps(pages), text=True, capture_output=True, timeout=10)

    def test_latest_finish_first_with_setup_and_task_times(self):
        def timed(name, start, end):
            return dict(name=name, started_at="2026-07-01T00:00:" + start + "Z",
                        completed_at="2026-07-01T00:00:" + end + "Z")

        package = timed("package-0", "05", "45")
        package["steps"] = [timed("Run ./.github/actions/setup-tooling", "07", "15"),
                            timed("./ci.sh package-0", "15", "42")]
        report = self.report([{"jobs": [timed("plan", "00", "04"), package]},
                              {"jobs": [timed("late", "30", "48"),
                                        dict(name="image", conclusion="skipped"),
                                        dict(name="coverage", completed_at=None)]}])
        self.assertEqual(0, report.returncode, report.stderr)
        self.assertIn("| package-0 | 5 | 8 | 27 | 40 | 45 |", report.stdout)
        self.assertIn("| late | 30 | — | — | 18 | 48 |", report.stdout)
        self.assertLess(report.stdout.index("| late |"), report.stdout.index("| package-0 |"))
        self.assertNotIn("| image |", report.stdout)
        self.assertNotIn("| coverage |", report.stdout)


class ToolingTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="sharpproof-tooling-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.repo = self.root / "repo"
        self.bin = self.root / "bin"
        self.repo.mkdir()
        self.bin.mkdir()
        self.log = self.root / "docker.jsonl"
        self.env = os.environ.copy()
        for key in ("SHARPPROOF_TOOLING_IMAGE", "SHARPPROOF_WINDOWS_NATIVE_CACHE",
                    "SHARPPROOF_MUSL_NATIVE_CACHE", "SHARPPROOF_FREEBSD_NATIVE_CACHE",
                    "SHARPPROOF_IMAGE_REGISTRY", "SHARPPROOF_IMAGE_PUSH",
                    "SHARPPROOF_LINT_CACHE",
                    "GITHUB_STEP_SUMMARY", "GITHUB_ACTIONS",
                    "SHARPPROOF_CONTAINER_CPU_LIMIT", "SHARPPROOF_CONTAINER_MEMORY_LIMIT",
                    "SHARPPROOF_TMPFS_SIZE", "SHARPPROOF_CI_PACKAGE_VERSION",
                    "SHARPPROOF_CLEAN_NUGET_VOLUME", "SHARPPROOF_CLEAN_DOTNET_VOLUME",
                    "SHARPPROOF_REQUIRE_FRESH_IMAGE", "SHARPPROOF_IMAGE_SCAN_BASE"):
            self.env.pop(key, None)
        # PowerShell initializes profile/cache directories before loading a script.
        # Keep those writes private to each fixture on the container's /tmp mount.
        for key in ("HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR"):
            directory = self.root / key.lower()
            directory.mkdir(mode=0o700)
            self.env[key] = str(directory)
        self.env.update(PATH=str(self.bin) + os.pathsep + self.env["PATH"],
                        COMPOSE_PROJECT_NAME="tooling-regression", MOCK_DOCKER_LOG=str(self.log),
                        LONGFUZZ_MINUTES="1", LONGFUZZ_SEED_BASE="1")
        self.copy("ci.sh")
        self.write("tests/tooling/run.sh", 'docker mocked-tooling-regressions "$@"\n')
        self.write("eng/scripts/Test-SharpProofConsumerBaseline.sh", 'docker mocked-consumer-baseline "$@"\n')
        self.command("docker", r'''
            import fcntl, json, os, pathlib, sys, time
            args = sys.argv[1:]
            mounts = [args[i + 1] for i, value in enumerate(args) if value == "--volume"]
            pointers = {}
            for mount in mounts:
                if mount.endswith(":/workspace/SharpProof/.git:ro"):
                    path = mount.rsplit(":", 2)[0]
                    pointers[path] = pathlib.Path(path).read_text()
            env_keys = (
                "COMPOSE_PROJECT_NAME",
                "SHARPPROOF_TOOLING_IMAGE",
                "SHARPPROOF_CONTAINER_CPU_LIMIT",
                "SHARPPROOF_CONTAINER_MEMORY_LIMIT",
                "SHARPPROOF_TMPFS_SIZE",
                "GITHUB_ACTIONS",
                "SHARPPROOF_CONCURRENCY_LEASE",
                "SHARPPROOF_CI_PACKAGE_VERSION",
                "SHARPPROOF_CLEAN_NUGET_VOLUME",
                "SHARPPROOF_CLEAN_DOTNET_VOLUME",
                "DOTNET_TieredPGO",
            )
            env_snapshot = {k: os.environ.get(k) for k in env_keys if k in os.environ}
            with open(os.environ["MOCK_DOCKER_LOG"], "a") as log:
                fcntl.flock(log.fileno(), fcntl.LOCK_EX)
                log.write(json.dumps({"args": args, "pointers": pointers, "env": env_snapshot}) + "\n")
                log.flush()
                fcntl.flock(log.fileno(), fcntl.LOCK_UN)
            if args[:2] == ["image", "inspect"]:
                if "--format" in args:
                    fmt = args[args.index("--format") + 1]
                    label = os.environ.get("MOCK_IMAGE_TREE_LABEL", "")
                    if "json" in fmt:
                        print(json.dumps({"io.sharpproof.tooling.tree": label}) if label else "{}")
                    elif label:
                        print(label)
                sys.exit(int(os.environ.get("MOCK_IMAGE_INSPECT_STATUS", "0")))
            if "doctor" in args and "-Format" in args and args[args.index("-Format") + 1].lower() == "json":
                print(json.dumps({"schemaVersion": 1, "checks": [{"name": "sdk", "status": "ok"}]}))
            if args[:3] == ["buildx", "imagetools", "inspect"]:
                print("sha256:" + "a" * 64)
            if args[0] == "pull":
                sys.exit(int(os.environ.get("MOCK_PULL_STATUS", "0")))
            fail_token = os.environ.get("MOCK_FAIL_ARG", "")
            if fail_token and fail_token in args:
                print(f"mocked failure on {fail_token}", file=sys.stderr)
                sys.exit(1)
            if "-TaskGroup" in args and args[args.index("-TaskGroup") + 1] == "ProjectsWithoutFuzz":
                base_dir = pathlib.Path(args[args.index("--project-directory") + 1]) if "--project-directory" in args else pathlib.Path.cwd()
                reports = base_dir / "artifacts/api-coverage"
                reports.mkdir(parents=True, exist_ok=True)
                for kind in ("catalog", "intrinsic"):
                    for extension in ("json", "md"):
                        path = reports / f"{kind}-test-evidence.{extension}"
                        if path.name != os.environ.get("MOCK_MISSING_REPORT"):
                            path.write_text(kind + " evidence")
                sys.exit(int(os.environ.get("MOCK_PROJECTS_STATUS", "0")))
            if "SHARPPROOF_LONGFUZZ_OUTPUT=/workspace/LongFuzzOutput" in args:
                mount = next(m for m in mounts if m.endswith(":/workspace/LongFuzzOutput"))
                output = pathlib.Path(mount.rsplit(":", 1)[0])
                (output / "events.log").write_text("::notice::current fuzz progress\n")
                (output / "stats-mock.json").write_text(json.dumps({"Harness": "mock", "Cases": 1,
                    "SeedStart": 1, "LastSeed": 1, "ElapsedMinutes": 1, "Hits": 0}))
                if os.environ.get("MOCK_FUZZ_HIT") == "1":
                    (output / "hits.jsonl").write_text(json.dumps({"Severity": "error"}) + "\n")
                if "MOCK_FUZZ_RELEASE" in os.environ:
                    deadline = time.monotonic() + 20
                    while not pathlib.Path(os.environ["MOCK_FUZZ_RELEASE"]).exists():
                        if time.monotonic() > deadline:
                            sys.exit(99)
                        time.sleep(0.02)
        ''')
        self.command("jq", r'''
            import json, sys
            records = [json.loads(line) for line in open(sys.argv[-1]) if line.strip()]
            if "-s" in sys.argv:
                print(sum(r.get("Severity") == "error" for r in records))
            elif "-r" in sys.argv:
                print("| mock | 1 | 1..1 | 1 | 0 |")
            else:
                print("mock finding")
        ''')

    def write(self, relative, content):
        path = self.repo / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(textwrap.dedent(content), encoding="utf-8")
        return path

    def copy(self, relative):
        return self.write(relative, (REPOSITORY / relative).read_text(encoding="utf-8"))

    def command(self, name, body):
        path = self.bin / name
        path.write_text("#!" + sys.executable + "\n" + textwrap.dedent(body), encoding="utf-8")
        path.chmod(0o755)

    def git(self, *args):
        return subprocess.run([GIT, "-C", str(self.repo), *args], env=self.env,
                              check=True, capture_output=True, text=True, timeout=15)

    def initialize_git(self):
        self.git("init", "-q")
        self.git("config", "user.email", "tooling-test@example.invalid")
        self.git("config", "user.name", "Tooling regression")
        self.git("add", ".")
        self.git("commit", "-qm", "fixture")

    def ci(self, *lanes, env=None):
        return subprocess.run(["bash", str(self.repo / "ci.sh"), *lanes],
                              env=env or self.env, capture_output=True, text=True, timeout=30)

    def calls(self):
        return [json.loads(line) for line in self.log.read_text().splitlines()]

    def test_task_snapshot_uses_the_checked_out_revision(self):
        self.check_task_snapshot("build", "tested\n")

    def test_package_snapshot_preserves_the_clean_revision(self):
        self.check_task_snapshot("pack", "old\n")

    def test_preflight_clean_head_only_skips_matching_local_source_scans(self):
        self.write("source.txt", "original\n")
        self.write(".gitignore", "artifacts/\nnupkgs/\n")
        self.initialize_git()
        head = self.git("rev-parse", "HEAD").stdout.strip()
        self.env.update(SHARPPROOF_REPO_ROOT=str(self.repo), SHARPPROOF_PREFLIGHT_CLEAN_HEAD=head,
                        MOCK_REAL_GIT=GIT, MOCK_SCAN_LOG=str(self.log))
        self.command("git", '''
            import os, sys
            args = sys.argv[1:]
            if os.environ["SHARPPROOF_REPO_ROOT"] in args and ("diff" in args or "ls-files" in args):
                with open(os.environ["MOCK_SCAN_LOG"], "a") as log:
                    log.write("scan\\n")
            os.execv(os.environ["MOCK_REAL_GIT"], [os.environ["MOCK_REAL_GIT"], *args])
        ''')
        self.command("pwsh", '''
            from pathlib import Path
            for path in ("source.txt", "pending.txt", "nupkgs/input.nupkg"):
                if Path(path).is_file():
                    target = Path("artifacts") / Path(path).name
                    target.write_bytes(Path(path).read_bytes())
        ''')

        def run(command, **overrides):
            self.log.unlink(missing_ok=True)
            return subprocess.run(["bash", str(REPOSITORY / "eng/container/entrypoint.sh"), command],
                                  cwd=self.repo, env=dict(self.env, **overrides),
                                  capture_output=True, text=True, timeout=20)

        result = run("docs")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertFalse(self.log.exists())
        self.assertEqual("original\n", (self.repo / "artifacts/source.txt").read_text())
        self.write("source.txt", "edited\n")
        self.write("pending.txt", "added\n")
        self.write("nupkgs/input.nupkg", "package\n")
        for overrides in ({"SHARPPROOF_PREFLIGHT_CLEAN_HEAD": "0" * 40}, {"GITHUB_ACTIONS": "true"}):
            result = run("docs", **overrides)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertTrue(self.log.exists())
            self.assertEqual("edited\n", (self.repo / "artifacts/source.txt").read_text())
            self.assertEqual("added\n", (self.repo / "artifacts/pending.txt").read_text())
            self.assertEqual("package\n", (self.repo / "artifacts/input.nupkg").read_text())
        result = run("pack")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("requires clean exact-commit source", result.stderr)

    def check_task_snapshot(self, command, expected):
        self.write(".gitignore", "artifacts/\n")
        self.write("source.txt", "old\n")
        self.initialize_git()
        if command == "build":
            self.write("source.txt", "tested\n")
        self.write("nupkgs/input.txt", "archive\n")
        self.env.update(SHARPPROOF_REPO_ROOT=str(self.repo), MOCK_REAL_GIT=GIT)
        # Advance the source branch between checking out the task and copying edits.
        self.command("git", r'''
            import os, subprocess, sys
            real = os.environ["MOCK_REAL_GIT"]
            args = sys.argv[1:]
            if "checkout" in args and "--detach" in args:
                subprocess.run([real, *args], check=True)
                from pathlib import Path
                root = Path(os.environ["SHARPPROOF_REPO_ROOT"])
                (root / "source.txt").write_text("tested\n")
                subprocess.run([real, "-C", root, "commit", "-qam", "publish fixture"], check=True)
                (root / "pending.txt").write_text("uncommitted\n")
            else:
                os.execv(real, [real, *args])
        ''')
        self.command("pwsh", r'''
            from pathlib import Path
            Path("artifacts/result.txt").write_text(Path("source.txt").read_text())
            Path("artifacts/archive.txt").write_text(Path("nupkgs/input.txt").read_text())
            if Path("pending.txt").is_file():
                Path("artifacts/pending.txt").touch()
        ''')
        result = subprocess.run(["bash", str(REPOSITORY / "eng/container/entrypoint.sh"), command],
                                cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=20)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(expected, (self.repo / "artifacts/result.txt").read_text())
        self.assertEqual("archive\n", (self.repo / "artifacts/archive.txt").read_text())
        self.assertEqual(command == "build", (self.repo / "artifacts/pending.txt").exists())

    def test_pull_requests_scan_the_image_only_when_its_inputs_change(self):
        self.write("eng/container/Dockerfile", "FROM scratch\n")
        self.write("notes.txt", "base\n")
        self.initialize_git()
        base = self.git("rev-parse", "HEAD").stdout.strip()

        def scans(base_sha):
            self.log.unlink(missing_ok=True)
            env = dict(self.env)
            if base_sha is not None:
                env["SHARPPROOF_IMAGE_SCAN_BASE"] = base_sha
            result = self.ci("repository", env=env)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            return any(call["args"][-1:] == ["scan-image"] for call in self.calls())

        self.write("notes.txt", "changed\n")
        self.git("commit", "-qam", "unrelated")
        self.assertFalse(scans(base))
        # Master pushes and local runs give no base, so they always scan.
        self.assertTrue(scans(None))
        # A base that cannot be read counts as a change.
        self.assertTrue(scans("0" * 40))
        self.write("eng/container/Dockerfile", "FROM scratch\nRUN true\n")
        self.git("commit", "-qam", "image")
        self.assertTrue(scans(base))

    def test_image_override_reaches_build_lint_and_scan(self):
        self.initialize_git()
        self.env["SHARPPROOF_TOOLING_IMAGE"] = "example.invalid/custom:tested"
        result = self.ci("image", "repository", "gates-corpus-b", "self-apply")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        records = self.calls()
        calls = [call["args"] for call in records]
        self.assertTrue(any("--tag" in a and a[a.index("--tag") + 1] == self.env["SHARPPROOF_TOOLING_IMAGE"] for a in calls))
        # Lint and image scan run directly inside the single unified tooling container with zero Docker socket mount.
        self.assertFalse(any("anchore/grype" in token for a in calls for token in a))
        self.assertFalse(any("/var/run/docker.sock" in token for a in calls for token in a))
        self.assertFalse(any("eng/lint/Dockerfile" in token for a in calls for token in a))
        tooling_cmds = [a[a.index("tooling") + 1:] for a in calls if a[:1] == ["compose"] and "tooling" in a]
        self.assertIn(["lint"], tooling_cmds)
        self.assertIn(["scan-image"], tooling_cmds)
        # The repository checks run side by side, after one container has created the volumes.
        initialize = tooling_cmds.index(["dev", "-c", "true"])
        self.assertLess(initialize, tooling_cmds.index(["lint"]))
        self.assertLess(initialize, tooling_cmds.index(["scan-image"]))
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "GatesRepositoryCI"], tooling_cmds)
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "GatesCorpusB"], tooling_cmds)
        for record in records:
            if record["args"][:1] == ["compose"]:
                self.assertEqual("example.invalid/custom:tested", record["env"]["SHARPPROOF_TOOLING_IMAGE"])
        self.assertIn(["mocked-tooling-regressions", "-v"], calls)
        self.assertIn(["mocked-consumer-baseline"], calls)

    def test_default_image_and_ordinary_checkout(self):
        self.initialize_git()
        result = self.ci("image", "build")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("tooling-regression-tooling:local", self.calls()[0]["args"])
        self.assertFalse(self.calls()[1]["pointers"])

    def test_tooling_cache_requires_verified_provenance_and_patched_cli(self):
        self.initialize_git()
        self.env["SHARPPROOF_IMAGE_REGISTRY"] = "ghcr.io/alexyorke/sharpproof-tooling"
        self.command("gh", '''
            import os, sys
            if sys.argv[1] == "--version":
                print("gh version " + os.environ["MOCK_GH_VERSION"])
            else:
                sys.exit(int(os.environ["MOCK_ATTESTATION_STATUS"]))
        ''')
        for version, status, pull in (("2.101.0", "0", "0"), ("2.104.0", "1", "0"),
                                      ("2.104.0", "0", "1"), ("2.104.0", "0", "0")):
            with self.subTest(version=version, status=status, pull=pull):
                trusted = version == "2.104.0" and status == "0"
                hit = trusted and pull == "0"
                self.log.unlink(missing_ok=True)
                env = dict(self.env, MOCK_GH_VERSION=version, MOCK_ATTESTATION_STATUS=status, MOCK_PULL_STATUS=pull)
                result = self.ci("image", env=env)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                calls = [call["args"] for call in self.calls()]
                pulls = [a for a in calls if a[0] == "pull"]
                self.assertEqual(trusted, bool(pulls))
                self.assertEqual(not hit, any(a[:2] == ["buildx", "build"] for a in calls))
                if trusted:
                    self.assertEqual(self.env["SHARPPROOF_IMAGE_REGISTRY"] + "@sha256:" + "a" * 64,
                                     pulls[0][-1])

                # Before native cache restoration the action can only pull.
                # A miss returns control to the action without building.
                self.log.unlink()
                probe = self.ci("image-pull", env=env)
                self.assertEqual(hit, probe.returncode == 0, probe.stdout + probe.stderr)
                calls = [call["args"] for call in self.calls()]
                self.assertEqual(hit, any(a[0] == "tag" for a in calls))
                self.assertFalse(any(a[:2] == ["buildx", "build"] for a in calls))

    def test_publisher_builds_fresh_and_reports_pushed_digest_for_attestation(self):
        self.initialize_git()
        output = self.root / "outputs"
        registry = "ghcr.io/alexyorke/sharpproof-tooling"
        env = dict(self.env, SHARPPROOF_IMAGE_REGISTRY=registry, SHARPPROOF_IMAGE_PUSH="1",
                   GITHUB_OUTPUT=str(output))
        result = self.ci("image", env=env)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [call["args"] for call in self.calls()]
        self.assertEqual(["buildx", "tag", "push", "buildx"], [args[0] for args in calls])
        self.assertEqual("build", calls[0][1])
        self.assertEqual(calls[2][-1], calls[3][3])
        self.assertEqual(["image-name=" + registry, "image-digest=sha256:" + "a" * 64],
                         output.read_text().splitlines())

    def test_projects_requires_fresh_api_evidence_and_keeps_coverage_failures(self):
        self.initialize_git()
        summary = self.root / "summary"
        self.env["GITHUB_STEP_SUMMARY"] = str(summary)
        result = self.ci("projects")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("catalog evidence", summary.read_text())
        self.assertIn("intrinsic evidence", summary.read_text())
        for report in ("catalog-test-evidence.json", "intrinsic-test-evidence.json",
                       "catalog-test-evidence.md", "intrinsic-test-evidence.md"):
            with self.subTest(report=report):
                self.write("artifacts/api-coverage/" + report, "stale")
                result = self.ci("projects", env=dict(self.env, MOCK_MISSING_REPORT=report))
                self.assertNotEqual(0, result.returncode)
                self.assertIn(report, result.stderr)
        result = self.ci("projects", env=dict(self.env, MOCK_PROJECTS_STATUS="1"))
        self.assertNotEqual(0, result.returncode)

    def test_tooling_tag_tracks_lint_package_lockfile_and_retires_lint_image(self):
        self.copy("eng/container/Dockerfile")
        self.write("eng/lint/package.json", '{"name":"lint","version":"1.0.0"}\n')
        self.write("eng/lint/package-lock.json", '{"lockfileVersion":3}\n')
        self.initialize_git()

        # Separate lint-image commands are retired now that lint tools live in the unified image.
        for retired in ("lint-image", "lint-image-key"):
            res = self.ci(retired)
            self.assertNotEqual(0, res.returncode)

        def build_label():
            self.log.unlink(missing_ok=True)
            res = self.ci("image")
            self.assertEqual(0, res.returncode, res.stdout + res.stderr)
            args = self.calls()[0]["args"]
            return args[args.index("--label") + 1]

        before = build_label()
        self.assertRegex(before, r"^io\.sharpproof\.tooling\.tree=[0-9a-f]{64}$")
        self.write("eng/lint/package-lock.json", '{"lockfileVersion":3,"updated":true}\n')
        self.git("add", "eng/lint/package-lock.json")
        after = build_label()
        self.assertNotEqual(before, after, "Updating eng/lint/package-lock.json must change io.sharpproof.tooling.tree.")

    def test_linked_worktree_mounts_metadata_for_all_compose_lanes(self):
        self.initialize_git()
        common = self.repo / ".git"
        linked = self.root / "linked"
        self.git("worktree", "add", "--detach", str(linked), "HEAD")
        self.repo = linked
        result = self.ci("build", "repository", "gates-corpus-b", "self-apply", "worker-b", "projects", "fuzz-0", "coverage")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [call for call in self.calls() if call["args"][:1] == ["compose"] and "run" in call["args"]]
        # All checks including lint, scan-image, and coverage-merge run in the unified tooling service.
        self.assertFalse(any("eng/ci/compose.prebuilt-lint.yaml" in call["args"] for call in calls))
        commands = [call["args"][call["args"].index("tooling") + 1:] for call in calls]
        self.assertEqual({"dev", "security", "format-check", "lint", "scan-image", "docs", "layout", "test", "coverage", "coverage-merge", "self-apply"},
                         {command[0] for command in commands})
        self.assertIn(["security", "-Configuration", "Release", "-IncludeIsolatedCoverage"], commands)
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "ProjectsWithoutFuzz"], commands)
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "WorkerB"], commands)
        self.assertIn(["coverage-merge", "-MinimumLinePercent", "100"], commands)
        self.assertIn(["scan-image"], commands)
        self.assertEqual(["TestCategory=LongFuzz"],
                         [command[command.index("-TestFilter") + 1] for command in commands if "-TestFilter" in command])
        for call in calls:
            self.assertIn(str(common) + ":/git-common:ro", call["args"])
            self.assertEqual(1, len(call["pointers"]))
            pointer, contents = next(iter(call["pointers"].items()))
            self.assertEqual("gitdir: /git-common/worktrees/linked\n", contents)
            self.assertFalse(Path(pointer).exists(), "temporary pointer must be removed")

    def test_fuzz_runs_do_not_reuse_prior_findings(self):
        self.initialize_git()
        stale = self.write("artifacts/long-fuzz/hits.jsonl", '{"Severity":"error"}\n')
        first = self.ci("fuzz-0", env=dict(self.env, MOCK_FUZZ_HIT="1"))
        self.assertNotEqual(0, first.returncode)
        second = self.ci("fuzz-0")
        self.assertEqual(0, second.returncode, second.stdout + second.stderr)
        self.assertIn("0 error finding(s)", second.stdout)
        self.assertTrue(stale.exists(), "previous evidence remains available")
        mounts = [a for call in self.calls() for a in call["args"] if a.endswith(":/workspace/LongFuzzOutput")]
        self.assertEqual(2, len(set(mounts)))

    def test_fuzz_progress_is_visible_before_the_producer_exits(self):
        self.initialize_git()
        release = self.root / "release"
        process = subprocess.Popen(["bash", str(self.repo / "ci.sh"), "fuzz-0"],
                                   env=dict(self.env, MOCK_FUZZ_RELEASE=str(release)),
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        output = b""
        try:
            with selectors.DefaultSelector() as selector:
                selector.register(process.stdout, selectors.EVENT_READ)
                deadline = time.monotonic() + 10
                while b"::notice::current fuzz progress" not in output and time.monotonic() < deadline:
                    for key, _ in selector.select(0.1):
                        output += os.read(key.fd, 4096)
            self.assertIn(b"::notice::current fuzz progress", output)
            self.assertIsNone(process.poll(), "progress must precede command completion")
        finally:
            release.touch()
            remainder, _ = process.communicate(timeout=25)
            output += remainder
        self.assertEqual(0, process.returncode, output.decode())

    def loop_environment(self):
        workspace = tempfile.TemporaryDirectory(prefix="loop-", dir=os.environ["SHARPPROOF_TOOLING_TEST_WORKSPACE"])
        self.addCleanup(workspace.cleanup)
        target = Path(workspace.name) / "target"
        target.mkdir()
        source = self.root / "source"
        artifacts = self.root / "artifacts"
        source.mkdir()
        artifacts.mkdir()
        env = dict(self.env, SHARPPROOF_LOOP_SOURCE_ROOT=str(source), SHARPPROOF_REPO_ROOT=str(target),
                   SHARPPROOF_LOOP_ARTIFACTS_ROOT=str(artifacts), SHARPPROOF_ORIGIN_URL="https://example.invalid/repo.git")
        return target, env

    def test_loop_lock_is_attached_to_the_shared_workspace(self):
        target, env = self.loop_environment()
        descriptor = os.open(target, os.O_RDONLY)
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = subprocess.run(["bash", str(REPOSITORY / "eng/container/loop-command.sh"), "layout"],
                                    env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual(125, result.returncode, result.stderr)
            self.assertIn("Another SharpProof loop command owns", result.stderr)
        finally:
            os.close(descriptor)

    def test_loop_signal_exits_and_releases_the_workspace_lock(self):
        target, env = self.loop_environment()
        entered, release = self.root / "entered", self.root / "release"
        env.update(MOCK_LOOP_ENTERED=str(entered), MOCK_LOOP_RELEASE=str(release))
        self.command("git", r'''
            import os, pathlib, sys, time
            if "--get-all" in sys.argv:
                pathlib.Path(os.environ["MOCK_LOOP_ENTERED"]).touch()
                deadline = time.monotonic() + 20
                while not pathlib.Path(os.environ["MOCK_LOOP_RELEASE"]).exists():
                    if time.monotonic() > deadline:
                        sys.exit(99)
                    time.sleep(0.02)
                sys.exit(1)
            if "--is-inside-work-tree" in sys.argv:
                sys.exit(1)
        ''')
        process = subprocess.Popen(["bash", str(REPOSITORY / "eng/container/loop-command.sh"), "layout"],
                                   env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        descriptor = os.open(target, os.O_RDONLY)
        try:
            deadline = time.monotonic() + 10
            while not entered.exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertTrue(entered.exists(), "loop must reach the locked section")
            with self.assertRaises(BlockingIOError):
                fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
            process.send_signal(signal.SIGTERM)
        finally:
            release.touch()
            stdout, stderr = process.communicate(timeout=25)
            os.close(descriptor)
        self.assertEqual(143, process.returncode, (stdout + stderr).decode())
        descriptor = os.open(target, os.O_RDONLY)
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
        finally:
            os.close(descriptor)

    def test_loop_rewrites_only_changed_sources_and_keeps_build_outputs(self):
        target, env = self.loop_environment()
        source, artifacts = self.root / "source", self.root / "artifacts"
        def source_git(*args):
            subprocess.run([GIT, "-C", str(source), *args], env=env, check=True, capture_output=True, timeout=15)
        source_git("init", "-q")
        source_git("config", "user.email", "tooling-test@example.invalid")
        source_git("config", "user.name", "Tooling regression")
        for name in ("edited.cs", "unchanged.cs", "removed.cs"):
            (source / name).write_text("committed\n")
        (source / ".gitignore").write_text("artifacts/\n")
        source_git("add", ".")
        source_git("commit", "-qm", "fixture")
        # The background process stands in for a compiler server left running.
        self.command("sp", r'''
            import os, pathlib, subprocess, sys
            output = pathlib.Path("artifacts/bin/output.dll")
            output.parent.mkdir(parents=True, exist_ok=True)
            with output.open("a") as built:
                built.write("built\n")
            pathlib.Path("artifacts", sys.argv[1] + ".log").write_text("evidence\n")
            server = subprocess.Popen(["sleep", "60"], close_fds=False, stdin=subprocess.DEVNULL,
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            with open(os.environ["MOCK_LOOP_SERVERS"], "a") as servers:
                servers.write(f"{server.pid}\n")
            sys.exit(int(os.environ.get("MOCK_LOOP_EXIT", "0")))
        ''')
        servers = self.root / "servers"
        env["MOCK_LOOP_SERVERS"] = str(servers)
        def stop_servers():
            for pid in servers.read_text().split() if servers.exists() else []:
                try:
                    os.kill(int(pid), signal.SIGKILL)
                except ProcessLookupError:
                    pass
        self.addCleanup(stop_servers)
        def loop(command, status=0):
            result = subprocess.run(["bash", str(REPOSITORY / "eng/container/loop-command.sh"), command],
                                    env=dict(env, MOCK_LOOP_EXIT=str(status)), cwd=self.root,
                                    capture_output=True, text=True, timeout=30)
            self.assertEqual(status, result.returncode, result.stdout + result.stderr)
        def written(name):
            return (target / name).stat().st_mtime_ns

        (source / "edited.cs").write_text("first edit\n")
        loop("first")
        self.assertEqual("first edit\n", (target / "edited.cs").read_text())
        self.assertFalse((target / "artifacts").is_symlink())
        self.assertEqual("evidence\n", (artifacts / "first.log").read_text())
        self.assertFalse((artifacts / "bin").exists(), "build output stays in the private workspace")

        stamps = {name: written(name) for name in ("edited.cs", "unchanged.cs")}
        loop("second")
        self.assertEqual(stamps, {name: written(name) for name in stamps})
        self.assertEqual("built\nbuilt\n", (target / "artifacts/bin/output.dll").read_text())
        self.assertFalse((target / "artifacts/first.log").exists(), "old evidence is not exported again")

        (source / "edited.cs").write_text("second edit\n")
        (source / "added.cs").write_text("untracked\n")
        (source / "removed.cs").unlink()
        (target / "stray.cs").write_text("written by a task\n")
        loop("third", status=3)
        self.assertEqual("evidence\n", (artifacts / "third.log").read_text(), "a failed command keeps its evidence")
        self.assertEqual("second edit\n", (target / "edited.cs").read_text())
        self.assertGreater(written("edited.cs"), stamps["edited.cs"])
        self.assertEqual(stamps["unchanged.cs"], written("unchanged.cs"))
        self.assertEqual("untracked\n", (target / "added.cs").read_text())
        self.assertFalse((target / "removed.cs").exists())
        self.assertFalse((target / "stray.cs").exists())
        changed = subprocess.run([GIT, "-C", str(target), "diff", "--name-status", "HEAD"], env=env,
                                 check=True, capture_output=True, text=True, timeout=15).stdout
        self.assertEqual("A\tadded.cs\nM\tedited.cs\nD\tremoved.cs\n", changed)

        source_git("checkout", "--", "edited.cs", "removed.cs")
        (source / "added.cs").unlink()
        loop("fourth")
        self.assertEqual("committed\n", (target / "edited.cs").read_text())
        self.assertEqual("committed\n", (target / "removed.cs").read_text())
        self.assertFalse((target / "added.cs").exists())

    def test_loop_host_manifest_syncs_edits_renames_deletions_and_rejects_traversal(self):
        target, env = self.loop_environment()
        source, artifacts = self.root / "source", self.root / "artifacts"
        def source_git(*args):
            subprocess.run([GIT, "-C", str(source), *args], env=env, check=True, capture_output=True, timeout=15)
        source_git("init", "-q")
        source_git("config", "user.email", "tooling-test@example.invalid")
        source_git("config", "user.name", "Tooling regression")
        for name in ("keep.cs", "rename_old.cs", "delete_me.cs"):
            (source / name).write_text("original\n")
        (source / ".gitignore").write_text("artifacts/\n")
        source_git("add", ".")
        source_git("commit", "-qm", "fixture")
        self.command("sp", "import pathlib, sys; pathlib.Path('artifacts', sys.argv[1] + '.log').write_text('ok\\n')")

        manifest = self.root / "manifest.bin"
        def run_with_manifest(paths, command="cmd", expect=0):
            manifest.write_bytes(b"".join(p.encode("utf-8") + b"\x00" for p in paths))
            run_env = dict(env, SHARPPROOF_LOOP_SOURCE_MANIFEST=str(manifest))
            result = subprocess.run(["bash", str(REPOSITORY / "eng/container/loop-command.sh"), command],
                                    env=run_env, cwd=self.root, capture_output=True, text=True, timeout=30)
            self.assertEqual(expect, result.returncode, result.stdout + result.stderr)
            return result

        # Initial empty manifest syncs HEAD cleanly.
        run_with_manifest([], "initial")
        keep_mtime = (target / "keep.cs").stat().st_mtime_ns
        self.assertEqual("original\n", (target / "rename_old.cs").read_text())

        # Rename (old removed + new added), edit, delete, and untracked addition via manifest.
        (source / "rename_old.cs").unlink()
        (source / "rename_new.cs").write_text("renamed\n")
        (source / "delete_me.cs").unlink()
        (source / "added.cs").write_text("new\n")
        run_with_manifest(["rename_old.cs", "rename_new.cs", "delete_me.cs", "added.cs"], "sync")
        self.assertEqual(keep_mtime, (target / "keep.cs").stat().st_mtime_ns)
        self.assertFalse((target / "rename_old.cs").exists())
        self.assertEqual("renamed\n", (target / "rename_new.cs").read_text())
        self.assertFalse((target / "delete_me.cs").exists())
        self.assertEqual("new\n", (target / "added.cs").read_text())
        self.assertEqual("ok\n", (artifacts / "sync.log").read_text())

        # Unsafe paths in a host manifest must fail closed before touching target.
        for bad_path in ("../escape.cs", "/etc/passwd", "a/../b.cs"):
            with self.subTest(bad_path=bad_path):
                bad = run_with_manifest([bad_path], "bad", expect=125)
                self.assertIn("unsafe path", bad.stderr)

    def test_hybrid_lock_isolation_and_evidence_export(self):
        workspace = tempfile.TemporaryDirectory(prefix="hybrid-", dir=os.environ["SHARPPROOF_TOOLING_TEST_WORKSPACE"])
        self.addCleanup(workspace.cleanup)
        repo = Path(workspace.name) / "repo"
        artifacts_dir = repo / "artifacts"
        export_dir = self.root / "hybrid-export"
        artifacts_dir.mkdir(parents=True)
        export_dir.mkdir(parents=True)
        env = dict(self.env, SHARPPROOF_REPO_ROOT=str(repo), SHARPPROOF_HYBRID_ARTIFACTS_ROOT=str(export_dir))

        # Active flock blocks overlapping hybrid commands.
        descriptor = os.open(artifacts_dir, os.O_RDONLY)
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
            blocked = subprocess.run(["bash", str(REPOSITORY / "eng/container/hybrid-command.sh"), "build"],
                                     env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual(125, blocked.returncode, blocked.stderr)
            self.assertIn("Another SharpProof hybrid command owns", blocked.stderr)
        finally:
            os.close(descriptor)

        # Build outputs stay in private artifacts; non-build evidence exports on success and failure.
        servers = self.root / "hybrid-servers"
        env["MOCK_HYBRID_SERVERS"] = str(servers)
        def stop_servers():
            for pid in servers.read_text().split() if servers.exists() else []:
                try:
                    os.kill(int(pid), signal.SIGKILL)
                except ProcessLookupError:
                    pass
        self.addCleanup(stop_servers)
        self.command("sp", r'''
            import os, pathlib, subprocess, sys
            out = pathlib.Path("artifacts/bin/app.dll")
            out.parent.mkdir(parents=True, exist_ok=True)
            with out.open("a") as f:
                f.write("built\n")
            pathlib.Path("artifacts", sys.argv[1] + ".log").write_text("evidence\n")
            srv = subprocess.Popen(["sleep", "60"], close_fds=False, stdin=subprocess.DEVNULL,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            with open(os.environ["MOCK_HYBRID_SERVERS"], "a") as f:
                f.write(f"{srv.pid}\n")
            sys.exit(int(os.environ.get("MOCK_HYBRID_EXIT", "0")))
        ''')

        def run_hybrid(command, status=0):
            res = subprocess.run(["bash", str(REPOSITORY / "eng/container/hybrid-command.sh"), command],
                                 env=dict(env, MOCK_HYBRID_EXIT=str(status)), cwd=self.root,
                                 capture_output=True, text=True, timeout=30)
            self.assertEqual(status, res.returncode, res.stdout + res.stderr)

        run_hybrid("first")
        self.assertEqual("evidence\n", (export_dir / "first.log").read_text())
        self.assertFalse((export_dir / "bin").exists(), "bin/ stays in the private native volume")
        self.assertEqual("built\n", (artifacts_dir / "bin/app.dll").read_text())

        # Second command (failing) still runs without lock contention from background server and exports its log.
        run_hybrid("second", status=2)
        self.assertEqual("built\nbuilt\n", (artifacts_dir / "bin/app.dll").read_text())
        self.assertFalse((artifacts_dir / "first.log").exists(), "stale evidence is cleared before next run")
        self.assertEqual("evidence\n", (export_dir / "second.log").read_text())

    def test_incremental_restore_stamp_and_msbuild_parallelism_helpers(self):
        self.copy("eng/scripts/SharpProof.Concurrency.psm1")
        self.copy("eng/scripts/SharpProof.ContainerExecution.psm1")
        self.write("SharpProof.slnx", '<Solution><Project Path="src/App/App.csproj" /></Solution>')
        self.write("src/App/App.csproj", '<Project Sdk="Microsoft.NET.Sdk" />')
        self.write("src/App/packages.lock.json", '{"version": 1}')
        assets = self.write("artifacts/obj/App/project.assets.json", '{}')
        self.write("eng/scripts/check_perf_helpers.ps1", '''
            $ErrorActionPreference = 'Stop'
            Import-Module "$PSScriptRoot/SharpProof.ContainerExecution.psm1" -Force
            $root = (Resolve-Path "$PSScriptRoot/../..").Path
            $assets = Join-Path $root 'artifacts/obj/App/project.assets.json'

            $env:SHARPPROOF_MSBUILD_MAX_CPU_COUNT = '2'
            $buildArgs = Add-SharpProofMsbuildParallelismArgument -Arguments @('build', 'src/App/App.csproj')
            $explicitArgs = Add-SharpProofMsbuildParallelismArgument -Arguments @('build', 'src/App/App.csproj', '-m:1')
            $vstestArgs = Add-SharpProofMsbuildParallelismArgument -Arguments @('vstest', 'app.dll')

            $env:SHARPPROOF_INCREMENTAL_RESTORE = ''
            $fp1 = Get-SharpProofRestoreInputFingerprint -RepositoryRoot $root
            $disabledCheck = Test-SharpProofIncrementalStampUpToDate -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp1 -RequiredOutputs @($assets)

            $env:SHARPPROOF_INCREMENTAL_RESTORE = '1'
            $beforeSave = Test-SharpProofIncrementalStampUpToDate -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp1 -RequiredOutputs @($assets)
            Save-SharpProofIncrementalStamp -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp1
            $afterSave = Test-SharpProofIncrementalStampUpToDate -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp1 -RequiredOutputs @($assets)

            [IO.File]::WriteAllText((Join-Path $root 'src/App/packages.lock.json'), '{"version": 2}')
            $fp2 = Get-SharpProofRestoreInputFingerprint -RepositoryRoot $root
            $afterLockEdit = Test-SharpProofIncrementalStampUpToDate -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp2 -RequiredOutputs @($assets)
            Save-SharpProofIncrementalStamp -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp2
            Remove-Item -LiteralPath $assets -Force
            $afterMissingAsset = Test-SharpProofIncrementalStampUpToDate -RepositoryRoot $root -StampKey 'k' -Fingerprint $fp2 -RequiredOutputs @($assets)

            [pscustomobject]@{
                buildHasM = ($buildArgs -contains '-m:2')
                explicitPreserved = (($explicitArgs -contains '-m:1') -and -not ($explicitArgs -contains '-m:2'))
                vstestUnchanged = (-not ($vstestArgs -contains '-m:2'))
                disabledCheck = $disabledCheck
                beforeSave = $beforeSave
                afterSave = $afterSave
                fpChanged = ($fp1 -cne $fp2)
                afterLockEdit = $afterLockEdit
                afterMissingAsset = $afterMissingAsset
            } | ConvertTo-Json -Compress
        ''')
        result = self.pwsh("check_perf_helpers.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        data = json.loads(result.stdout)
        self.assertTrue(data["buildHasM"])
        self.assertTrue(data["explicitPreserved"])
        self.assertTrue(data["vstestUnchanged"])
        self.assertFalse(data["disabledCheck"])
        self.assertFalse(data["beforeSave"])
        self.assertTrue(data["afterSave"])
        self.assertTrue(data["fpChanged"])
        self.assertFalse(data["afterLockEdit"])
        self.assertFalse(data["afterMissingAsset"])
        self.assertFalse(assets.exists())

    def test_dev_compose_overlays_declare_opt_in_hybrid_ram_and_shared_cache(self):
        hybrid = (REPOSITORY / "eng/dev/compose.hybrid.yaml").read_text(encoding="utf-8")
        ram = (REPOSITORY / "eng/dev/compose.ram.yaml").read_text(encoding="utf-8")
        shared = (REPOSITORY / "eng/dev/compose.shared-cache.yaml").read_text(encoding="utf-8")
        self.assertIn("sharpproof-hybrid-artifacts:/workspace/SharpProof/artifacts", hybrid)
        self.assertIn("SHARPPROOF_HYBRID_ARTIFACTS_ROOT: /workspace/HybridArtifacts", hybrid)
        self.assertIn("type: tmpfs", ram)
        self.assertIn("SHARPPROOF_RAM_ARTIFACTS_SIZE", ram)
        self.assertIn("SHARPPROOF_RAM_WORKSPACE_SIZE", ram)
        self.assertIn("sharpproof-shared-nuget", shared)
        self.assertIn("NUGET_SCRATCH: /home/sharpproof/.nuget/packages/.scratch", shared)
        self.assertIn("DOTNET_CLI_HOME: /tmp/dotnet-home", shared)

    def test_every_compose_service_shares_the_nuget_locks_with_the_packages(self):
        # CI runs checks side by side in containers that share the package volume.
        common = (REPOSITORY / "compose.yaml").read_text(encoding="utf-8")
        environment = common.split("environment: &sharpproof-environment", 1)[1].split("  volumes:", 1)[0]
        self.assertIn("NUGET_PACKAGES: /home/sharpproof/.nuget/packages\n", environment)
        self.assertIn("NUGET_SCRATCH: /home/sharpproof/.nuget/packages/.scratch\n", environment)

    def powershell_fixture(self):
        self.write("eng/scripts/SharpProof.ContainerExecution.psm1", '''
            function Assert-SharpProofContainer { param($Message) }
            function Assert-SharpProofTestSwitches { param([switch]$Fast, [switch]$NoBuild) }
            function Resolve-SharpProofSolutionTestTimeoutSeconds { param($RepositoryRoot, $TimeoutSeconds, $WasSpecified) return 60 }
            function Get-SharpProofSemanticTestParallelism { param($RepositoryRoot) return 1 }
            function Get-SharpProofDotnetWrapperPath { return '/unused' }
        ''')

    def pwsh(self, script, *arguments):
        return subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "eng/scripts" / script), *arguments],
                              env=self.env, capture_output=True, text=True, timeout=30)

    def test_embedded_symbol_export_preserves_current_files_and_repairs_stale_bytes(self):
        self.copy("eng/scripts/Export-SharpProofEmbeddedSymbols.ps1")
        self.write("eng/scripts/SharpProof.EmbeddedSymbols.psm1", '''
            function Get-SharpProofEmbeddedPdb {
                param($AssemblyPath)
                Write-Output -NoEnumerate -InputObject ([byte[]](0..255))
            }
        ''')
        self.write("SharpProof.slnx", '<Solution><Project Path="src/Sample.csproj" /></Solution>')
        output = self.repo / "artifacts/bin/Sample/Release"
        output.mkdir(parents=True)
        expected = bytes(range(256))
        for name in ("Missing", "Stale", "Current"):
            (output / f"SharpProof.{name}.dll").touch()
        (output / "SharpProof.Stale.pdb").write_bytes(expected[:-1] + b"\x00")
        current = output / "SharpProof.Current.pdb"
        current.write_bytes(expected)
        os.utime(current, (1, 1))

        result = self.pwsh("Export-SharpProofEmbeddedSymbols.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        for assembly in output.glob("*.dll"):
            self.assertEqual(expected, assembly.with_suffix(".pdb").read_bytes())
        self.assertEqual(1, current.stat().st_mtime)

    def test_ci_distributes_gates_and_fuzz_once_without_changing_semantic_tasks(self):
        self.copy("SharpProof.Semantic.Tests.slnf")
        self.copy("eng/scripts/SharpProof.SemanticBuildPlan.ps1")
        self.copy("eng/scripts/Invoke-SharpProofSemanticTests.ps1")
        self.write("eng/scripts/Export-SharpProofEmbeddedSymbols.ps1", "param($RepositoryRoot, $Configuration)\n")
        self.write("eng/scripts/SharpProof.ContainerExecution.psm1", '''
            function Assert-SharpProofContainer { param($Message) }
            function Assert-SharpProofTestSwitches { param([switch]$Fast, [switch]$NoBuild) }
            function Resolve-SharpProofSolutionTestTimeoutSeconds { param($RepositoryRoot, $TimeoutSeconds, $WasSpecified) return 60 }
            function Get-SharpProofSemanticTestParallelism { param($RepositoryRoot) return 4 }
            function New-SharpProofCoverageContext {
                param($RepositoryRoot, $CoverageSettings, $CoverageResultsDirectory, [switch]$CreateResultsDirectory)
                return @{ Enabled = $true; Settings = $CoverageSettings; Results = $CoverageResultsDirectory; IsolatedOutputRoot = '' }
            }
            function Remove-SharpProofOwnedDirectory { param($Directory) }
            function Invoke-SharpProofParallelDotnetTests {
                param($Tests, $RepositoryRoot, $Parallelism, $TimeoutSeconds, $Prepare, $Label, [switch]$Quiet)
                ConvertTo-Json -InputObject $Tests -Depth 4 -Compress | Set-Content "$RepositoryRoot/tasks.json"
                return @{ Completed = @() }
            }
        ''')

        def tasks(group):
            result = self.pwsh("Invoke-SharpProofSemanticTests.ps1", "-NoBuild", "-Quiet", "-TaskGroup", group,
                               "-TestFilter", "TestCategory!=Performance&TestCategory!=Coverage",
                               "-CoverageSettings", "managed.runsettings", "-CoverageResultsDirectory", str(self.root / group),
                               "-AttributesCollectedSeparately")
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            return json.loads((self.repo / "tasks.json").read_text())

        projects = tasks("Projects")
        gates = tasks("GatesShards")
        fuzz = [t for t in projects if t["Name"] == "semantic-sharpproof.fuzz.tests"]
        self.assertEqual(1, len(fuzz))
        self.assertEqual([t for t in projects if t not in fuzz], tasks("ProjectsWithoutFuzz"))
        combined = tasks("GatesShardsWithFuzz")
        self.assertCountEqual(gates + fuzz, combined)
        self.assertEqual(1, sum(t["Name"] == fuzz[0]["Name"] for t in combined))
        repository = tasks("GatesRepositoryCI")
        shards = tasks("GatesShardsCI")
        self.assertCountEqual(tasks("GatesCorpusA") + combined, repository + shards)
        self.assertCountEqual(["gates-corpus", "gates-remainder-3"], [t["Name"] for t in repository])
        self.assertEqual(4, sum(t["Slots"] for t in shards))

    def test_verifier_defaults_get_an_early_start_in_package_partitions(self):
        self.copy("eng/scripts/SharpProof.PackagePartitions.ps1")
        self.copy("eng/scripts/package-test-seconds.json")
        self.write("eng/scripts/estimate.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.PackagePartitions.ps1"
            $seconds = Get-Content "$PSScriptRoot/package-test-seconds.json" -Raw | ConvertFrom-Json -AsHashtable
            $class = 'SharpProof.Package.Test.VerifierPackageDefaultsTests'
            $cases = @(foreach ($method in @(
                'OnePackageReferenceRunsStrictVerificationWithoutSharpProofProperties',
                'OnePackageReferenceFailsTheBuildForARefutedClaimByDefault',
                'ExplicitProfileOverridesCompletePackageDefaults')) {
                foreach ($index in 1..8) {
                    [pscustomobject]@{method = "$class.$method"; filter = "$method$index"}
                }
            })
            foreach ($partition in 0..2) {
                $filters = @(Get-SharpProofPackagePartitionFilters $cases $partition 3 $seconds)
                $weight = 0
                foreach ($case in $cases) {
                    if ($case.filter -in $filters) {
                        $weight += Get-SharpProofPackageCaseMilliseconds $seconds $case.method
                    }
                }
                [pscustomobject]@{ filters = $filters; milliseconds = $weight } | ConvertTo-Json -Compress
            }
        ''')
        result = self.pwsh("estimate.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        parts = [json.loads(line) for line in result.stdout.splitlines()]
        filters = [name for part in parts for name in part["filters"]]
        self.assertEqual(24, len(filters))
        self.assertEqual(24, len(set(filters)))
        # Eight serial consumer builds should precede a 30-second worker shard.
        self.assertEqual(3, len(parts))
        for part in parts:
            self.assertGreater(part["milliseconds"], 30_000)

    def test_package_partitions_start_large_worker_pools_while_smaller_shards_can_overlap(self):
        self.copy("eng/scripts/SharpProof.PackagePartitions.ps1")
        self.write("eng/scripts/order.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.PackagePartitions.ps1"
            $shards = @(
                @{ Name = 'serial'; Slots = 1; EstimatedMilliseconds = 80000 }
                @{ Name = 'half'; Slots = 2; EstimatedMilliseconds = 25000 }
                @{ Name = 'wide'; Slots = 3; EstimatedMilliseconds = 13000 }
                @{ Name = 'full'; Slots = 4; EstimatedMilliseconds = 90000 }
            )
            foreach ($partitioned in $true, $false) {
                $ordered = @(Get-SharpProofOrderedPackageShards $shards 4 -Partitioned:$partitioned)
                ($ordered | ForEach-Object { $_.Name }) -join ','
            }
        ''')
        result = self.pwsh("order.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(["full,wide,serial,half", "full,serial,half,wide"], result.stdout.splitlines())

    def test_package_shards_split_one_partition_listing_and_require_unique_ownership(self):
        self.copy("eng/scripts/SharpProof.PackagePartitions.ps1")
        self.write("eng/scripts/listings.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.PackagePartitions.ps1"
            $category = 'TestCategory!=Performance&TestCategory!=Coverage&TestCategory!=Corpus'
            $shards = @(
                @{ Name = 'core'; Filter = "($category)&(FullyQualifiedName~SharpProof.A|FullyQualifiedName~SharpProof.B)" }
                @{ Name = 'worker'; Filter = "($category)&(FullyQualifiedName~SharpProof.Worker.M)" }
                @{ Name = 'empty'; Filter = "($category)&(FullyQualifiedName~SharpProof.Other)" }
            )
            $names = @('SharpProof.B.T(0)', 'SharpProof.Worker.M(2)', 'SharpProof.a.T', 'SharpProof.B.T(0)')
            Get-SharpProofPackageShardListings -Names $names -Shards $shards -CategoryFilter $category |
                ConvertTo-Json -Compress
            foreach ($name in 'SharpProof.Unknown.T', 'SharpProof.A.T(SharpProof.Worker.M)') {
                try {
                    Get-SharpProofPackageShardListings -Names $name -Shards $shards -CategoryFilter $category
                }
                catch {
                    if ($_.Exception.Message -notlike "*$name*") { throw }
                    continue
                }
                throw "Expected a missing or ambiguous assignment for $name"
            }
        ''')
        result = self.pwsh("listings.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({
            "core": ["SharpProof.B.T(0)", "SharpProof.a.T", "SharpProof.B.T(0)"],
            "worker": ["SharpProof.Worker.M(2)"],
            "empty": [],
        }, json.loads(result.stdout))

    def test_package_discovery_splits_safe_parameterized_methods_and_prefers_case_weights(self):
        self.copy("eng/scripts/SharpProof.PackagePartitions.ps1")
        self.write("discovery.xml", '''
            <test-run>
              <test-case classname="SharpProof.Package.Test.SampleTests" methodname="MultiSafe" fullname="SharpProof.Package.Test.SampleTests.MultiSafe(0)" />
              <test-case classname="SharpProof.Package.Test.SampleTests" methodname="MultiSafe" fullname="SharpProof.Package.Test.SampleTests.MultiSafe(1)" />
              <test-case classname="SharpProof.Package.Test.SampleTests" methodname="MultiQuoted" fullname="SharpProof.Package.Test.SampleTests.MultiQuoted(&quot;a&quot;)" />
              <test-case classname="SharpProof.Package.Test.SampleTests" methodname="MultiQuoted" fullname="SharpProof.Package.Test.SampleTests.MultiQuoted(&quot;b&quot;)" />
              <test-case classname="SharpProof.Package.Test.SampleTests" methodname="RenamedMethod" fullname="SharpProof.Package.Test.SampleTests.CustomCaseName" />
            </test-run>
        ''')
        self.write("eng/scripts/check_discovery.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.PackagePartitions.ps1"
            $cases = @(Read-SharpProofPackageDiscovery -Dump "$PSScriptRoot/../../discovery.xml")
            $weights = @{
                'SharpProof.Package.Test.SampleTests.RenamedMethod' = 5
                'SharpProof.Package.Test.SampleTests.CustomCaseName' = 25
            }
            $method = 'SharpProof.Package.Test.SampleTests.RenamedMethod'
            [pscustomobject]@{
                filters = @($cases | ForEach-Object { $_.filter })
                lookup = Get-SharpProofPackageCaseMilliseconds $weights $method 'SharpProof.Package.Test.SampleTests.CustomCaseName'
                fallback = Get-SharpProofPackageCaseMilliseconds $weights $method
                unlisted = Get-SharpProofPackageCaseMilliseconds $weights 'Unlisted'
                unweighted = Get-SharpProofPackageCaseMilliseconds @{} 'Unlisted'
            } | ConvertTo-Json -Compress
        ''')
        result = self.pwsh("check_discovery.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        data = json.loads(result.stdout)
        self.assertIn(r"FullyQualifiedName=SharpProof.Package.Test.SampleTests.MultiSafe\(0\)", data["filters"])
        self.assertIn(r"FullyQualifiedName=SharpProof.Package.Test.SampleTests.MultiSafe\(1\)", data["filters"])
        self.assertEqual(2, data["filters"].count("FullyQualifiedName~SharpProof.Package.Test.SampleTests.MultiQuoted"))
        self.assertEqual(25_000, data["lookup"])
        self.assertEqual(5_000, data["fallback"])
        self.assertEqual(100, data["unlisted"])
        self.assertEqual(1_000, data["unweighted"])

    def test_links_script_retries_only_transient_http_errors_even_with_unsupported_links(self):
        self.copy("eng/scripts/Test-SharpProofLinks.sh")
        self.write("lychee.toml", "")
        calls_file = self.root / "lychee-calls.jsonl"
        self.env["MOCK_LYCHEE_CALLS"] = str(calls_file)
        self.command("sleep", "import sys; sys.exit(0)")
        self.command("lychee", r'''
            import json, os, pathlib, sys
            args = sys.argv[1:]
            calls_path = pathlib.Path(os.environ["MOCK_LYCHEE_CALLS"])
            prior = len(calls_path.read_text().splitlines()) if calls_path.exists() else 0
            with calls_path.open("a") as f:
                f.write(json.dumps(args) + "\n")
            if "--dump" in args:
                print("https://raw.githubusercontent.com/example/project/0123456789012345678901234567890123456789/missing.cs")
                print("https://api.github.com/repos/example/project/contents/missing?ref=0123456789012345678901234567890123456789")
                sys.exit(0)
            if "--offline" in args:
                sys.exit(2 if args[-1].endswith("broken.md") else 0)
            out = pathlib.Path(args[args.index("--output") + 1])
            if prior == 0:
                detail = os.environ["MOCK_LYCHEE_DETAIL"]
                out.write_text(
                    "# Summary\n| Total | 10 |\n| Errors | 2 |\n| Unsupported | 1 |\n| Timeouts | 0 |\n| Unknown | 0 |\n"
                    "## Errors\n* [503] <https://raw.githubusercontent.com/example/a.cs> | 503\n"
                    f"{detail}\n",
                    encoding="utf-8",
                )
                sys.exit(2)
            # Second call must retry only the failed transient URL file, not '.'
            retried = pathlib.Path(args[-1]).read_text(encoding="utf-8").strip().splitlines()
            assert sorted(retried) == ["https://llvm.org/", "https://raw.githubusercontent.com/example/a.cs"], retried
            out.write_text("# Summary\n| Total | 2 |\n| Errors | 0 |\n", encoding="utf-8")
            sys.exit(0)
        ''')
        report = self.repo / "artifacts/lint/links.md"
        report.parent.mkdir(parents=True, exist_ok=True)
        command = ["sh", str(self.repo / "eng/scripts/Test-SharpProofLinks.sh"), str(report)]
        self.env["MOCK_LYCHEE_DETAIL"] = (
            "* [ERROR] <https://llvm.org/> (at 358:5) | Connection failed. Check network connectivity and firewall settings"
        )
        result = subprocess.run(command, cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=15)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [json.loads(line) for line in calls_file.read_text().splitlines()]
        self.assertEqual(".", calls[0][-1])
        self.assertNotEqual(".", calls[1][-1])

        for detail in ("* [ERROR] <https://llvm.org/> (at 358:5) | Cannot find fragment",
                       "* [404] <https://llvm.org/> (at 358:5) | Not Found"):
            calls_file.unlink()
            self.env["MOCK_LYCHEE_DETAIL"] = detail
            result = subprocess.run(command, cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=15)
            self.assertEqual(2, result.returncode, result.stdout + result.stderr)
            self.assertEqual(1, len(calls_file.read_text().splitlines()))

    def test_pinned_link_recovery_requires_the_exact_immutable_file(self):
        self.copy("eng/lint/check-pinned-links.mjs")
        commit = "0123456789" * 4
        prefix = f"https://raw.githubusercontent.com/example/project/{commit}/"
        urls = [prefix + name for name in ("ok.cs", "missing.cs", "directory", "wrong.cs", "unavailable.cs")]
        urls.extend([prefix + "../other.cs", prefix.replace(commit, "main") + "ok.cs"])
        self.write("input.txt", "\n".join(urls) + "\n")
        self.write("mock.mjs", r'''
            import assert from "node:assert/strict";
            globalThis.fetch = async (url, options) => {
              const api = new URL(url);
              const name = api.pathname.split("/").at(-1);
              const revision = "0123456789".repeat(4);
              assert.equal(url, "https://api.github.com/repos/example/project/contents/" + name + "?ref=" + revision);
              assert.equal(options.redirect, "error");
              if (name === "unavailable.cs") throw new Error("unavailable");
              if (name === "missing.cs") return { ok: false };
              const path = name === "wrong.cs" ? "other.cs" : name;
              const download_url = "https://raw.githubusercontent.com/example/project/" + revision + "/" + name;
              return { ok: true, json: async () => ({ type: name === "directory" ? "dir" : "file", path, download_url }) };
            };
        ''')
        result = subprocess.run(["node", "--import", "./mock.mjs", "eng/lint/check-pinned-links.mjs", "input.txt"],
                                cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=15)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(urls[1:], result.stdout.splitlines())
        self.assertIn(urls[0], result.stderr)

    def test_package_coverage_forwards_the_filter_and_writes_sorted_line_hits(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write("eng/scripts/Invoke-SharpProofPackageTests.ps1", '''
            param($Configuration, [switch]$Fast, [switch]$NoBuild, $TimeoutSeconds, $TestFilter,
                $PackagePartition, $PackagePartitionCount, $CoverageSettings, $CoverageResultsDirectory)
            $PSBoundParameters | ConvertTo-Json | Set-Content -LiteralPath $env:MOCK_PACKAGE_ARGUMENTS
            [void][IO.Directory]::CreateDirectory($CoverageResultsDirectory)
            $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
            $report = '<coverage><sources><source>' + $root + '</source></sources><packages><package><classes>' +
                '<class filename="src/Demo/Z.cs"><lines><line number="2" hits="0"/>' +
                '<line number="10" hits="1"/><line number="10" hits="0"/></lines></class>' +
                (' ' * 65536) +
                '<class filename="src/Demo/alpha.cs"><lines><line number="3" hits="2"/></lines></class>' +
                '</classes></package></packages></coverage>'
            # The TRX attachment duplicates the collector output. A second host
            # has the same name and size but a different line near the end.
            foreach ($folder in 'collector', 'trx', 'other') {
                $directory = Join-Path $CoverageResultsDirectory $folder
                [void][IO.Directory]::CreateDirectory($directory)
                $xml = if ($folder -eq 'other') { $report.Replace('number="3"', 'number="4"') } else { $report }
                Set-Content (Join-Path $directory 'mock.cobertura.xml') $xml
            }
            $global:LASTEXITCODE = 0
        ''')
        arguments = self.root / "package.json"
        self.env["MOCK_PACKAGE_ARGUMENTS"] = str(arguments)
        result = self.pwsh("Invoke-SharpProofCoverage.ps1", "-Part", "Package", "-TestFilter", "FullyQualifiedName~ChosenFixture")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual("FullyQualifiedName~ChosenFixture", json.loads(arguments.read_text())["TestFilter"])
        rows = self.repo / "artifacts/coverage/package-0/lines.tsv"
        self.assertEqual(b"src/Demo/alpha.cs:3\t1\nsrc/Demo/alpha.cs:4\t1\nsrc/Demo/Z.cs:10\t1\nsrc/Demo/Z.cs:2\t0\n",
                         rows.read_bytes())
        self.assertEqual([], list(rows.parent.rglob("*.cobertura.xml")))

    def test_coverage_lane_enforces_the_floor_on_the_merged_total(self):
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.copy("ci.ps1")
        self.copy("eng/scripts/Invoke-SharpProof.ps1")
        self.copy("eng/scripts/SharpProof.HostParity.ps1")
        self.initialize_git()

        # Both ./ci.sh coverage and .\ci.ps1 coverage dispatch inside the canonical tooling container.
        bash_res = self.ci("coverage")
        self.assertEqual(0, bash_res.returncode, bash_res.stdout + bash_res.stderr)
        bash_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls() if "tooling" in c["args"]]
        self.assertIn(["coverage-merge", "-MinimumLinePercent", "100"], bash_cmds)

        self.log.unlink()
        ps_res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"), "coverage"],
                                env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, ps_res.returncode, ps_res.stdout + ps_res.stderr)
        ps_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls() if "tooling" in c["args"]]
        self.assertIn(["coverage-merge", "-MinimumLinePercent", "100"], ps_cmds)

        def shard(name, first, last):
            self.write(f"artifacts/coverage/{name}/lines.tsv", "".join(
                f"src/Subject/Subject.cs:{line}\t{int(first <= line <= last)}\n" for line in range(1, 201)))

        # Each shard covers about half of the lines; only their union is judged.
        shard("a", 1, 100)
        shard("b", 101, 200)
        result = self.pwsh("Invoke-SharpProofCoverage.ps1", "-Part", "Merge", "-MinimumLinePercent", "100")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("| **Total** | 200 | 200 | 100.00 |", result.stdout)
        # One uncovered line fails the floor, and the run names it.
        shard("b", 101, 199)
        result = self.pwsh("Invoke-SharpProofCoverage.ps1", "-Part", "Merge", "-MinimumLinePercent", "100")
        self.assertNotEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("Line coverage 99.50% (199 of 200 lines) is below the 100% floor.", result.stdout + result.stderr)
        self.assertIn("1  src/Subject/Subject.cs", result.stdout)
        self.assertEqual("src/Subject/Subject.cs:200\n",
            (self.repo / "artifacts/coverage/uncovered-lines.txt").read_text())

    def test_changed_coverage_fails_only_on_a_changed_line_the_tests_missed(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write("eng/coverage/SharpProof.Managed.runsettings", "<RunSettings />")
        self.write("eng/scripts/Export-SharpProofEmbeddedSymbols.ps1", "param($RepositoryRoot, $Configuration)")
        # The mocked dotnet writes the report the collector would: line 2 ran,
        # line 3 did not, and line 4 has no code.
        self.write("eng/scripts/dotnet.ps1", '''
            # A simple script, so that $args keeps -c and -p: as they are.
            if ($args -contains 'test') {
                $directory = $args[[Array]::IndexOf($args, '--results-directory') + 1]
                [void][IO.Directory]::CreateDirectory($directory)
                $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
                $other = [IO.Path]::GetFileName($directory) -eq 'Integration.Tests'
                '<coverage><sources><source>' + $root + '</source></sources><packages><package><classes>' +
                    '<class filename="src/Subject/Subject.cs"><lines><line number="2" hits="1"/>' +
                    '<line number="3" hits="' + [int]$other + '"/></lines></class></classes></package></packages></coverage>' |
                    Set-Content (Join-Path $directory 'mock.cobertura.xml')
            }
            $global:LASTEXITCODE = 0
        ''')
        module = self.repo / "eng/scripts/SharpProof.ContainerExecution.psm1"
        module.write_text(module.read_text().replace("'/unused'", "(Join-Path $PSScriptRoot 'dotnet.ps1')"))
        self.write("src/Subject.Tests/Subject.Tests.csproj", "<Project />")
        self.write("src/Integration/Integration.csproj", "<Project />")
        self.write("src/Integration.Tests/Integration.Tests.csproj", """
            <Project><ItemGroup><ProjectReference Include="../Subject/Subject.csproj" /></ItemGroup></Project>
        """)
        cross_test = self.write("src/Integration.Tests/Cross.cs", "class Cross {}")
        source = self.write("src/Subject/Subject.cs", "1\n2\n3\n4\n")
        self.initialize_git()

        def check():
            return self.pwsh("Invoke-SharpProofCoverage.ps1", "-Part", "Changed", "-ComparisonRef", "HEAD")

        source.write_text("1\ntwo\n3\nfour\n")
        result = check()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("Every measured changed line was run.", result.stdout)
        source.write_text("1\n2\nthree\n4\n")
        result = check()
        self.assertNotEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("Not run: src/Subject/Subject.cs:3", result.stdout)
        # The additional coverage is available only after the cross-project
        # regression itself changes. Preflight cannot pass a manual -Target.
        cross_test.write_text("class Cross { void Regression() {} }")
        result = check()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("Every measured changed line was run.", result.stdout)
        cross_test.write_text("class Cross {}")
        self.git("mv", "src/Integration.Tests/Cross.cs", "src/Integration.Tests/Renamed.cs")
        result = check()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def changed_fixture(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofChangedTests.ps1")
        self.write("src/ConsoleLoggingAnalyzer/ConsoleLoggingAnalyzer.csproj", '<Project Sdk="Microsoft.NET.Sdk" />')
        self.write("src/ConsoleLoggingAnalyzer/Analyzer.cs", "class Analyzer {}")
        self.write("src/ConsoleLoggingAnalyzer.Tests/ConsoleLoggingAnalyzer.Tests.csproj", '''
            <Project Sdk="Microsoft.NET.Sdk"><ItemGroup>
              <ProjectReference Include="../ConsoleLoggingAnalyzer/ConsoleLoggingAnalyzer.csproj" />
            </ItemGroup></Project>
        ''')
        self.write("src/ConsoleLoggingAnalyzer.Tests/Tests.cs", "class Tests {}")
        self.write("tests/Other.UnitTests/Other.UnitTests.csproj", '<Project Sdk="Microsoft.NET.Sdk" />')
        self.initialize_git()

    def changed_plan(self):
        result = self.pwsh("Invoke-SharpProofChangedTests.ps1", "-PlanOnly", "-ComparisonRef", "HEAD")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("ConsoleLoggingAnalyzer.Tests.csproj", result.stdout)
        return result.stdout

    def test_changed_analyzer_selects_its_non_sharpproof_named_test_project(self):
        self.changed_fixture()
        self.write("src/ConsoleLoggingAnalyzer/Analyzer.cs", "class Analyzer { int changed; }")
        self.assertNotIn("Other.UnitTests.csproj", self.changed_plan())

    def test_changed_test_source_selects_its_non_sharpproof_named_test_project(self):
        self.changed_fixture()
        self.write("src/ConsoleLoggingAnalyzer.Tests/Tests.cs", "class Tests { int changed; }")
        self.assertNotIn("Other.UnitTests.csproj", self.changed_plan())

    def test_changed_fallback_includes_all_test_filename_suffixes(self):
        self.changed_fixture()
        self.write("unowned.txt", "changed")
        self.assertIn("Other.UnitTests.csproj", self.changed_plan())

    def preflight_fixture(self):
        self.copy("eng/scripts/Get-SharpProofPreflightPlan.ps1")
        self.write("src/SharpProof.Frontend/Lowerer.cs", "class Lowerer {}\n")
        self.write("src/SharpProof.Frontend.Tests/SharpProof.Frontend.Tests.csproj", "<Project />\n")
        self.write("src/SharpProof.Worker/Worker.cs", "class Worker {}\n")
        self.write("src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj", "<Project />\n")
        self.write("src/SharpProof.Attributes/Attr.cs", "class Attr {}\n")
        self.write("src/SharpProof.Package/SharpProof.nuspec", "<package />\n")
        self.write("docs/guide.md", "# Guide\n")
        self.write(".github/workflows/ci.yml", "name: CI\n")
        self.write("tests/SharpProof.Gates/Corpus/observations.json", "{}\n")
        self.write("eng/container/toolchain.json", "{}\n")
        self.write("eng/Versions.props", "<Project />\n")
        self.write("README.md", "# Repo\n")
        self.initialize_git()
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")

    def preflight_plan(self, *args):
        result = self.pwsh("Get-SharpProofPreflightPlan.ps1", "-RepositoryRoot", str(self.repo),
                           "-NoFetch", "-Format", "Json", *args)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        return json.loads(result.stdout)

    def test_preflight_includes_edited_consumer_when_subject_has_no_matching_suite(self):
        self.preflight_fixture()
        self.write("src/SharpProof.CompilerCollector/Collector.cs", "class Collector {}")
        self.write("src/SharpProof.Worker.Tests/Worker.cs", "class Regression {}")
        self.write("src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj", """
            <Project><ItemGroup><ProjectReference Include="../SharpProof.CompilerCollector/SharpProof.CompilerCollector.csproj" /></ItemGroup></Project>
        """)
        self.git("add", ".")
        self.assertIn("coverage-changed", [gate["id"] for gate in self.preflight_plan()["gates"]])

    def test_preflight_plan_selects_impacted_gates_by_change_area(self):
        self.preflight_fixture()

        def gate_ids(plan):
            return [gate["id"] for gate in plan["gates"]]

        # Frontend C# edit triggers build-analyzers, format-check, coverage-changed,
        # fixed-semantic-edges, corpus, and api-evidence, without lint or packaging.
        self.write("src/SharpProof.Frontend/Lowerer.cs", "class Lowerer { int x; }\n")
        ids = gate_ids(self.preflight_plan())
        self.assertEqual(["format-check", "build-analyzers", "coverage-changed",
                          "fixed-semantic-edges", "corpus", "api-evidence"], ids)

        # Worker edit triggers cross-project gates without api-evidence.
        self.git("checkout", "--", ".")
        self.write("src/SharpProof.Worker/Worker.cs", "class Worker { int x; }\n")
        ids = gate_ids(self.preflight_plan())
        self.assertIn("build-analyzers", ids)
        self.assertIn("coverage-changed", ids)
        self.assertIn("fixed-semantic-edges", ids)
        self.assertIn("corpus", ids)
        self.assertNotIn("api-evidence", ids)
        self.assertNotIn("packaging", ids)

        # Docs-only edit runs docs and lint only.
        self.git("checkout", "--", ".")
        self.write("docs/guide.md", "# Guide updated\n")
        ids = gate_ids(self.preflight_plan())
        self.assertEqual(["docs", "lint"], ids)

        # Workflow edit runs lint only.
        self.git("checkout", "--", ".")
        self.write(".github/workflows/ci.yml", "name: CI updated\n")
        ids = gate_ids(self.preflight_plan())
        self.assertEqual(["lint"], ids)

        # Packaging nuspec edit runs layout, lint, and packaging.
        self.git("checkout", "--", ".")
        self.write("src/SharpProof.Package/SharpProof.nuspec", "<package version='1' />\n")
        ids = gate_ids(self.preflight_plan())
        self.assertIn("layout", ids)
        self.assertIn("lint", ids)
        self.assertIn("packaging", ids)

        # SharpProof.Attributes edit uses isolated-coverage instead of coverage-changed,
        # and adding a new file triggers layout.
        self.git("checkout", "--", ".")
        self.write("src/SharpProof.Attributes/NewAttr.cs", "class NewAttr {}\n")
        ids = gate_ids(self.preflight_plan())
        self.assertIn("layout", ids)
        self.assertIn("isolated-coverage", ids)
        self.assertNotIn("coverage-changed", ids)

        # --full mirrors all CI lanes plus merged coverage.
        full_ids = gate_ids(self.preflight_plan("-Full"))
        self.assertIn("build", full_ids)
        self.assertIn("gates-corpus-b", full_ids)
        self.assertEqual(["package-0", "package-1", "package-2"],
                         [lane for lane in full_ids if lane.startswith("package-")])
        self.assertIn("repository", full_ids)
        self.assertEqual("coverage", full_ids[-1])

    def test_preflight_drift_guard_detects_overlap_sensitive_gates_and_offline(self):
        self.preflight_fixture()
        # No upstream movement -> none.
        plan = self.preflight_plan()
        self.assertEqual("none", plan["drift"]["severity"])
        self.assertEqual(0, plan["drift"]["behindCount"])

        # Create a feature branch and advance origin/master on different files.
        base_sha = self.git("rev-parse", "HEAD").stdout.strip()
        self.git("checkout", "-qb", "feat/test")
        self.write("src/SharpProof.Frontend/Lowerer.cs", "class Lowerer { int branch; }\n")
        self.git("add", ".")
        self.git("commit", "-qm", "branch change")

        def advance_upstream(relative, content):
            self.git("checkout", "-q", "--detach", base_sha)
            self.write(relative, content)
            self.git("add", relative)
            self.git("commit", "-qm", "upstream " + relative)
            self.git("update-ref", "refs/remotes/origin/master", "HEAD")
            self.git("checkout", "-q", "feat/test")

        # Unrelated upstream change -> warning only.
        advance_upstream("README.md", "# Upstream unrelated\n")
        plan = self.preflight_plan()
        self.assertEqual("warning", plan["drift"]["severity"])
        self.assertEqual(1, plan["drift"]["behindCount"])

        # Sensitive corpus drift -> error.
        advance_upstream("tests/SharpProof.Gates/Corpus/observations.json", '{"moved":true}\n')
        plan = self.preflight_plan()
        self.assertEqual("error", plan["drift"]["severity"])
        self.assertIn("tests/SharpProof.Gates/Corpus/observations.json", plan["drift"]["sensitiveDriftFiles"])

        # Sensitive toolchain drift -> error.
        advance_upstream("eng/container/toolchain.json", '{"moved":true}\n')
        plan = self.preflight_plan()
        self.assertEqual("error", plan["drift"]["severity"])
        self.assertIn("eng/container/toolchain.json", plan["drift"]["sensitiveDriftFiles"])

        # Direct overlap on branch-modified file -> error.
        advance_upstream("src/SharpProof.Frontend/Lowerer.cs", "class Lowerer { int upstream; }\n")
        plan = self.preflight_plan()
        self.assertEqual("error", plan["drift"]["severity"])
        self.assertIn("src/SharpProof.Frontend/Lowerer.cs", plan["drift"]["overlappingFiles"])

        # Missing origin/master -> non-blocking.
        self.git("update-ref", "-d", "refs/remotes/origin/master")
        plan = self.preflight_plan()
        self.assertFalse(plan["drift"]["upstreamAvailable"])
        self.assertEqual("none", plan["drift"]["severity"])

    def test_tooling_fingerprint_determinism_and_freshness_detection(self):
        self.copy("eng/container/New-ToolingFingerprint.ps1")
        self.copy("eng/scripts/Test-SharpProofToolingFreshness.ps1")
        toolchain_payload = json.dumps({
            "dotnet": {"sdkVersion": "10.0.405", "baseImageDigest": "sha256:" + "1" * 64},
            "powershell": {"version": "7.5.12"},
            "z3": {"version": "4.12.2", "libraryBytes": 16, "librarySha256": "2" * 64},
        })
        container_files = {
            "Dockerfile": "FROM scratch\nRUN echo hi\n",
            "Install-ScriptTools.ps1": "Write-Output 'ok'\n",
            "New-ContainerContract.ps1": "Write-Output 'ok'\n",
            "New-ToolingFingerprint.ps1": (REPOSITORY / "eng/container/New-ToolingFingerprint.ps1").read_text(encoding="utf-8"),
            "Prepare-NativePayload.ps1": "Write-Output 'ok'\n",
            "dev-command.sh": "#!/bin/sh\n",
            "dev-init.sh": "#!/bin/sh\n",
            "entrypoint.sh": "#!/bin/sh\n",
            "hybrid-command.sh": "#!/bin/sh\n",
            "lease-exec.sh": "#!/bin/sh\n",
            "loop-command.sh": "#!/bin/sh\n",
            "toolchain.json": toolchain_payload + "\n",
        }
        lf_dir = self.root / "container-lf"
        crlf_dir = self.root / "container-crlf"
        lint_lf_dir = self.root / "lint-lf"
        lint_crlf_dir = self.root / "lint-crlf"
        lint_files = {
            "package.json": '{"name":"sharpproof-repository-lint","version":"1.0.0"}\n',
            "package-lock.json": '{"name":"sharpproof-repository-lint","lockfileVersion":3}\n',
        }
        for name, text in container_files.items():
            (lf_dir / name).parent.mkdir(parents=True, exist_ok=True)
            (lf_dir / name).write_bytes(text.replace("\r\n", "\n").encode("utf-8"))
            (crlf_dir / name).parent.mkdir(parents=True, exist_ok=True)
            (crlf_dir / name).write_bytes(text.replace("\r\n", "\n").replace("\n", "\r\n").encode("utf-8"))
            self.write("eng/container/" + name, text)
        for name, text in lint_files.items():
            (lint_lf_dir / name).parent.mkdir(parents=True, exist_ok=True)
            (lint_lf_dir / name).write_bytes(text.replace("\r\n", "\n").encode("utf-8"))
            (lint_crlf_dir / name).parent.mkdir(parents=True, exist_ok=True)
            (lint_crlf_dir / name).write_bytes(text.replace("\r\n", "\n").replace("\n", "\r\n").encode("utf-8"))
            self.write("eng/lint/" + name, text)

        fp_lf = self.root / "fp-lf.json"
        fp_crlf = self.root / "fp-crlf.json"
        for src, lint_src, out in ((lf_dir, lint_lf_dir, fp_lf), (crlf_dir, lint_crlf_dir, fp_crlf)):
            res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File",
                                  str(self.repo / "eng/container/New-ToolingFingerprint.ps1"),
                                  "-SourceRoot", str(src), "-LintRoot", str(lint_src), "-OutputPath", str(out)],
                                 env=self.env, capture_output=True, text=True, timeout=30)
            self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        self.assertEqual(json.loads(fp_lf.read_text())["fingerprintSha256"],
                         json.loads(fp_crlf.read_text())["fingerprintSha256"])

        contract = self.root / "contract.json"
        contract.write_text(json.dumps({
            "dotnetSdkVersion": "10.0.405",
            "dotnetBaseImageDigest": "sha256:" + "1" * 64,
            "z3LibraryBytes": 16,
            "z3LibrarySha256": "2" * 64,
        }), encoding="utf-8")
        native_root = self.root / "native"
        z3_file = native_root / "z3/4.12.2/linux-x64/libz3.so"
        z3_file.parent.mkdir(parents=True, exist_ok=True)
        z3_file.write_bytes(b"0123456789abcdef")

        def run_freshness(fp_path=fp_lf):
            res = self.pwsh("Test-SharpProofToolingFreshness.ps1",
                            "-RepositoryRoot", str(self.repo),
                            "-ImageToolchainPath", str(lf_dir / "toolchain.json"),
                            "-ImageFingerprintPath", str(fp_path),
                            "-ContainerContractPath", str(contract),
                            "-NativeRoot", str(native_root),
                            "-ImageDockerfilePath", str(lf_dir / "Dockerfile"),
                            "-ImageEntrypointPath", str(lf_dir / "entrypoint.sh"),
                            "-ImageInstallScriptToolsPath", str(lf_dir / "Install-ScriptTools.ps1"),
                            "-ImagePrepareNativePayloadPath", str(lf_dir / "Prepare-NativePayload.ps1"),
                            "-ImageNewContainerContractPath", str(lf_dir / "New-ContainerContract.ps1"),
                            "-AsJson")
            self.assertEqual(0, res.returncode, res.stdout + res.stderr)
            return {c["name"]: c for c in json.loads(res.stdout)}

        # Fresh image: all ok.
        checks = run_freshness()
        self.assertEqual("ok", checks["tooling-toolchain"]["status"])
        self.assertEqual("ok", checks["tooling-fingerprint"]["status"])
        self.assertEqual("ok", checks["tooling-native-z3"]["status"])

        # Missing fingerprint manifest (older image) with matching files -> warning.
        checks = run_freshness(fp_path=self.root / "missing-fp.json")
        self.assertEqual("warning", checks["tooling-fingerprint"]["status"])

        # Drifted eng/lint/package-lock.json -> error naming eng/lint/package-lock.json.
        self.write("eng/lint/package-lock.json", '{"name":"sharpproof-repository-lint","lockfileVersion":3,"bumped":true}\n')
        checks = run_freshness()
        self.assertEqual("error", checks["tooling-fingerprint"]["status"])
        self.assertIn("eng/lint/package-lock.json", checks["tooling-fingerprint"]["message"])
        self.write("eng/lint/package-lock.json", lint_files["package-lock.json"])

        # Drifted Dockerfile -> error naming Dockerfile and remediation.
        self.write("eng/container/Dockerfile", "FROM scratch\nRUN echo changed\n")
        checks = run_freshness()
        self.assertEqual("error", checks["tooling-fingerprint"]["status"])
        self.assertIn("eng/container/Dockerfile", checks["tooling-fingerprint"]["message"])
        self.assertIn("image-pull", checks["tooling-fingerprint"]["action"])

        # Drifted z3.libraryBytes -> both toolchain and native-z3 fail.
        drifted_toolchain = json.loads(toolchain_payload)
        drifted_toolchain["z3"]["libraryBytes"] = 32
        self.write("eng/container/toolchain.json", json.dumps(drifted_toolchain) + "\n")
        checks = run_freshness()
        self.assertEqual("error", checks["tooling-toolchain"]["status"])
        self.assertIn("z3.libraryBytes", checks["tooling-toolchain"]["message"])
        self.assertEqual("error", checks["tooling-native-z3"]["status"])

    def test_ci_parity_and_clean_cache_flags_and_preflight_execution(self):
        self.preflight_fixture()
        self.copy("eng/ci/compose.clean-cache.yaml")

        # --ci-parity applies exact CI limits and default CI package version.
        res = self.ci("--ci-parity", "build")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        call = self.calls()[0]
        self.assertEqual("4", call["env"]["SHARPPROOF_CONTAINER_CPU_LIMIT"])
        self.assertEqual("12g", call["env"]["SHARPPROOF_CONTAINER_MEMORY_LIMIT"])
        self.assertEqual("4g", call["env"]["SHARPPROOF_TMPFS_SIZE"])
        self.assertEqual("true", call["env"]["GITHUB_ACTIONS"])
        self.assertEqual("0.0.0-ci.1.1", call["env"]["SHARPPROOF_CI_PACKAGE_VERSION"])

        # Explicit SHARPPROOF_CI_PACKAGE_VERSION override is preserved.
        self.log.unlink()
        res = self.ci("--ci-parity", "build", env=dict(self.env, SHARPPROOF_CI_PACKAGE_VERSION="0.0.0-ci.99.7"))
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        self.assertEqual("0.0.0-ci.99.7", self.calls()[0]["env"]["SHARPPROOF_CI_PACKAGE_VERSION"])

        # --clean-cache mounts compose.clean-cache.yaml and removes throwaway volumes on exit.
        self.log.unlink()
        res = self.ci("--clean-cache", "tooling", "layout")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        calls = self.calls()
        compose_calls = [c for c in calls if c["args"][:1] == ["compose"]]
        self.assertTrue(compose_calls, f"Expected compose call; got calls={calls!r}, stdout={res.stdout!r}, stderr={res.stderr!r}")
        compose_call = compose_calls[0]
        self.assertIn("eng/ci/compose.clean-cache.yaml", compose_call["args"])
        nuget_vol = compose_call["env"]["SHARPPROOF_CLEAN_NUGET_VOLUME"]
        dotnet_vol = compose_call["env"]["SHARPPROOF_CLEAN_DOTNET_VOLUME"]
        self.assertTrue(nuget_vol.startswith("tooling-regression-clean-nuget-"))
        self.assertTrue(dotnet_vol.startswith("tooling-regression-clean-dotnet-"))
        cleanup_calls = [c["args"] for c in calls if c["args"][:3] == ["volume", "rm", "-f"]]
        self.assertIn(["volume", "rm", "-f", nuget_vol, dotnet_vol], cleanup_calls)

        # doctor fails when host image tree label mismatches workspace eng/container.
        self.log.unlink()
        res = self.ci("doctor", "--no-fetch", env=dict(self.env, MOCK_IMAGE_TREE_LABEL="0" * 64))
        self.assertNotEqual(0, res.returncode)
        self.assertIn("io.sharpproof.tooling.tree", res.stderr)

        # preflight --plan invokes zero Docker commands.
        self.log.unlink(missing_ok=True)
        self.write("src/SharpProof.Frontend/Lowerer.cs", "class Lowerer { int edit; }\n")
        res = self.ci("preflight", "--plan", "--no-fetch")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        self.assertIn("build-analyzers", res.stdout)
        self.assertIn("fixed-semantic-edges", res.stdout)
        self.assertFalse(self.log.exists())

        # preflight runs impacted gates including build-analyzers, coverage-changed,
        # fixed-semantic-edges, corpus, and api-evidence.
        res = self.ci("preflight", "--no-fetch")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        tooling_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls()
                        if c["args"][:1] == ["compose"] and "tooling" in c["args"]]
        self.assertIn(["doctor"], tooling_cmds)
        self.assertIn(["security", "-Configuration", "Release"], tooling_cmds)
        self.assertIn(["format-check"], tooling_cmds)
        self.assertIn(["corpus", "-Configuration", "Release"], tooling_cmds)
        self.assertTrue(any(cmd[:2] == ["coverage-changed", "-ComparisonRef"] for cmd in tooling_cmds))
        self.assertTrue(any("FullyQualifiedName~FrontendSemanticEdgeCaseTests" in cmd for cmd in tooling_cmds))
        self.assertTrue(any("SharpProof.ApiEvidence.Tests.slnf" in cmd for cmd in tooling_cmds))

    def test_windows_preflight_rechecks_the_linked_worktree_for_every_gate(self):
        self.preflight_fixture()
        self.write(".gitignore", "artifacts/\nnupkgs/\n")
        self.copy("ci.ps1")
        self.copy("eng/scripts/Invoke-SharpProof.ps1")
        self.copy("eng/scripts/SharpProof.HostParity.ps1")
        self.git("add", ".")
        self.git("commit", "-qm", "add wrapper")
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")
        self.write("docs/guide.md", "# Updated guide\n")
        self.git("commit", "-qam", "change docs")
        linked = self.root / "preflight-linked"
        self.git("worktree", "add", "--detach", str(linked), "HEAD")
        self.repo = linked
        head = self.git("rev-parse", "HEAD").stdout.strip()

        def check_manifest(expected, *flags):
            self.log.unlink(missing_ok=True)
            result = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(linked / "ci.ps1"),
                                     "preflight", "--no-fetch", *flags],
                                    env=dict(self.env, OS="Windows_NT"), capture_output=True, text=True, timeout=30)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            calls = [call for call in self.calls() if call["args"][:1] == ["compose"]]
            self.assertGreaterEqual(len(calls), 3)
            for call in calls:
                self.assertEqual(1, len(call["pointers"]))
                markers = [arg for arg in call["args"] if arg.startswith("SHARPPROOF_PREFLIGHT_CLEAN_HEAD=")]
                use_head = expected and "doctor" not in call["args"]
                self.assertEqual(["SHARPPROOF_PREFLIGHT_CLEAN_HEAD=" + head] if use_head else [], markers)

        check_manifest(True)
        check_manifest(False, "--ci-parity")
        for relative in ("nupkgs/new.nupkg", "pending.txt"):
            path = self.write(relative, "input\n")
            check_manifest(False)
            path.unlink()
        self.write("docs/guide.md", "# Edited guide\n")
        check_manifest(False)

    def test_powershell_parity_wrapper_handles_worktrees_ci_parity_clean_cache_and_doctor(self):
        self.preflight_fixture()
        self.write(".gitignore", "artifacts/\n")
        self.copy("ci.ps1")
        self.copy("eng/scripts/Invoke-SharpProof.ps1")
        self.copy("eng/scripts/SharpProof.HostParity.ps1")
        self.copy("eng/ci/compose.clean-cache.yaml")
        self.git("add", ".")
        self.git("commit", "-qm", "add ps wrapper")
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")

        # Pure helper unit tests (POSIX + Windows paths, project name, CI parity, clean cache).
        self.write("eng/scripts/check_parity_helpers.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.HostParity.ps1"
            $derived = Get-SharpProofComposeProjectName -RepositoryRoot '/tmp/My.Repo_01'
            $explicit = Get-SharpProofComposeProjectName -RepositoryRoot '/tmp/My.Repo_01' -ExplicitProjectName 'custom-proj'
            $winMount = Get-SharpProofWorktreeMountPlan -GitCommonDirectory 'D:\\w\\Main\\.git' -GitDirectory 'd:/w/main/.git/worktrees/sp-ci' -IsWindowsHost $true
            $normalMount = Get-SharpProofWorktreeMountPlan -GitCommonDirectory '/repo/.git' -GitDirectory '/repo/.git' -IsWindowsHost $false
            $parityDefault = Get-SharpProofCiParityEnvironment
            $parityOverride = Get-SharpProofCiParityEnvironment -ExistingPackageVersion '0.0.0-ci.42.2'
            $cleanSpec = Get-SharpProofCleanCacheSpec -ProjectName 'sp' -RunId 'abc123'
            [pscustomobject]@{
                derived = $derived
                explicit = $explicit
                winIsWorktree = $winMount.IsWorktree
                winPointer = $winMount.PointerContents
                winVolume = $winMount.CommonVolumeArg
                normalIsWorktree = $normalMount.IsWorktree
                parityCpu = $parityDefault.SHARPPROOF_CONTAINER_CPU_LIMIT
                parityMem = $parityDefault.SHARPPROOF_CONTAINER_MEMORY_LIMIT
                parityTmpfs = $parityDefault.SHARPPROOF_TMPFS_SIZE
                parityGha = $parityDefault.GITHUB_ACTIONS
                parityVer = $parityDefault.SHARPPROOF_CI_PACKAGE_VERSION
                overrideVer = $parityOverride.SHARPPROOF_CI_PACKAGE_VERSION
                cleanNuget = $cleanSpec.NuGetVolume
                cleanDotnet = $cleanSpec.DotNetVolume
            } | ConvertTo-Json -Compress
        ''')
        helper_res = self.pwsh("check_parity_helpers.ps1")
        self.assertEqual(0, helper_res.returncode, helper_res.stdout + helper_res.stderr)
        data = json.loads(helper_res.stdout)
        self.assertEqual("myrepo_01", data["derived"])
        self.assertEqual("custom-proj", data["explicit"])
        self.assertTrue(data["winIsWorktree"])
        self.assertEqual("gitdir: /git-common/worktrees/sp-ci\n", data["winPointer"])
        self.assertEqual("D:/w/Main/.git:/git-common:ro", data["winVolume"])
        self.assertFalse(data["normalIsWorktree"])
        self.assertEqual("4", data["parityCpu"])
        self.assertEqual("12g", data["parityMem"])
        self.assertEqual("4g", data["parityTmpfs"])
        self.assertEqual("true", data["parityGha"])
        self.assertEqual("0.0.0-ci.1.1", data["parityVer"])
        self.assertEqual("0.0.0-ci.42.2", data["overrideVer"])
        self.assertEqual("sp-clean-nuget-abc123", data["cleanNuget"])
        self.assertEqual("sp-clean-dotnet-abc123", data["cleanDotnet"])

        # Linked worktree end-to-end via ci.ps1 with --ci-parity and --clean-cache.
        common = self.repo / ".git"
        linked = self.root / "ps-linked"
        self.git("worktree", "add", "--detach", str(linked), "HEAD")
        res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(linked / "ci.ps1"),
                              "--ci-parity", "--clean-cache", "tooling", "layout"],
                             env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        calls = self.calls()
        compose_calls = [c for c in calls if c["args"][:1] == ["compose"]]
        self.assertTrue(compose_calls, f"Expected compose call; got calls={calls!r}, stdout={res.stdout!r}, stderr={res.stderr!r}")
        compose_call = compose_calls[0]
        self.assertIn(str(common) + ":/git-common:ro", compose_call["args"])
        self.assertEqual(1, len(compose_call["pointers"]))

        # Opt-out dev workflow plan unit tests (defaults, qualification fallback, CI parity, explicit opt-outs).
        self.write("eng/scripts/check_dev_workflow_plan.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.HostParity.ps1"
            $localTest = Get-SharpProofDevWorkflowPlan -Command 'test'
            $localBuild = Get-SharpProofDevWorkflowPlan -Command 'build'
            $localGolden = Get-SharpProofDevWorkflowPlan -Command 'test' -UpdateGolden $true
            $localQual = Get-SharpProofDevWorkflowPlan -Command 'coverage-changed'
            $localPack = Get-SharpProofDevWorkflowPlan -Command 'pack'
            $ciParityTest = Get-SharpProofDevWorkflowPlan -Command 'test' -CiParity $true
            $ghaTest = Get-SharpProofDevWorkflowPlan -Command 'test' -IsGithubActions $true
            $optOutTooling = Get-SharpProofDevWorkflowPlan -Command 'test' -ExplicitMode 'tooling'
            $optOutEnv = Get-SharpProofDevWorkflowPlan -Command 'test' -EnvMode 'tooling' -EnvStorage 'ext4' -EnvSharedNuGetCache '0'
            $optOutStorageCache = Get-SharpProofDevWorkflowPlan -Command 'test' -ExplicitStorage 'ext4' -ExplicitSharedNuGetCache $false -ExplicitMsbuildMaxCpuCount 0
            $cleanCacheTest = Get-SharpProofDevWorkflowPlan -Command 'test' -CleanCache $true
            [pscustomobject]@{
                localTest = $localTest
                localBuild = $localBuild
                localGolden = $localGolden
                localQual = $localQual
                localPack = $localPack
                ciParityTest = $ciParityTest
                ghaTest = $ghaTest
                optOutTooling = $optOutTooling
                optOutEnv = $optOutEnv
                optOutStorageCache = $optOutStorageCache
                cleanCacheTest = $cleanCacheTest
            } | ConvertTo-Json -Depth 4 -Compress
        ''')
        plan_res = self.pwsh("check_dev_workflow_plan.ps1")
        self.assertEqual(0, plan_res.returncode, plan_res.stdout + plan_res.stderr)
        plans = json.loads(plan_res.stdout)
        self.assertEqual({"Mode": "loop", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 4}, plans["localTest"])
        self.assertEqual({"Mode": "loop", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 4}, plans["localBuild"])
        self.assertEqual({"Mode": "hybrid", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 4}, plans["localGolden"])
        self.assertEqual({"Mode": "tooling", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 0}, plans["localQual"])
        self.assertEqual({"Mode": "tooling", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 0}, plans["localPack"])
        self.assertEqual({"Mode": "tooling", "Storage": "ext4", "SharedNuGetCache": False, "MsbuildMaxCpuCount": 0}, plans["ciParityTest"])
        self.assertEqual({"Mode": "tooling", "Storage": "ext4", "SharedNuGetCache": False, "MsbuildMaxCpuCount": 0}, plans["ghaTest"])
        self.assertEqual({"Mode": "tooling", "Storage": "ram", "SharedNuGetCache": True, "MsbuildMaxCpuCount": 0}, plans["optOutTooling"])
        self.assertEqual({"Mode": "tooling", "Storage": "ext4", "SharedNuGetCache": False, "MsbuildMaxCpuCount": 0}, plans["optOutEnv"])
        self.assertEqual({"Mode": "loop", "Storage": "ext4", "SharedNuGetCache": False, "MsbuildMaxCpuCount": 0}, plans["optOutStorageCache"])
        self.assertEqual({"Mode": "loop", "Storage": "ram", "SharedNuGetCache": False, "MsbuildMaxCpuCount": 4}, plans["cleanCacheTest"])

        # End-to-end linked worktree via ci.ps1: default local `test` uses RAM loop + shared NuGet cache + -m:4,
        # while `-Mode tooling -NoSharedNuGetCache` opts back out cleanly.
        self.log.unlink()
        dev_env = dict(self.env)
        for key in ("GITHUB_ACTIONS", "SHARPPROOF_DEV_MODE", "SHARPPROOF_DEV_STORAGE",
                    "SHARPPROOF_SHARED_NUGET_CACHE", "SHARPPROOF_MSBUILD_MAX_CPU_COUNT"):
            dev_env.pop(key, None)
        res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(linked / "ci.ps1"),
                              "test", "-Target", "SharpProof.Frontend.Tests", "-Fast"],
                             env=dev_env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        dev_calls = [c["args"] for c in self.calls() if c["args"][:1] == ["compose"]]
        self.assertTrue(any("up" in a and "loop" in a and any(x.endswith("compose.ram.yaml") for x in a)
                            and any(x.endswith("compose.shared-cache.yaml") for x in a) for a in dev_calls), dev_calls)
        self.assertTrue(any("exec" in a and "sharpproof-loop" in a
                            and "SHARPPROOF_MSBUILD_MAX_CPU_COUNT=4" in a for a in dev_calls), dev_calls)

        self.log.unlink()
        res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(linked / "ci.ps1"),
                              "-Mode", "tooling", "-NoSharedNuGetCache", "test", "-Target", "SharpProof.Frontend.Tests"],
                             env=dev_env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        optout_calls = [c["args"] for c in self.calls() if c["args"][:1] == ["compose"]]
        self.assertTrue(any("run" in a and "tooling" in a for a in optout_calls), optout_calls)
        self.assertFalse(any(any(x.endswith("compose.shared-cache.yaml") or x.endswith("compose.ram.yaml") for x in a)
                             for a in optout_calls), optout_calls)
        pointer, contents = next(iter(compose_call["pointers"].items()))
        self.assertEqual("gitdir: /git-common/worktrees/ps-linked\n", contents)
        self.assertFalse(Path(pointer).exists(), "temporary pointer must be removed")
        self.assertEqual("4", compose_call["env"]["SHARPPROOF_CONTAINER_CPU_LIMIT"])
        self.assertEqual("12g", compose_call["env"]["SHARPPROOF_CONTAINER_MEMORY_LIMIT"])
        self.assertEqual("4g", compose_call["env"]["SHARPPROOF_TMPFS_SIZE"])
        self.assertEqual("true", compose_call["env"]["GITHUB_ACTIONS"])
        self.assertTrue(any(a.endswith("eng/ci/compose.clean-cache.yaml") for a in compose_call["args"]))
        nuget_vol = compose_call["env"]["SHARPPROOF_CLEAN_NUGET_VOLUME"]
        dotnet_vol = compose_call["env"]["SHARPPROOF_CLEAN_DOTNET_VOLUME"]
        self.assertIn(["volume", "rm", "-f", nuget_vol, dotnet_vol], [c["args"] for c in calls])

        # doctor -Format Json keeps stdout valid JSON.
        self.log.unlink()
        doc_res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(linked / "ci.ps1"),
                                  "doctor", "--no-fetch", "-Format", "Json"],
                                 env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, doc_res.returncode, doc_res.stdout + doc_res.stderr)
        parsed_doc = json.loads(doc_res.stdout)
        self.assertEqual(1, parsed_doc["schemaVersion"])

    def test_local_ci_parallel_mirror_bash_and_powershell(self):
        self.preflight_fixture()
        self.write(".gitignore", "artifacts/\n")
        self.copy("ci.ps1")
        self.copy("eng/scripts/Invoke-SharpProof.ps1")
        self.copy("eng/scripts/SharpProof.HostParity.ps1")
        self.copy("eng/ci/compose.clean-cache.yaml")
        self.write("eng/lint/package.json", '{"name":"lint"}\n')
        self.write("eng/lint/package-lock.json", '{"lockfileVersion":3}\n')
        self.git("add", ".")
        self.git("commit", "-qm", "local ci mirror fixture")
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")

        # Verify pure local-CI helpers in SharpProof.HostParity.ps1.
        self.write("eng/scripts/check_ci_helpers.ps1", '''
            $ErrorActionPreference = 'Stop'
            . "$PSScriptRoot/SharpProof.HostParity.ps1"
            $origin = [DateTime]::SpecifyKind([DateTime]::Parse('2026-12-26T00:00:00'), [DateTimeKind]::Utc)
            $records = @(
                [pscustomobject]@{ Lane = 'build'; Result = 'PASS'; StartUtc = $origin; FinishUtc = $origin.AddSeconds(12) },
                [pscustomobject]@{ Lane = 'repository'; Result = 'FAIL'; StartUtc = $origin.AddSeconds(3); FinishUtc = $origin.AddSeconds(25) }
            )
            [pscustomobject]@{
                lanes = @(Get-SharpProofCiLanes)
                jobs1 = Get-SharpProofDefaultCiParallelLanes -AvailableProcessors 2
                jobs2 = Get-SharpProofDefaultCiParallelLanes -AvailableProcessors 8
                jobs4 = Get-SharpProofDefaultCiParallelLanes -AvailableProcessors 28
                proj  = Get-SharpProofLaneComposeProjectName -BaseProjectName 'Sp.Proj' -RunId '100-9' -Lane 'package-1'
                md    = Format-SharpProofLocalCiTimings -Records $records -OriginUtc $origin
            } | ConvertTo-Json -Depth 4 -Compress
        ''')
        helper_res = self.pwsh("check_ci_helpers.ps1")
        self.assertEqual(0, helper_res.returncode, helper_res.stdout + helper_res.stderr)
        hdata = json.loads(helper_res.stdout)
        self.assertEqual(11, len(hdata["lanes"]))
        self.assertEqual(1, hdata["jobs1"])
        self.assertEqual(2, hdata["jobs2"])
        self.assertEqual(4, hdata["jobs4"])
        self.assertEqual("spproj-ci-100-9-package-1", hdata["proj"])
        self.assertLess(hdata["md"].index("| repository | FAIL | 3 | 22 | 25 |"),
                        hdata["md"].index("| build | PASS | 0 | 12 | 12 |"))

        # 1. Full 11-lane parallel CI + coverage merge via ./ci.sh ci --jobs 3.
        self.log.unlink(missing_ok=True)
        res = self.ci("ci", "--jobs", "3")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        self.assertIn("Local CI passed (12 step(s)", res.stdout)
        self.assertTrue((self.repo / "artifacts/ci-run/timings.md").is_file())
        records = self.calls()
        compose_runs = [c for c in records if c["args"][:1] == ["compose"] and "run" in c["args"]]
        lane_projects = {c["env"]["COMPOSE_PROJECT_NAME"] for c in compose_runs}
        self.assertGreaterEqual(len(lane_projects), 12)
        for c in compose_runs:
            self.assertEqual("4", c["env"]["SHARPPROOF_CONTAINER_CPU_LIMIT"])
            self.assertEqual("12g", c["env"]["SHARPPROOF_CONTAINER_MEMORY_LIMIT"])
            self.assertEqual("4g", c["env"]["SHARPPROOF_TMPFS_SIZE"])
            self.assertEqual("true", c["env"]["GITHUB_ACTIONS"])
            if not c["env"]["COMPOSE_PROJECT_NAME"].endswith("-coverage"):
                self.assertEqual("0", c["env"]["DOTNET_TieredPGO"])
                self.assertIn("DOTNET_TieredPGO", c["args"])
            self.assertEqual("0", c["env"]["SHARPPROOF_CONCURRENCY_LEASE"])
            self.assertEqual("tooling-regression-tooling:local", c["env"]["SHARPPROOF_TOOLING_IMAGE"])
            self.assertIn("eng/ci/compose.clean-cache.yaml", c["args"])
        cmds = [c["args"][c["args"].index("tooling") + 1:] for c in compose_runs if "tooling" in c["args"]]
        self.assertIn(["coverage-merge", "-MinimumLinePercent", "100"], cmds)
        self.assertIn(["scan-image"], cmds)
        self.assertIn(["lint"], cmds)
        self.assertIn(["security", "-Configuration", "Release", "-IncludeIsolatedCoverage"], cmds)
        # Throwaway volumes for every lane were cleaned up.
        vol_removals = [c["args"] for c in records if c["args"][:3] == ["volume", "rm", "-f"]]
        self.assertGreaterEqual(len(vol_removals), 12)

        # 2. Full 11-lane parallel CI + coverage merge via .\ci.ps1 ci -ParallelLanes 3.
        self.log.unlink()
        ps_res = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                                 "ci", "-ParallelLanes", "3"],
                                env=self.env, capture_output=True, text=True, timeout=60)
        self.assertEqual(0, ps_res.returncode, ps_res.stdout + ps_res.stderr)
        self.assertIn("Local CI passed (12 step(s)", ps_res.stdout)
        ps_records = self.calls()
        ps_compose = [c for c in ps_records if c["args"][:1] == ["compose"] and "run" in c["args"]]
        self.assertGreaterEqual(len({c["env"]["COMPOSE_PROJECT_NAME"] for c in ps_compose}), 12)
        for c in ps_compose:
            self.assertEqual("4", c["env"]["SHARPPROOF_CONTAINER_CPU_LIMIT"])
            self.assertEqual("12g", c["env"]["SHARPPROOF_CONTAINER_MEMORY_LIMIT"])
            self.assertEqual("4g", c["env"]["SHARPPROOF_TMPFS_SIZE"])
            self.assertEqual("true", c["env"]["GITHUB_ACTIONS"])
            if not c["env"]["COMPOSE_PROJECT_NAME"].endswith("-coverage"):
                self.assertEqual("0", c["env"]["DOTNET_TieredPGO"])
                self.assertIn("DOTNET_TieredPGO", c["args"])
            self.assertEqual("0", c["env"]["SHARPPROOF_CONCURRENCY_LEASE"])
            self.assertEqual("tooling-regression-tooling:local", c["env"]["SHARPPROOF_TOOLING_IMAGE"])
        ps_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in ps_compose if "tooling" in c["args"]]
        self.assertIn(["coverage-merge", "-MinimumLinePercent", "100"], ps_cmds)
        self.assertIn(["scan-image"], ps_cmds)
        self.assertIn(["lint"], ps_cmds)
        for calls in (compose_runs, ps_compose):
            # Lanes with side-by-side checks create their volumes before starting them.
            for lane in ("-build", "-repository", "-gates-corpus-b"):
                first = next(c["args"][c["args"].index("tooling") + 1:] for c in calls
                             if "tooling" in c["args"] and c["env"]["COMPOSE_PROJECT_NAME"].endswith(lane))
                self.assertEqual(["dev", "-c", "true"], first)
        for commands in (cmds, ps_cmds):
            self.assertCountEqual(
                [["coverage", "-CoveragePart", "Package", "-PackagePartitionCount", "3", "-PackagePartition", str(i)]
                 for i in range(3)],
                [cmd for cmd in commands if "-PackagePartitionCount" in cmd])
            self.assertEqual(1, commands.count(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "GatesCorpusB"]))
            self.assertEqual(1, commands.count(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "ProjectsWithoutFuzz"]))
            self.assertEqual(1, commands.count(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "GatesShardsCI"]))
            self.assertEqual(1, commands.count(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "GatesRepositoryCI"]))
            self.assertEqual(1, commands.count(["self-apply", "-Configuration", "Release"]))
        for calls in (records, ps_records):
            for args in (["mocked-tooling-regressions", "-v"], ["mocked-consumer-baseline"]):
                projects = [call["env"]["COMPOSE_PROJECT_NAME"] for call in calls if call["args"] == args]
                self.assertEqual(1, len(projects))
                self.assertTrue(projects[0].endswith("-gates-corpus-b"))

        # 3. Single-lane CI execution (including -SkipImageBuild under StrictMode) and non-colliding top-level shortcuts vs inner-loop dev build.
        self.log.unlink()
        single_ps = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                                    "ci", "-SkipImageBuild", "build"],
                                   env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, single_ps.returncode, single_ps.stdout + single_ps.stderr)
        self.assertIn("1 lane(s)", single_ps.stdout)
        self.assertIn("| build | PASS |", (self.repo / "artifacts/ci-run/timings.md").read_text(encoding="utf-8"))
        single_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls() if "tooling" in c["args"]]
        self.assertIn(["security", "-Configuration", "Release", "-IncludeIsolatedCoverage"], single_cmds)
        self.assertIn(["format-check"], single_cmds)

        # Top-level .\ci.ps1 build stays on fast RAM loop dev mode (never hijacked by CI build lane).
        self.log.unlink()
        dev_env = dict(self.env)
        for key in ("GITHUB_ACTIONS", "SHARPPROOF_DEV_MODE", "SHARPPROOF_DEV_STORAGE",
                    "SHARPPROOF_SHARED_NUGET_CACHE", "SHARPPROOF_MSBUILD_MAX_CPU_COUNT"):
            dev_env.pop(key, None)
        dev_build = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                                    "build", "-Target", "SharpProof.Frontend.Tests"],
                                   env=dev_env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, dev_build.returncode, dev_build.stdout + dev_build.stderr)
        dev_calls = [c["args"] for c in self.calls() if c["args"][:1] == ["compose"]]
        self.assertTrue(any("exec" in a and "sharpproof-loop" in a for a in dev_calls), dev_calls)

        # Top-level non-colliding lane shortcut .\ci.ps1 projects invokes its CI coverage shard.
        self.log.unlink()
        top_proj = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                                   "projects"],
                                  env=dev_env, capture_output=True, text=True, timeout=30)
        self.assertEqual(0, top_proj.returncode, top_proj.stdout + top_proj.stderr)
        top_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls() if "tooling" in c["args"]]
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "ProjectsWithoutFuzz"], top_cmds)

        # 4. Failing lane aggregates failures and skips coverage merge.
        self.log.unlink()
        fail_res = self.ci("ci", "--jobs", "3", env=dict(self.env, MOCK_FAIL_ARG="WorkerB"))
        self.assertNotEqual(0, fail_res.returncode)
        self.assertIn("Local CI failed lanes: worker-b", fail_res.stderr)
        self.assertIn("Skipping coverage merge", fail_res.stderr)
        fail_cmds = [c["args"][c["args"].index("tooling") + 1:] for c in self.calls() if "tooling" in c["args"]]
        self.assertNotIn(["coverage-merge", "-MinimumLinePercent", "100"], fail_cmds)

    def test_local_ci_merge_master_clean_dirty_conflict_and_cleanup(self):
        self.preflight_fixture()
        self.write(".gitignore", "artifacts/\n")
        self.copy("ci.ps1")
        self.copy("eng/scripts/Invoke-SharpProof.ps1")
        self.copy("eng/scripts/SharpProof.HostParity.ps1")
        self.copy("eng/ci/compose.clean-cache.yaml")
        self.git("add", ".")
        self.git("commit", "-qm", "base commit")
        base_sha = self.git("rev-parse", "HEAD").stdout.strip()
        self.git("update-ref", "refs/remotes/origin/master", base_sha)

        # Advance origin/master on README.md while feature branch edits docs/guide.md (clean merge).
        self.git("checkout", "-qb", "feat/merge-test")
        self.write("docs/guide.md", "# Feature Guide\n")
        self.git("add", "docs/guide.md")
        self.git("commit", "-qm", "feature change")
        feature_sha = self.git("rev-parse", "HEAD").stdout.strip()

        self.git("checkout", "-q", "--detach", base_sha)
        self.write("README.md", "# Master Updated\n")
        self.git("add", "README.md")
        self.git("commit", "-qm", "master change")
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")
        self.git("checkout", "-q", "feat/merge-test")

        # 1. Dirty working tree fails fast before touching Docker or worktrees.
        self.write("docs/guide.md", "# Uncommitted edit\n")
        self.log.unlink(missing_ok=True)
        dirty_sh = self.ci("ci", "--merge-master", "--no-fetch", "build")
        self.assertEqual(2, dirty_sh.returncode)
        self.assertIn("clean working tree", dirty_sh.stderr)
        self.assertFalse(self.log.exists())

        dirty_ps = subprocess.run(["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                                   "ci", "-MergeMaster", "-NoFetch", "build"],
                                  env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(2, dirty_ps.returncode)
        self.assertIn("clean working tree", dirty_ps.stderr)
        self.assertFalse(self.log.exists())
        self.git("checkout", "--", "docs/guide.md")

        # 2. Clean synthetic merge succeeds via both ./ci.sh and .\ci.ps1 and cleans up temp worktree.
        for label, cmd in (
            ("bash", ["bash", str(self.repo / "ci.sh"), "ci", "--merge-master", "--no-fetch", "build"]),
            ("pwsh", ["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                      "ci", "-MergeMaster", "-NoFetch", "build"]),
        ):
            with self.subTest(shell=label):
                self.log.unlink(missing_ok=True)
                res = subprocess.run(cmd, env=self.env, capture_output=True, text=True, timeout=45)
                self.assertEqual(0, res.returncode, res.stdout + res.stderr)
                self.assertIn("Created synthetic merge worktree", res.stdout)
                self.assertEqual(feature_sha, self.git("rev-parse", "HEAD").stdout.strip())
                self.assertEqual("feat/merge-test", self.git("rev-parse", "--abbrev-ref", "HEAD").stdout.strip())
                self.assertEqual("", self.git("status", "--porcelain").stdout.strip())
                self.assertIn("| build | PASS |", (self.repo / "artifacts/ci-run/timings.md").read_text(encoding="utf-8"))
                worktrees = [line for line in self.git("worktree", "list", "--porcelain").stdout.splitlines()
                             if line.startswith("worktree ")]
                self.assertEqual(1, len(worktrees), f"Temporary merge worktree leaked: {worktrees}")

        # 3. Conflicting origin/master change fails fast with conflict file path and cleans up worktree.
        self.git("checkout", "-q", "--detach", base_sha)
        self.write("docs/guide.md", "# Conflicting Master Guide\n")
        self.git("add", "docs/guide.md")
        self.git("commit", "-qm", "conflicting master change")
        self.git("update-ref", "refs/remotes/origin/master", "HEAD")
        self.git("checkout", "-q", "feat/merge-test")

        for label, cmd in (
            ("bash", ["bash", str(self.repo / "ci.sh"), "ci", "--merge-master", "--no-fetch", "build"]),
            ("pwsh", ["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "ci.ps1"),
                      "ci", "-MergeMaster", "-NoFetch", "build"]),
        ):
            with self.subTest(conflict_shell=label):
                res = subprocess.run(cmd, env=self.env, capture_output=True, text=True, timeout=30)
                self.assertNotEqual(0, res.returncode)
                self.assertIn("Merge conflict", res.stderr)
                self.assertIn("docs/guide.md", res.stderr)
                worktrees = [line for line in self.git("worktree", "list", "--porcelain").stdout.splitlines()
                             if line.startswith("worktree ")]
                self.assertEqual(1, len(worktrees), f"Conflicting merge worktree leaked: {worktrees}")

    def test_scan_image_script_validates_report_and_passes_exclusions(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofImageScan.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write(".grype.yaml", "ignore: []\n")
        syft_log = self.root / "syft-call.json"
        grype_log = self.root / "grype-call.json"
        self.env["MOCK_SYFT_LOG"] = str(syft_log)
        self.env["MOCK_GRYPE_LOG"] = str(grype_log)
        self.command("syft", r'''
            import json, os, pathlib, sys
            args = sys.argv[1:]
            pathlib.Path(os.environ["MOCK_SYFT_LOG"]).write_text(json.dumps({
                "args": args,
                "cache_dir": os.environ.get("SYFT_CACHE_DIR", ""),
                "update_check": os.environ.get("SYFT_CHECK_FOR_APP_UPDATE", ""),
                "golang_symbols": os.environ.get("SYFT_GOLANG_CAPTURE_SYMBOLS", ""),
            }))
            out_arg = next(a for a in args if a.startswith("syft-json="))
            out_path = pathlib.Path(out_arg.split("=", 1)[1])
            if os.environ.get("MOCK_SYFT_EMPTY_ARTIFACTS") == "1":
                payload = {"artifacts": [], "distro": {"id": "ubuntu", "versionID": "24.04"}}
            else:
                payload = {"artifacts": [{"name": "bash", "version": "5.2"}], "distro": {"id": "ubuntu", "versionID": "24.04"}}
            out_path.write_text(json.dumps(payload), encoding="utf-8")
            sys.exit(int(os.environ.get("MOCK_SYFT_EXIT", "0")))
        ''')
        self.command("grype", r'''
            import json, os, pathlib, sys
            args = sys.argv[1:]
            pathlib.Path(os.environ["MOCK_GRYPE_LOG"]).write_text(json.dumps({
                "args": args,
                "db_cache": os.environ.get("GRYPE_DB_CACHE_DIR", ""),
                "update_check": os.environ.get("GRYPE_CHECK_FOR_APP_UPDATE", ""),
            }))
            json_arg = next(a for a in args if a.startswith("json="))
            out_path = pathlib.Path(json_arg.split("=", 1)[1])
            if os.environ.get("MOCK_GRYPE_EMPTY_DISTRO") == "1":
                payload = {"matches": [], "distro": {}}
            else:
                payload = {"matches": [], "distro": {"name": "ubuntu", "version": "24.04"}}
            out_path.write_text(json.dumps(payload), encoding="utf-8")
            sys.exit(int(os.environ.get("MOCK_GRYPE_EXIT", "0")))
        ''')

        res = self.pwsh("Invoke-SharpProofImageScan.ps1")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        scall = json.loads(syft_log.read_text(encoding="utf-8"))
        self.assertEqual(["scan", "dir:/"], scall["args"][:2])
        self.assertIn("--override-default-catalogers", scall["args"])
        self.assertIn("image", scall["args"])
        self.assertIn("./workspace/**", scall["args"])
        self.assertIn("./home/sharpproof/**", scall["args"])
        self.assertIn("./tmp/**", scall["args"])
        self.assertEqual("false", scall["update_check"])
        self.assertEqual("extended-stdlib", scall["golang_symbols"])
        self.assertTrue(scall["cache_dir"])
        self.assertFalse(Path(scall["cache_dir"]).exists(), "temp syft cache dir must be cleaned up")

        call = json.loads(grype_log.read_text(encoding="utf-8"))
        self.assertTrue(call["args"][0].startswith("sbom:"), call["args"])
        self.assertIn("--only-fixed", call["args"])
        self.assertIn("--fail-on", call["args"])
        self.assertIn("high", call["args"])
        self.assertEqual("false", call["update_check"])
        self.assertTrue(call["db_cache"])
        self.assertFalse(Path(call["db_cache"]).exists(), "temp grype DB cache dir must be cleaned up")

        # Empty SBOM artifacts fail closed.
        empty_sbom = subprocess.run(
            ["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "eng/scripts/Invoke-SharpProofImageScan.ps1")],
            env=dict(self.env, MOCK_SYFT_EMPTY_ARTIFACTS="1"), capture_output=True, text=True, timeout=30)
        self.assertNotEqual(0, empty_sbom.returncode)
        self.assertIn("zero artifacts", empty_sbom.stdout + empty_sbom.stderr)

        # Missing distro metadata fails closed even if grype exited 0.
        bad_distro = subprocess.run(
            ["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "eng/scripts/Invoke-SharpProofImageScan.ps1")],
            env=dict(self.env, MOCK_GRYPE_EMPTY_DISTRO="1"), capture_output=True, text=True, timeout=30)
        self.assertNotEqual(0, bad_distro.returncode)
        self.assertIn("distro", bad_distro.stdout + bad_distro.stderr)

        # Non-zero grype exit (fixable High/Critical CVE) fails the scan.
        vuln = subprocess.run(
            ["pwsh", "-NoLogo", "-NoProfile", "-File", str(self.repo / "eng/scripts/Invoke-SharpProofImageScan.ps1")],
            env=dict(self.env, MOCK_GRYPE_EXIT="1"), capture_output=True, text=True, timeout=30)
        self.assertNotEqual(0, vuln.returncode)

    def test_scan_image_fetches_pinned_scanners_and_rejects_a_changed_download(self):
        self.assertIsNone(shutil.which("syft"), "the tooling image must not carry the scanners")
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofImageScan.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write(".grype.yaml", "ignore: []\n")
        releases = self.root / "releases"
        releases.mkdir()
        reports = {
            "syft": ('"syft-json="', {"artifacts": [{"name": "bash"}], "distro": {"id": "ubuntu"}}),
            "grype": ('"json="', {"matches": [], "distro": {"name": "ubuntu"}}),
        }
        pins = {}
        for name, (prefix, report) in reports.items():
            tool = releases / name
            tool.write_text(f"#!{sys.executable}\nimport pathlib, sys\n"
                            f"out = next(a for a in sys.argv if a.startswith({prefix})).split('=', 1)[1]\n"
                            f"pathlib.Path(out).write_text({json.dumps(report)!r})\n", encoding="utf-8")
            tool.chmod(0o755)
            archive = releases / (name + ".tar.gz")
            with tarfile.open(archive, "w:gz") as bundle:
                bundle.add(tool, arcname=name)
            pins[name] = {"version": "9.9.9", "sha256": hashlib.sha256(archive.read_bytes()).hexdigest()}

        handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory=str(releases))
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler)
        self.addCleanup(server.server_close)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.shutdown)
        for name, pin in pins.items():
            pin["url"] = f"http://127.0.0.1:{server.server_port}/{name}.tar.gz"

        self.write("eng/security/scan-tools.json", json.dumps(pins))
        res = self.pwsh("Invoke-SharpProofImageScan.ps1")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)

        pins["grype"]["sha256"] = "0" * 64
        self.write("eng/security/scan-tools.json", json.dumps(pins))
        res = self.pwsh("Invoke-SharpProofImageScan.ps1")
        self.assertNotEqual(0, res.returncode)
        self.assertIn("does not match its pinned checksum", res.stdout + res.stderr)

    def test_ci_reuses_only_the_complete_successful_coverage_merge(self):
        self.powershell_fixture()
        for script in ("Invoke-SharpProofContainer", "Invoke-SharpProofCoverage", "Resolve-SharpProofContainedPath"):
            self.copy(f"eng/scripts/{script}.ps1")
        root = self.repo / "artifacts/coverage"
        output = self.root / "outputs"
        lanes = json.loads(subprocess.check_output(["bash", "ci.sh", "--list"], cwd=self.repo))
        artifacts = [{"name": "coverage-lines-" + lane, "expired": False}
                     for lane in lanes if lane != "self-apply"]

        def handoff(command, result="", attempt="1", success=True):
            output.write_text("")
            proc = subprocess.run(
                [sys.executable, str(REPOSITORY / "eng/ci/coverage.py"), command],
                cwd=self.repo, input=json.dumps({"artifacts": artifacts}), capture_output=True, text=True,
                env=dict(self.env, GITHUB_OUTPUT=str(output), MERGED_COVERAGE=result, GITHUB_RUN_ATTEMPT=attempt))
            self.assertEqual(success, proc.returncode == 0, proc.stdout + proc.stderr)
            return output.read_text().strip()

        artifacts[0]["expired"] = True
        self.assertEqual("ready=false", handoff("ready"))
        artifacts[0]["expired"] = False
        self.assertEqual("ready=true", handoff("ready"))
        for i, artifact in enumerate(artifacts):
            self.write(f"artifacts/coverage/{artifact['name']}/part/lines.tsv", f"src/Demo/File.cs:1\t{int(i == 0)}\n")
        merge = self.pwsh("Invoke-SharpProofContainer.ps1", "-Command", "coverage-merge", "-MinimumLinePercent", "100")
        self.assertEqual(0, merge.returncode, merge.stdout + merge.stderr)
        expected = (root / "summary.md").read_bytes()
        result = handoff("record").removeprefix("coverage=")
        (root / "summary.md").unlink()
        (root / "uncovered-lines.txt").unlink()
        self.assertEqual("", handoff("verify"))
        self.assertEqual("", handoff("verify", result, attempt="2"))
        self.assertFalse((root / "summary.md").exists())
        self.assertEqual("reused=true", handoff("verify", result))
        self.assertEqual(expected, (root / "summary.md").read_bytes())
        self.assertEqual(b"", (root / "uncovered-lines.txt").read_bytes())

        shard = root / artifacts[0]["name"] / "part/lines.tsv"
        shard.write_text("src/Demo/File.cs:1\t0\n")
        self.assertEqual("", handoff("verify", result))
        (root / "uncovered-lines.txt").write_text("src/Demo/File.cs:1\n")
        handoff("record", success=False)
        shard.write_text("")
        handoff("verify", result, success=False)
        shard.unlink()
        handoff("verify", result, success=False)

    def test_coverage_merge_succeeds_in_fresh_pwsh_strict_mode(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofContainer.ps1")
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write("artifacts/coverage/shard-a/lines.tsv", "src/Demo/File.cs:10\t1\nsrc/Demo/File.cs:11\t0\n")
        self.write("artifacts/coverage/shard-b/lines.tsv", "src/Demo/File.cs:11\t1\n")

        res = self.pwsh("Invoke-SharpProofContainer.ps1", "-Command", "coverage-merge", "-MinimumLinePercent", "100")
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        summary = (self.repo / "artifacts/coverage/summary.md").read_text(encoding="utf-8")
        self.assertIn("| **Total** | 2 | 2 | 100.00 |", summary)

        # Uncovered line below floor fails closed.
        self.write("artifacts/coverage/shard-b/lines.tsv", "src/Demo/File.cs:11\t0\n")
        low = self.pwsh("Invoke-SharpProofContainer.ps1", "-Command", "coverage-merge", "-MinimumLinePercent", "100")
        self.assertNotEqual(0, low.returncode)
        self.assertIn("50.00", low.stdout + low.stderr)


class ModuleVersionIdToolingTests(unittest.TestCase):
    RUNNER = REPOSITORY / "eng/scripts/Invoke-SharpProofModuleVersionId.sh"
    SCRIPT = REPOSITORY / "eng/scripts/Get-SharpProofModuleVersionId.ps1"
    GUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
    SHA_MVID_RE = re.compile(r"^[0-9A-F]{64}:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")

    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="sharpproof-mvid-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.env = os.environ.copy()
        for key in ("HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR"):
            directory = self.root / key.lower()
            directory.mkdir(mode=0o700)
            self.env[key] = str(directory)
        self.env["SHARPPROOF_SECRET_CANARY"] = "super-secret-canary-value-do-not-leak"

    def find_managed_assemblies(self):
        shared_root = Path("/usr/share/dotnet/shared/Microsoft.NETCore.App")
        candidates = sorted(shared_root.glob("10.*/System.Runtime.dll")) + sorted(shared_root.glob("10.*/System.Text.Json.dll"))
        if len(candidates) < 2:
            candidates = sorted(shared_root.glob("*/System.Runtime.dll")) + sorted(shared_root.glob("*/System.Text.Json.dll"))
        self.assertGreaterEqual(len(candidates), 2, "Expected at least two managed runtime assemblies in canonical container.")
        return candidates[0], candidates[1]

    def run_runner(self, *args, timeout=30):
        return subprocess.run(
            ["bash", str(self.RUNNER), *args],
            env=self.env,
            capture_output=True,
            text=True,
            timeout=timeout,
        )

    def assert_process_terminated(self, pid):
        deadline = time.monotonic() + 2.0
        while True:
            try:
                os.waitpid(pid, os.WNOHANG)
            except ChildProcessError:
                pass
            try:
                os.kill(pid, 0)
            except ProcessLookupError:
                return
            if time.monotonic() >= deadline:
                stat = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8") if Path(f"/proc/{pid}/stat").exists() else "missing"
                self.fail(f"Process {pid} was not terminated (stat={stat!r}).")
            time.sleep(0.05)

    def test_normal_single_and_include_sha256_match_exact_formats(self):
        asm_a, _ = self.find_managed_assemblies()
        diag = self.root / "diag-ok.json"
        res_mvid = self.run_runner("--path", str(asm_a), "--timeout-ms", "15000", "--diagnostics-file", str(diag))
        self.assertEqual(0, res_mvid.returncode, res_mvid.stderr)
        mvid = res_mvid.stdout.strip()
        self.assertRegex(mvid, self.GUID_RE)
        parsed_diag = json.loads(diag.read_text(encoding="utf-8"))
        self.assertEqual("ok", parsed_diag["status"])
        self.assertEqual(0, parsed_diag["exitCode"])
        self.assertTrue(parsed_diag["targetExists"])

        res_both = self.run_runner("--path", str(asm_a), "--include-sha256", "--timeout-ms", "15000")
        self.assertEqual(0, res_both.returncode, res_both.stderr)
        combined = res_both.stdout.strip()
        self.assertRegex(combined, self.SHA_MVID_RE)
        sha_hex, mvid_part = combined.split(":", 1)
        expected_sha = hashlib.sha256(asm_a.read_bytes()).hexdigest().upper()
        self.assertEqual(expected_sha, sha_hex)
        self.assertEqual(mvid, mvid_part)
        self.assertNotEqual(sha_hex.lower(), mvid_part)

        # Direct PowerShell script produces the exact same output.
        direct = subprocess.run(
            ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(self.SCRIPT), "-Path", str(asm_a), "-IncludeSha256"],
            env=self.env, capture_output=True, text=True, timeout=30,
        )
        self.assertEqual(0, direct.returncode, direct.stderr)
        self.assertEqual(combined, direct.stdout.strip())

    def test_changed_binary_at_same_path_updates_mvid_and_sha256(self):
        asm_a, asm_b = self.find_managed_assemblies()
        target = self.root / "SharpProof.Attributes.dll"
        shutil.copy2(asm_a, target)
        first = self.run_runner("--path", str(target), "--include-sha256", "--timeout-ms", "15000")
        self.assertEqual(0, first.returncode, first.stderr)
        shutil.copy2(asm_b, target)
        second = self.run_runner("--path", str(target), "--include-sha256", "--timeout-ms", "15000")
        self.assertEqual(0, second.returncode, second.stderr)
        sha_a, mvid_a = first.stdout.strip().split(":", 1)
        sha_b, mvid_b = second.stdout.strip().split(":", 1)
        self.assertNotEqual(sha_a, sha_b)
        self.assertNotEqual(mvid_a, mvid_b)

    def test_parallel_overlapping_invocations_succeed(self):
        asm_a, asm_b = self.find_managed_assemblies()
        targets = [asm_a, asm_b, asm_a, asm_b]
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            futs = [pool.submit(self.run_runner, "--path", str(t), "--include-sha256", "--timeout-ms", "15000") for t in targets]
            results = [f.result() for f in futs]
        for res in results:
            self.assertEqual(0, res.returncode, res.stderr)
            self.assertRegex(res.stdout.strip(), self.SHA_MVID_RE)
        self.assertEqual(results[0].stdout.strip(), results[2].stdout.strip())
        self.assertEqual(results[1].stdout.strip(), results[3].stdout.strip())

    def test_missing_input_fails_clearly_with_diagnostics(self):
        missing = self.root / "does-not-exist.dll"
        diag = self.root / "diag-missing.json"
        res = self.run_runner("--path", str(missing), "--timeout-ms", "15000", "--diagnostics-file", str(diag))
        self.assertNotEqual(0, res.returncode)
        raw_diag = diag.read_text(encoding="utf-8")
        self.assertNotIn("super-secret-canary-value-do-not-leak", raw_diag)
        parsed = json.loads(raw_diag)
        self.assertEqual("child_error", parsed["status"])
        self.assertFalse(parsed["targetExists"])

    def test_invalid_assembly_and_non_metadata_binary_fail_clearly(self):
        bad_file = self.root / "not-a-pe.dll"
        bad_file.write_text("definitely not a portable executable", encoding="utf-8")
        res_bad = self.run_runner("--path", str(bad_file), "--timeout-ms", "15000")
        self.assertNotEqual(0, res_bad.returncode)

        native_bin = Path("/bin/sh")
        res_native = self.run_runner("--path", str(native_bin), "--timeout-ms", "15000")
        self.assertNotEqual(0, res_native.returncode)

    def test_child_error_propagates_exit_code_and_diagnostics(self):
        failing_double = self.root / "fail-double.sh"
        failing_double.write_text("#!/usr/bin/env bash\necho 'simulated child failure' >&2\nexit 42\n", encoding="utf-8")
        failing_double.chmod(0o755)
        diag = self.root / "diag-child-error.json"
        asm_a, _ = self.find_managed_assemblies()
        res = self.run_runner(
            "--path", str(asm_a),
            "--timeout-ms", "5000",
            "--executable", str(failing_double),
            "--diagnostics-file", str(diag),
        )
        self.assertEqual(42, res.returncode)
        self.assertIn("simulated child failure", res.stderr)
        parsed = json.loads(diag.read_text(encoding="utf-8"))
        self.assertEqual("child_error", parsed["status"])
        self.assertEqual(42, parsed["exitCode"])

    def test_deliberate_hanging_double_times_out_cleans_only_own_children_and_allows_next_job(self):
        asm_a, _ = self.find_managed_assemblies()
        grandchild_pid_file = self.root / "grandchild.pid"
        hang_double = self.root / "hang-double.sh"
        hang_double.write_text(
            f"#!/usr/bin/env bash\nsleep 300 &\necho $! > {grandchild_pid_file}\nsleep 300\n",
            encoding="utf-8",
        )
        hang_double.chmod(0o755)
        diag = self.root / "diag-timeout.json"
        sibling = subprocess.Popen(["sleep", "300"])
        self.addCleanup(lambda: (sibling.kill(), sibling.wait()))
        t0 = time.monotonic()
        res = self.run_runner(
            "--path", str(asm_a),
            "--timeout-ms", "500",
            "--executable", str(hang_double),
            "--diagnostics-file", str(diag),
            timeout=15,
        )
        elapsed = time.monotonic() - t0
        self.assertEqual(124, res.returncode, res.stderr)
        self.assertLess(elapsed, 5.0)
        self.assertIn("timed out", res.stderr)
        raw_diag = diag.read_text(encoding="utf-8")
        self.assertNotIn("super-secret-canary-value-do-not-leak", raw_diag)
        parsed = json.loads(raw_diag)
        self.assertEqual("timeout", parsed["status"])
        self.assertEqual(124, parsed["exitCode"])
        self.assertEqual(500, parsed["timeoutMs"])
        self.assertIn("sleep", parsed["processTree"])
        grandchild_pid = int(grandchild_pid_file.read_text(encoding="utf-8").strip())
        self.assert_process_terminated(grandchild_pid)
        self.assertIsNone(sibling.poll(), "Unrelated sibling process must survive timeout cleanup.")

        # Prove the next normal job runs and succeeds immediately.
        followup = self.run_runner("--path", str(asm_a), "--include-sha256", "--timeout-ms", "15000")
        self.assertEqual(0, followup.returncode, followup.stderr)
        self.assertRegex(followup.stdout.strip(), self.SHA_MVID_RE)

    def test_cancellation_sigterm_cleans_only_own_children_and_writes_diagnostics(self):
        asm_a, _ = self.find_managed_assemblies()
        grandchild_pid_file = self.root / "cancel-grandchild.pid"
        ready_file = self.root / "cancel-ready"
        hang_double = self.root / "cancel-double.sh"
        hang_double.write_text(
            f"#!/usr/bin/env bash\nsleep 300 &\necho $! > {grandchild_pid_file}\ntouch {ready_file}\nsleep 300\n",
            encoding="utf-8",
        )
        hang_double.chmod(0o755)
        diag = self.root / "diag-cancel.json"
        sibling = subprocess.Popen(["sleep", "300"])
        self.addCleanup(lambda: (sibling.kill(), sibling.wait()))
        proc = subprocess.Popen(
            [
                "bash", str(self.RUNNER),
                "--path", str(asm_a),
                "--timeout-ms", "30000",
                "--executable", str(hang_double),
                "--diagnostics-file", str(diag),
            ],
            env=self.env,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
        deadline = time.monotonic() + 5.0
        while not ready_file.exists():
            self.assertLess(time.monotonic(), deadline, "Hanging double never signaled ready.")
            time.sleep(0.02)
        proc.send_signal(signal.SIGTERM)
        _, stderr = proc.communicate(timeout=10)
        self.assertEqual(143, proc.returncode, stderr)
        self.assertIn("cancelled by TERM", stderr)
        raw_diag = diag.read_text(encoding="utf-8")
        self.assertNotIn("super-secret-canary-value-do-not-leak", raw_diag)
        parsed = json.loads(raw_diag)
        self.assertEqual("cancelled_TERM", parsed["status"])
        self.assertEqual(143, parsed["exitCode"])
        grandchild_pid = int(grandchild_pid_file.read_text(encoding="utf-8").strip())
        self.assert_process_terminated(grandchild_pid)
        self.assertIsNone(sibling.poll(), "Unrelated sibling process must survive cancellation cleanup.")


class ConcurrencyCoordinatorTests(unittest.TestCase):
    LEASE_EXEC = REPOSITORY / "eng/container/lease-exec.sh"
    CONCURRENCY_MODULE = REPOSITORY / "eng/scripts/SharpProof.Concurrency.psm1"

    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="sharpproof-lease-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.lease_dir = self.root / "leases"
        self.lease_dir.mkdir(mode=0o700)
        self.env = os.environ.copy()
        self.env.pop("GITHUB_ACTIONS", None)
        self.env.pop("SHARPPROOF_MSBUILD_MAX_CPU_COUNT", None)
        self.env.pop("SHARPPROOF_MSBUILD_MAXCPUCOUNT", None)
        self.env.pop("SHARPPROOF_TEST_PROJECT_PARALLELISM", None)
        self.env.pop("SHARPPROOF_SEMANTIC_TEST_PARALLELISM", None)
        self.env["SHARPPROOF_CONCURRENCY_LEASE"] = "1"
        self.env["SHARPPROOF_CONCURRENCY_LEASE_DIR"] = str(self.lease_dir)
        for key in ("HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR"):
            directory = self.root / key.lower()
            directory.mkdir(mode=0o700)
            self.env[key] = str(directory)

    def lease_count(self, kind="job", max_slots=32):
        res = subprocess.run(
            ["bash", str(self.LEASE_EXEC), "--count", "--kind", kind, "--lease-dir", str(self.lease_dir), "--max-slots", str(max_slots)],
            env=self.env, capture_output=True, text=True, timeout=15,
        )
        self.assertEqual(0, res.returncode, res.stderr)
        return int(res.stdout.strip())

    def pwsh_json(self, body, extra_env=None):
        env = dict(self.env)
        if extra_env:
            for k, v in extra_env.items():
                if v is None:
                    env.pop(k, None)
                else:
                    env[k] = v
        script = f"$ErrorActionPreference = 'Stop'\nImport-Module '{self.CONCURRENCY_MODULE}' -Force\n{body}\n"
        res = subprocess.run(
            ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script],
            env=env, capture_output=True, text=True, timeout=30,
        )
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        return json.loads(res.stdout.strip())

    def start_holder(self, ready_file, release_file, kind="job", max_slots=32):
        return subprocess.Popen(
            [
                "bash", str(self.LEASE_EXEC), "--kind", kind, "--lease-dir", str(self.lease_dir), "--max-slots", str(max_slots),
                "--", "bash", "-c",
                f"touch '{ready_file}'; while [ ! -f '{release_file}' ]; do sleep 0.05; done",
            ],
            env=self.env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )

    def wait_file(self, path, timeout=5.0):
        deadline = time.monotonic() + timeout
        while not path.exists():
            self.assertLess(time.monotonic(), deadline, f"Timed out waiting for {path}")
            time.sleep(0.02)

    def test_flock_lease_acquisition_fair_splitting_and_mid_wave_rebalancing(self):
        self.assertEqual(0, self.lease_count())
        holders = []
        releases = []
        try:
            for i in range(4):
                ready = self.root / f"ready-{i}"
                release = self.root / f"release-{i}"
                releases.append(release)
                proc = self.start_holder(ready, release)
                holders.append(proc)
                self.wait_file(ready)
                expected = i + 1
                self.assertEqual(expected, self.lease_count())
                if expected in (1, 2, 4):
                    data = self.pwsh_json(
                        "[pscustomobject]@{"
                        "active=(Get-SharpProofActiveLeaseCount -Kind job);"
                        "eff=(Get-SharpProofEffectiveProcessorCount -VisibleProcessors 28);"
                        "m=(Get-SharpProofDynamicMsBuildMaxCpuCount -VisibleProcessors 28);"
                        "wave=(Get-SharpProofDynamicWaveParallelism -BaseParallelism 28 -VisibleProcessors 28)"
                        "} | ConvertTo-Json -Compress"
                    )
                    self.assertEqual(expected, data["active"])
                    if expected == 1:
                        self.assertEqual(28, data["eff"])
                        self.assertEqual(16, data["m"])
                        self.assertEqual(28, data["wave"])
                    elif expected == 2:
                        self.assertEqual(14, data["eff"])
                        self.assertEqual(14, data["m"])
                        self.assertEqual(14, data["wave"])
                    elif expected == 4:
                        self.assertEqual(7, data["eff"])
                        self.assertEqual(7, data["m"])
                        self.assertEqual(7, data["wave"])

            # Release 2 holders mid-wave and verify scale-up back to 14 immediately.
            releases[2].write_text("go", encoding="utf-8")
            releases[3].write_text("go", encoding="utf-8")
            holders[2].wait(timeout=5)
            holders[3].wait(timeout=5)
            self.assertEqual(2, self.lease_count())
            scaled = self.pwsh_json(
                "[pscustomobject]@{wave=(Get-SharpProofDynamicWaveParallelism -BaseParallelism 28 -VisibleProcessors 28)} | ConvertTo-Json -Compress"
            )
            self.assertEqual(14, scaled["wave"])
        finally:
            for rel in releases:
                rel.write_text("go", encoding="utf-8")
            for proc in holders:
                if proc.poll() is None:
                    proc.kill()
                proc.wait(timeout=5)
        self.assertEqual(0, self.lease_count())

    def test_sigkill_crash_auto_releases_lease_with_zero_stale_locks(self):
        ready = self.root / "crash-ready"
        release = self.root / "crash-never"
        holder = self.start_holder(ready, release)
        try:
            self.wait_file(ready)
            self.assertEqual(1, self.lease_count())
            # Simulate hard crash / OOM kill on the supervisor itself.
            holder.kill()
            holder.wait(timeout=5)
        finally:
            if holder.poll() is None:
                holder.kill()
                holder.wait(timeout=5)
        self.assertEqual(0, self.lease_count(), "SIGKILL must release POSIX flock atomically with zero stale leases.")
        # Immediate follow-up job must acquire slot 0 cleanly.
        res = subprocess.run(
            ["bash", str(self.LEASE_EXEC), "--kind", "job", "--lease-dir", str(self.lease_dir), "--", "bash", "-c", "echo $SHARPPROOF_CONCURRENCY_LEASE_SLOT"],
            env=self.env, capture_output=True, text=True, timeout=15,
        )
        self.assertEqual(0, res.returncode, res.stderr)
        self.assertEqual("0", res.stdout.strip())

    def test_fd_non_inheritance_prevents_background_daemon_lease_leak(self):
        daemon_pid_file = self.root / "daemon.pid"
        res = subprocess.run(
            [
                "bash", str(self.LEASE_EXEC), "--kind", "job", "--lease-dir", str(self.lease_dir), "--",
                "bash", "-c", f"nohup sleep 300 >/dev/null 2>&1 & echo $! > '{daemon_pid_file}'",
            ],
            env=self.env, capture_output=True, text=True, timeout=15,
        )
        self.assertEqual(0, res.returncode, res.stderr)
        daemon_pid = int(daemon_pid_file.read_text(encoding="utf-8").strip())
        self.addCleanup(lambda: os.kill(daemon_pid, signal.SIGKILL) if Path(f"/proc/{daemon_pid}").exists() else None)
        # Background daemon is still alive, yet the lease MUST already be released.
        os.kill(daemon_pid, 0)
        self.assertEqual(0, self.lease_count(), "Background daemon must not inherit lease FD 9.")

        # Verify stdin is preserved across the lease wrapper subshell.
        stdin_res = subprocess.run(
            ["bash", str(self.LEASE_EXEC), "--kind", "job", "--lease-dir", str(self.lease_dir), "--", "cat"],
            input="preserved-stdin-payload\n", env=self.env, capture_output=True, text=True, timeout=15,
        )
        self.assertEqual(0, stdin_res.returncode, stdin_res.stderr)
        self.assertEqual("preserved-stdin-payload\n", stdin_res.stdout)

    def test_restore_slots_cap_concurrent_restores(self):
        r1 = self.root / "rst-ready-1"
        r2 = self.root / "rst-ready-2"
        r3 = self.root / "rst-ready-3"
        rel1 = self.root / "rst-rel-1"
        rel2 = self.root / "rst-rel-2"
        rel3 = self.root / "rst-rel-3"
        p1 = self.start_holder(r1, rel1, kind="restore", max_slots=2)
        p2 = self.start_holder(r2, rel2, kind="restore", max_slots=2)
        p3 = None
        try:
            self.wait_file(r1)
            self.wait_file(r2)
            p3 = self.start_holder(r3, rel3, kind="restore", max_slots=2)
            time.sleep(0.3)
            self.assertEqual(2, self.lease_count(kind="restore", max_slots=2))
            self.assertFalse(r3.exists(), "Third restore must wait while 2 restore slots are occupied.")
            rel1.write_text("go", encoding="utf-8")
            p1.wait(timeout=5)
            self.wait_file(r3)
            self.assertEqual(2, self.lease_count(kind="restore", max_slots=2))
            rel2.write_text("go", encoding="utf-8")
            rel3.write_text("go", encoding="utf-8")
            p2.wait(timeout=5)
            p3.wait(timeout=5)
        finally:
            for rel in (rel1, rel2, rel3):
                rel.write_text("go", encoding="utf-8")
            for p in (p1, p2, p3):
                if p is not None:
                    if p.poll() is None:
                        p.kill()
                    p.wait(timeout=5)
        self.assertEqual(0, self.lease_count(kind="restore", max_slots=2))

    def test_ci_and_opt_out_bypass_coordination_and_nunit_worker_args(self):
        for bypass_env in ({"GITHUB_ACTIONS": "true"}, {"SHARPPROOF_CONCURRENCY_LEASE": "0"}):
            data = self.pwsh_json(
                "$a = Add-SharpProofDynamicMsBuildArguments -Arguments @('build','App.csproj');"
                "[pscustomobject]@{"
                "enabled=(Test-SharpProofConcurrencyCoordinationEnabled);"
                "eff=(Get-SharpProofEffectiveProcessorCount -VisibleProcessors 28);"
                "args=[string[]]@($a)"
                "} | ConvertTo-Json -Compress",
                extra_env=bypass_env,
            )
            self.assertFalse(data["enabled"])
            self.assertEqual(28, data["eff"])
            self.assertEqual(["build", "App.csproj"], data["args"])

        # Verify NUnit worker argument formatting for vstest, test, discovery skip, and idempotency.
        nunit = self.pwsh_json(
            "$v = Add-SharpProofNUnitWorkerArguments -Arguments @('vstest','Foo.dll','/TestCaseFilter:A') -Workers 2;"
            "$d = Add-SharpProofNUnitWorkerArguments -Arguments @('vstest','Foo.dll','/ListFullyQualifiedTests') -Workers 2;"
            "$e = Add-SharpProofNUnitWorkerArguments -Arguments @('test','Foo.csproj','--','NUnit.NumberOfTestWorkers=3') -Workers 1;"
            "[pscustomobject]@{"
            "vstest=[string[]]@($v);"
            "discovery=[string[]]@($d);"
            "existing=[string[]]@($e)"
            "} | ConvertTo-Json -Compress"
        )
        self.assertEqual(["vstest", "Foo.dll", "/TestCaseFilter:A", "--", "NUnit.NumberOfTestWorkers=2"], nunit["vstest"])
        self.assertEqual(["vstest", "Foo.dll", "/ListFullyQualifiedTests"], nunit["discovery"])
        self.assertEqual(["test", "Foo.csproj", "--", "NUnit.NumberOfTestWorkers=3"], nunit["existing"])


def test_names(suite):
    for test in suite:
        if isinstance(test, unittest.TestSuite):
            yield from test_names(test)
        else:
            yield test.id().removeprefix("__main__.")


def run_in_parallel(options):
    """Runs each case in its own interpreter, so one case's waits overlap the others."""
    names = list(test_names(unittest.defaultTestLoader.loadTestsFromModule(sys.modules[__name__])))
    workers = min(len(os.sched_getaffinity(0)), 8)
    started = time.monotonic()
    failed = []

    def run(name):
        return subprocess.run([sys.executable, "-B", __file__, *options, name],
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, check=False)

    with concurrent.futures.ThreadPoolExecutor(workers) as pool:
        futures = {pool.submit(run, name): name for name in names}
        for done, future in enumerate(concurrent.futures.as_completed(futures), 1):
            result = future.result()
            if result.returncode:
                failed.append(futures[future])
                print(result.stdout, end="")
            print(f"{done}/{len(names)} {'FAIL' if result.returncode else 'ok'} {futures[future]} "
                  f"({time.monotonic() - started:.0f}s elapsed)", flush=True)
    print(f"Ran {len(names)} tests on {workers} workers in {time.monotonic() - started:.1f}s; {len(failed)} failed.")
    for name in failed:
        print(f"FAILED: {name}")
    return 1 if failed else 0


if __name__ == "__main__":
    # Named cases run in this process; a whole run fans out.
    if all(argument.startswith("-") for argument in sys.argv[1:]):
        sys.exit(run_in_parallel(sys.argv[1:]))
    unittest.main()
