"""Verify CSV load configs leave CHECK-constrained AI-schema columns to their DB defaults."""

import pathlib
import re
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
SEED = (ROOT / "seed-job/seed-database.ps1").read_text(encoding="utf-8")
AI_SQL = (ROOT / "seed-job/sql/AdventureWorks-AI.sql").read_text(encoding="utf-8")


def constrained_added_columns(table):
    """Columns added to `table` by AdventureWorks-AI.sql with a default and CHECK constraint."""
    pattern = re.compile(
        r"ALTER TABLE \[" + re.escape(table).replace(r"\.", r"\]\.\[") + r"\]\s+ADD\s+(.*?);",
        re.S | re.I)
    columns = set()
    for body in pattern.findall(AI_SQL):
        for name, definition in re.findall(r"\[(\w+)\]\s+([^,\[]*(?:\[[^\]]*\][^,\[]*)*)", body):
            if re.search(r"\bDEFAULT\b", definition, re.I) and re.search(r"\bCHECK\b", definition, re.I):
                columns.add(name)
    return columns


class SeedCsvDefaultColumnTests(unittest.TestCase):
    def test_product_review_loads_default_moderation_columns(self):
        constrained = constrained_added_columns("Production.ProductReview")
        self.assertIn("ModerationStatus", constrained)
        configs = re.findall(r"@\{ Table='Production\.ProductReview'; File='([^']+)'[^\n]*", SEED)
        self.assertGreaterEqual(len(configs), 2)
        for line in re.findall(r"@\{ Table='Production\.ProductReview'; [^\n]*", SEED):
            match = re.search(r"DefaultColumns=@\(([^)]*)\)", line)
            self.assertIsNotNone(match, line)
            defaults = set(re.findall(r"'(\w+)'", match.group(1)))
            for column in sorted(constrained | {"ModerationConfidence", "ModerationReason"}):
                self.assertIn(column, defaults, f"{column} must use its DB default in: {line[:90]}")


if __name__ == "__main__":
    unittest.main()
