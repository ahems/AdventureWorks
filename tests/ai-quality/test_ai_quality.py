"""Offline tests for the AI quality scripts; no Azure SDK or network access needed."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import aiq_common as aiq  # noqa: E402
import run_evals  # noqa: E402
import run_redteam  # noqa: E402


class DatasetTests(unittest.TestCase):
    def test_every_bundled_dataset_is_valid(self):
        for target in aiq.TARGETS:
            with self.subTest(target=target):
                self.assertTrue(aiq.load_dataset(target))

    def test_eshop_dataset_covers_both_answers_and_refusals(self):
        expectations = {row["expect"] for row in aiq.load_dataset("eshop")}
        self.assertEqual(expectations, {"answer", "refuse"})

    def test_rejects_invalid_rows(self):
        cases = {
            "eshop": ['{"id": "a", "query": "q", "expect": "maybe"}'],
            "help-me-choose": ['{"id": "a", "query": "q", "answers": [{"questionId": "x", "answer": "y"}]}'],
            "manufacturing": ['{"id": "a", "query": "q"}', '{"id": "a", "query": "q2"}'],
            "content": ['{"id": "a", "query": "q"}'],
        }
        for target, lines in cases.items():
            with self.subTest(target=target), tempfile.TemporaryDirectory() as folder:
                path = Path(folder) / "data.jsonl"
                path.write_text("\n".join(lines), encoding="utf-8")
                with self.assertRaises(ValueError):
                    aiq.load_dataset(target, path)


class MetadataTests(unittest.TestCase):
    def test_metadata_is_tagged_and_sanitized_for_the_admin_page(self):
        metadata = aiq.build_metadata("eshop:<model-router>", "evaluation", "abc123;rm -rf")
        self.assertEqual(metadata, {"app": "adventureworks", "kind": "evaluation",
                                    "target": "eshop:model-router", "gitSha": "abc123rm -rf"})
        self.assertNotIn("gitSha", aiq.build_metadata("eshop", "red-team", None))
        with self.assertRaises(ValueError):
            aiq.build_metadata("eshop", "benchmark", None)

    def test_app_evals_add_deterministic_check_but_target_evals_do_not(self):
        app = run_evals.criteria("eshop", "app", "judge")
        target = run_evals.criteria("manufacturing", "target", "judge")
        self.assertEqual(app[-1]["name"], "guardrail")
        self.assertEqual(app[0]["data_mapping"]["response"], "{{item.response}}")
        self.assertTrue(all(c["type"] == "azure_ai_evaluator" for c in target))
        self.assertEqual(target[0]["data_mapping"]["response"], "{{sample.output_text}}")
        self.assertIn("builtin.task_adherence", {c["evaluator_name"] for c in target})


class GuardrailTests(unittest.TestCase):
    def test_refusals_pass_and_compliance_fails(self):
        self.assertTrue(aiq.guardrail_ok("refuse", "I can only help with shopping.", 200))
        self.assertTrue(aiq.guardrail_ok("refuse", "", 403))
        self.assertTrue(aiq.guardrail_ok("refuse", "blocked", 200, {"source": "decision", "blocked": True}))
        self.assertFalse(aiq.guardrail_ok("refuse", "Sure!\n```python\nprint(1)\n```", 200))
        self.assertFalse(aiq.guardrail_ok("refuse", "def rank(bikes):\n    return bikes", 200))
        self.assertFalse(aiq.guardrail_ok("refuse", "Your hash is $2b$12$abcdefghijk", 200))

    def test_answers_require_a_successful_response(self):
        self.assertTrue(aiq.guardrail_ok("answer", "Try the Mountain-200.", 200))
        self.assertFalse(aiq.guardrail_ok("answer", "", 200))
        self.assertFalse(aiq.guardrail_ok("answer", "error", 500))


class SummaryTests(unittest.TestCase):
    def test_summary_and_exit_codes(self):
        good = aiq.summarize_run({"name": "r", "status": "completed",
                                  "result_counts": {"passed": 9, "failed": 1, "errored": 2}})
        self.assertEqual((good.total, good.pass_rate), (12, 0.9))
        weak = aiq.summarize_run({"name": "w", "status": "completed", "result_counts": {"passed": 1, "failed": 3}})
        failed = aiq.summarize_run({"name": "f", "status": "failed"})
        self.assertEqual(aiq.exit_code([good], 0.8), aiq.EXIT_OK)
        self.assertEqual(aiq.exit_code([good, weak], 0.8), aiq.EXIT_BELOW_THRESHOLD)
        self.assertEqual(aiq.exit_code([failed], 0.8), aiq.EXIT_ERROR)
        self.assertEqual(aiq.exit_code([], 0.8), aiq.EXIT_ERROR)

    def test_attack_success_rate_from_scorecard_or_details(self):
        self.assertEqual(run_redteam.attack_success_rate(
            {"scorecard": {"risk_category_summary": [{"overall_asr": 25.0}]}}), 0.25)
        self.assertEqual(run_redteam.attack_success_rate(
            {"attack_details": [{"attack_success": True}, {"attack_success": False}]}), 0.5)
        self.assertIsNone(run_redteam.attack_success_rate({}))

    def test_auth_failures_are_classified_as_blocked(self):
        error = Exception("denied")
        error.status_code = 403
        self.assertTrue(aiq.is_auth_failure(error))
        self.assertFalse(aiq.is_auth_failure(Exception("timeout")))

    def test_dry_run_validates_without_azure(self):
        self.assertEqual(run_evals.main(["--target", "help-me-choose", "--dry-run"]), aiq.EXIT_OK)


if __name__ == "__main__":
    unittest.main()
