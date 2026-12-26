"""Tooling regressions with real Git/PowerShell and mocked external work.

Run tests/tooling/run.sh on the Docker host with the prepared tooling image.
No .NET build, test campaign, network access, or nested Docker is required.
"""

import fcntl
import importlib.util
import json
import os
from pathlib import Path
import selectors
import shutil
import signal
import subprocess
import sys
import tempfile
import textwrap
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
                    "GITHUB_STEP_SUMMARY"):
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
            import json, os, pathlib, sys, time
            args = sys.argv[1:]
            mounts = [args[i + 1] for i, value in enumerate(args) if value == "--volume"]
            pointers = {}
            for mount in mounts:
                if mount.endswith(":/workspace/SharpProof/.git:ro"):
                    path = mount.rsplit(":", 2)[0]
                    pointers[path] = pathlib.Path(path).read_text()
            with open(os.environ["MOCK_DOCKER_LOG"], "a") as log:
                log.write(json.dumps({"args": args, "pointers": pointers}) + "\n")
            if args[:3] == ["buildx", "imagetools", "inspect"]:
                print("sha256:" + "a" * 64)
            if args[0] == "pull":
                sys.exit(int(os.environ.get("MOCK_PULL_STATUS", "0")))
            if "-TaskGroup" in args and args[args.index("-TaskGroup") + 1] == "Projects":
                reports = pathlib.Path("artifacts/api-coverage")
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

    def test_image_override_reaches_build_lint_and_scan(self):
        self.initialize_git()
        self.env["SHARPPROOF_TOOLING_IMAGE"] = "example.invalid/custom:tested"
        result = self.ci("image", "repository", "self-apply")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [call["args"] for call in self.calls()]
        self.assertTrue(any("--tag" in a and a[a.index("--tag") + 1] == self.env["SHARPPROOF_TOOLING_IMAGE"] for a in calls))
        self.assertTrue(any("canonical_tooling=docker-image://example.invalid/custom:tested" in a for a in calls))
        self.assertTrue(any("docker:example.invalid/custom:tested" in a for a in calls))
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

    def test_lint_image_cache_key_and_payload_context(self):
        self.copy("eng/container/Dockerfile")
        self.copy("eng/lint/Dockerfile")
        self.initialize_git()
        key = self.ci("lint-image-key")
        self.assertEqual(0, key.returncode, key.stdout + key.stderr)
        self.assertRegex(key.stdout.strip(), r"^sharpproof-lint-tools-[0-9a-f]{64}$")

        # Cache miss exports lint-payload to SHARPPROOF_LINT_CACHE and then builds lint from it.
        cache_dir = self.root / "lint-cache"
        miss = self.ci("lint-image", env=dict(self.env, SHARPPROOF_LINT_CACHE=str(cache_dir)))
        self.assertEqual(0, miss.returncode, miss.stdout + miss.stderr)
        calls = [call["args"] for call in self.calls()]
        self.assertEqual(2, len(calls))
        self.assertIn("lint-payload", calls[0])
        self.assertIn(f"type=local,dest={cache_dir}", calls[0])
        self.assertIn("lint", calls[1])
        self.assertIn(f"lint-payload={cache_dir}", calls[1])

        # Populated cache skips the lint-payload export and builds lint directly from the cached context.
        self.log.unlink()
        payload = cache_dir / "payload/lint-payload.tar"
        payload.parent.mkdir(parents=True, exist_ok=True)
        payload.write_bytes(b"mock-tar")
        hit = self.ci("lint-image", env=dict(self.env, SHARPPROOF_LINT_CACHE=str(cache_dir)))
        self.assertEqual(0, hit.returncode, hit.stdout + hit.stderr)
        calls = [call["args"] for call in self.calls()]
        self.assertEqual(1, len(calls))
        self.assertIn("lint", calls[0])
        self.assertIn(f"lint-payload={cache_dir}", calls[0])

    def test_linked_worktree_mounts_metadata_for_all_compose_lanes(self):
        self.initialize_git()
        common = self.repo / ".git"
        linked = self.root / "linked"
        self.git("worktree", "add", "--detach", str(linked), "HEAD")
        self.repo = linked
        result = self.ci("build", "repository", "self-apply", "worker-b", "projects", "fuzz-0")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [call for call in self.calls() if call["args"][:1] == ["compose"] and "run" in call["args"]]
        # The lint run reuses the lint image built from the pulled tooling image.
        lint_runs = [call["args"] for call in calls if call["args"][-1] == "lint"]
        self.assertTrue(lint_runs)
        for args in lint_runs:
            self.assertEqual(["compose", "-f", "compose.yaml", "-f", "eng/ci/compose.prebuilt-lint.yaml", "run"], args[:6])
        commands = [call["args"][call["args"].index("tooling") + 1:]
                    if "tooling" in call["args"] else [call["args"][-1]] for call in calls]
        self.assertEqual({"security", "format-check", "lint", "docs", "layout", "test", "coverage", "self-apply"},
                         {command[0] for command in commands})
        self.assertIn(["security", "-Configuration", "Release", "-IncludeIsolatedCoverage"], commands)
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "Projects"], commands)
        self.assertIn(["coverage", "-CoveragePart", "Semantic", "-TaskGroup", "WorkerB"], commands)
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
            foreach ($partition in 0..3) {
                $filters = @(Get-SharpProofPackagePartitionFilters $cases $partition 4 $seconds)
                $weight = 0
                foreach ($case in $cases) {
                    if ($case.filter -in $filters) {
                        $weight += Get-SharpProofPackageCaseSeconds $seconds $case.method
                    }
                }
                [pscustomobject]@{ filters = $filters; seconds = $weight } | ConvertTo-Json -Compress
            }
        ''')
        result = self.pwsh("estimate.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        parts = [json.loads(line) for line in result.stdout.splitlines()]
        filters = [name for part in parts for name in part["filters"]]
        self.assertEqual(24, len(filters))
        self.assertEqual(24, len(set(filters)))
        # Six serial consumer builds should precede a 30-second worker shard.
        for part in parts:
            self.assertGreater(part["seconds"], 30)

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
            $lookup = Get-SharpProofPackageCaseSeconds $weights 'SharpProof.Package.Test.SampleTests.RenamedMethod' 'SharpProof.Package.Test.SampleTests.CustomCaseName'
            [pscustomobject]@{
                filters = @($cases | ForEach-Object { $_.filter })
                lookup = $lookup
            } | ConvertTo-Json -Compress
        ''')
        result = self.pwsh("check_discovery.ps1")
        self.assertEqual(0, result.returncode, result.stderr)
        data = json.loads(result.stdout)
        self.assertIn(r"FullyQualifiedName=SharpProof.Package.Test.SampleTests.MultiSafe\(0\)", data["filters"])
        self.assertIn(r"FullyQualifiedName=SharpProof.Package.Test.SampleTests.MultiSafe\(1\)", data["filters"])
        self.assertEqual(2, data["filters"].count("FullyQualifiedName~SharpProof.Package.Test.SampleTests.MultiQuoted"))
        self.assertEqual(25, data["lookup"])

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
                out.write_text(
                    "# Summary\n| Total | 10 |\n| Errors | 1 |\n| Unsupported | 1 |\n| Timeouts | 0 |\n| Unknown | 0 |\n"
                    "## Errors\n* [503] <https://raw.githubusercontent.com/example/a.cs> | 503\n",
                    encoding="utf-8",
                )
                sys.exit(2)
            # Second call must retry only the failed transient URL file, not '.'
            retried = pathlib.Path(args[-1]).read_text(encoding="utf-8").strip().splitlines()
            assert retried == ["https://raw.githubusercontent.com/example/a.cs"], retried
            out.write_text("# Summary\n| Total | 1 |\n| Errors | 0 |\n", encoding="utf-8")
            sys.exit(0)
        ''')
        report = self.repo / "artifacts/lint/links.md"
        report.parent.mkdir(parents=True, exist_ok=True)
        result = subprocess.run(["sh", str(self.repo / "eng/scripts/Test-SharpProofLinks.sh"), str(report)],
                                cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=15)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        calls = [json.loads(line) for line in calls_file.read_text().splitlines()]
        self.assertEqual(".", calls[0][-1])
        self.assertNotEqual(".", calls[1][-1])

    def test_package_coverage_forwards_the_requested_filter(self):
        self.powershell_fixture()
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")
        self.write("eng/scripts/Invoke-SharpProofPackageTests.ps1", '''
            param($Configuration, [switch]$Fast, [switch]$NoBuild, $TimeoutSeconds, $TestFilter,
                $PackagePartition, $PackagePartitionCount, $CoverageSettings, $CoverageResultsDirectory)
            $PSBoundParameters | ConvertTo-Json | Set-Content -LiteralPath $env:MOCK_PACKAGE_ARGUMENTS
            [void][IO.Directory]::CreateDirectory($CoverageResultsDirectory)
            $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
            '<coverage><sources><source>' + $root + '</source></sources><packages><package><classes>' +
                '<class filename="src/Subject.cs"><lines><line number="1" hits="1"/></lines></class>' +
                '</classes></package></packages></coverage>' |
                Set-Content (Join-Path $CoverageResultsDirectory 'mock.cobertura.xml')
            $global:LASTEXITCODE = 0
        ''')
        arguments = self.root / "package.json"
        self.env["MOCK_PACKAGE_ARGUMENTS"] = str(arguments)
        result = self.pwsh("Invoke-SharpProofCoverage.ps1", "-Part", "Package", "-TestFilter", "FullyQualifiedName~ChosenFixture")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual("FullyQualifiedName~ChosenFixture", json.loads(arguments.read_text())["TestFilter"])

    def test_coverage_lane_enforces_the_floor_on_the_merged_total(self):
        self.copy("eng/scripts/Invoke-SharpProofCoverage.ps1")
        self.copy("eng/scripts/Resolve-SharpProofContainedPath.ps1")

        def shard(name, first, last):
            self.write(f"artifacts/coverage/{name}/lines.tsv", "".join(
                f"src/Subject/Subject.cs:{line}\t{int(first <= line <= last)}\n" for line in range(1, 201)))

        # Each shard covers about half of the lines; only their union is judged.
        shard("a", 1, 100)
        shard("b", 101, 200)
        result = self.ci("coverage")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("| **Total** | 200 | 200 | 100.00 |", result.stdout)
        # One uncovered line fails the floor, and the run names it.
        shard("b", 101, 199)
        result = self.ci("coverage")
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
                '<coverage><sources><source>' + $root + '</source></sources><packages><package><classes>' +
                    '<class filename="src/Subject/Subject.cs"><lines><line number="2" hits="1"/>' +
                    '<line number="3" hits="0"/></lines></class></classes></package></packages></coverage>' |
                    Set-Content (Join-Path $directory 'mock.cobertura.xml')
            }
            $global:LASTEXITCODE = 0
        ''')
        module = self.repo / "eng/scripts/SharpProof.ContainerExecution.psm1"
        module.write_text(module.read_text().replace("'/unused'", "(Join-Path $PSScriptRoot 'dotnet.ps1')"))
        self.write("src/Subject.Tests/Subject.Tests.csproj", "<Project />")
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


if __name__ == "__main__":
    unittest.main()
