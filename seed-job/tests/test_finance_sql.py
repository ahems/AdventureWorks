"""Static checks for the Finance schema seed script."""

import pathlib
import re
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
FINANCE_SQL = ROOT / "seed-job/sql/AdventureWorks-Finance-AI.sql"


class FinanceLedgerViewTests(unittest.TestCase):
    def test_culture_keyed_joins_select_one_culture(self):
        # ProductSubcategory and ProductCategory are keyed by (ID, CultureID); joining on the ID
        # alone multiplies every product-linked ledger row once per culture pair.
        sql = FINANCE_SQL.read_text()
        start = sql.index("CREATE OR ALTER VIEW Finance.vCashLedgerDetail")
        view = sql[start:sql.index("\nGO", start)]
        for table, alias in (("ProductSubcategory", "psc"), ("ProductCategory", "pc")):
            join = re.search(rf"JOIN Production\.{table} {alias}\s+ON [^\n]+", view)
            self.assertIsNotNone(join, table)
            self.assertIn(f"RTRIM({alias}.CultureID) = 'en'", join.group(0))


if __name__ == "__main__":
    unittest.main()
