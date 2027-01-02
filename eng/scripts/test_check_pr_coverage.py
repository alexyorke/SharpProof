#!/usr/bin/env python3
"""Unit tests for eng/scripts/check-pr-coverage.py."""

import importlib.util
import pathlib
import subprocess
import sys
import tempfile
import unittest

SCRIPT_PATH = pathlib.Path(__file__).with_name("check-pr-coverage.py")
SPEC = importlib.util.spec_from_file_location("check_pr_coverage", SCRIPT_PATH)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class CheckPrCoverageTests(unittest.TestCase):
    def run_cli(self, body: str, numstat: str) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = pathlib.Path(tmp)
            body_file = tmp_path / "body.md"
            numstat_file = tmp_path / "numstat.txt"
            body_file.write_text(body, encoding="utf-8")
            numstat_file.write_text(numstat, encoding="utf-8")
            return subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT_PATH),
                    "--body-file",
                    str(body_file),
                    "--numstat-file",
                    str(numstat_file),
                ],
                capture_output=True,
                text=True,
                check=False,
            )

    def test_is_test_path_matches_hm_checks_only(self) -> None:
        self.assertTrue(MODULE.is_test_path("tests/sample/test.cs"))
        self.assertTrue(MODULE.is_test_path("src/SharpProof.Worker.Tests/FooTests.cs"))
        self.assertTrue(MODULE.is_test_path("src/SharpProof.HmInference/ResourceChecks.cs"))
        self.assertFalse(MODULE.is_test_path("src/SharpProof.HmInference/ResourceAnalyzer.cs"))
        self.assertFalse(MODULE.is_test_path("src/SharpProof.HmInference/Sub/ResourceChecks.cs"))
        self.assertFalse(MODULE.is_test_path("src/SharpProof.Other/ResourceChecks.cs"))

    def test_hm_checks_passes_with_soundness_fix_and_added_lines(self) -> None:
        result = self.run_cli(
            "| Change class | soundness-fix |\n| Declarations newly exact | 0 |\n",
            "5\t0\tsrc/SharpProof.HmInference/ResourceChecks.cs\n2\t1\tsrc/SharpProof.HmInference/Inference.cs\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
        self.assertIn("PASS: soundness/bug-fix exemption", result.stdout)

    def test_hm_checks_passes_with_bug_fix_and_added_lines(self) -> None:
        result = self.run_cli(
            "| Change class | bug-fix |\n",
            "3\t0\tsrc/SharpProof.HmInference/ResourceChecks.cs\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
        self.assertIn("PASS: soundness/bug-fix exemption", result.stdout)

    def test_hm_checks_fails_without_change_class_tag(self) -> None:
        result = self.run_cli(
            "| Declarations newly exact | 0 |\n",
            "5\t0\tsrc/SharpProof.HmInference/ResourceChecks.cs\n",
        )
        self.assertEqual(result.returncode, 1, result.stderr + result.stdout)
        self.assertIn("FAIL:", result.stderr)

    def test_hm_checks_fails_without_tests_added(self) -> None:
        result = self.run_cli(
            "| Change class | soundness-fix |\n| Declarations newly exact | 0 |\n",
            "0\t1\tsrc/SharpProof.HmInference/ResourceChecks.cs\n4\t0\tsrc/SharpProof.HmInference/Inference.cs\n",
        )
        self.assertEqual(result.returncode, 1, result.stderr + result.stdout)
        self.assertIn("FAIL:", result.stderr)

    def test_non_checks_hm_file_still_fails_with_tag(self) -> None:
        result = self.run_cli(
            "| Change class | soundness-fix |\n| Declarations newly exact | 0 |\n",
            "4\t0\tsrc/SharpProof.HmInference/ResourceAnalyzer.cs\n",
        )
        self.assertEqual(result.returncode, 1, result.stderr + result.stdout)
        self.assertIn("FAIL:", result.stderr)

    def test_perf_class_passes_with_tests_added(self) -> None:
        result = self.run_cli(
            "| Change class | perf |\n| Declarations newly exact | 0 |\n",
            "17\t3\tsrc/SharpProof.BuildTasks/RunVerifier.cs\n251\t5\tsrc/SharpProof.Package.IntegrationTests/BuildTaskTests.cs\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
        self.assertIn("PASS: soundness/bug-fix exemption", result.stdout)

    def test_perf_class_fails_without_tests_added(self) -> None:
        result = self.run_cli(
            "| Change class | perf |\n| Declarations newly exact | 0 |\n",
            "17\t3\tsrc/SharpProof.BuildTasks/RunVerifier.cs\n",
        )
        self.assertEqual(result.returncode, 1, result.stderr + result.stdout)
        self.assertIn("FAIL:", result.stderr)

    def test_src_tests_only_passes_without_gained(self) -> None:
        result = self.run_cli(
            "| Declarations newly exact | 0 |\n",
            "3\t1\tsrc/SharpProof.Tool.Tests/ProcessCoverageTests.cs\n1\t0\tsrc/SharpProof.DeveloperExperience.Tests/NUnitExportCoverageTests.cs\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
        self.assertIn("PASS: test-only exemption", result.stdout)

    def test_prod_src_and_src_tests_still_fails_without_gained_or_exemption(self) -> None:
        result = self.run_cli(
            "| Declarations newly exact | 0 |\n",
            "2\t0\tsrc/SharpProof.Tool/ToolProcess.cs\n5\t0\tsrc/SharpProof.Tool.Tests/ProcessCoverageTests.cs\n",
        )
        self.assertEqual(result.returncode, 1, result.stderr + result.stdout)
        self.assertIn("FAIL:", result.stderr)


if __name__ == "__main__":
    unittest.main()
