"""Exercise the production selection predicates with disposable SQLite fixtures.

Only TOP/NEWID syntax is adapted; Azure smoke tests must also execute
the original T-SQL through the deployed grant.
"""

import pathlib
import random
import re
import sqlite3
import unittest


class RandomDemoSelectionTests(unittest.TestCase):
    def setUp(self):
        source = (
            pathlib.Path(__file__).resolve().parents[2]
            / "api-mcp/AdventureWorks/Auth/SqlUserDirectory.cs"
        ).read_text()
        self.sql = re.search(
            r'"""\s*(WITH CanonicalCustomers AS .*?)\s*"""',
            source, re.DOTALL,
        ).group(1)
        self.sql = self.sql.replace("SELECT TOP (1) p.BusinessEntityID", "SELECT p.BusinessEntityID", 1)
        self.sql += " LIMIT 1"
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        rng = random.Random(42)
        self.db.create_function("NEWID", 0, rng.random)
        self.db.executescript("""
            ATTACH DATABASE ':memory:' AS Person;
            ATTACH DATABASE ':memory:' AS Sales;
            ATTACH DATABASE ':memory:' AS HumanResources;
            CREATE TABLE Person.Person (BusinessEntityID INTEGER, PersonType TEXT);
            CREATE TABLE Person.EmailAddress (BusinessEntityID INTEGER, EmailAddressID INTEGER, EmailAddress TEXT);
            CREATE TABLE Person.BusinessEntityAddress (BusinessEntityID INTEGER, AddressID INTEGER);
            CREATE TABLE Person.Address (AddressID INTEGER, StateProvinceID INTEGER);
            CREATE TABLE Person.StateProvince (StateProvinceID INTEGER, CountryRegionCode TEXT);
            CREATE TABLE Sales.Customer (CustomerID INTEGER, PersonID INTEGER);
            CREATE TABLE Sales.SalesOrderHeader (CustomerID INTEGER);
            CREATE TABLE HumanResources.Employee (BusinessEntityID INTEGER);
            INSERT INTO Person.StateProvince VALUES (1, 'US'), (2, 'FR');
        """)

    def consumer(self, beid, country=None, orders=0, person_type="IN"):
        self.db.execute("INSERT INTO Person.Person VALUES (?, ?)", (beid, person_type))
        self.db.execute("INSERT INTO Person.EmailAddress VALUES (?, ?, ?)", (beid, beid, f"{beid}@example.invalid"))
        self.db.execute("INSERT INTO Sales.Customer VALUES (?, ?)", (beid, beid))
        self.db.executemany("INSERT INTO Sales.SalesOrderHeader VALUES (?)", [(beid,)] * orders)
        if country is not None:
            self.db.execute("INSERT INTO Person.BusinessEntityAddress VALUES (?, ?)", (beid, beid))
            self.db.execute("INSERT INTO Person.Address VALUES (?, ?)", (beid, country))

    def pick(self, country="US"):
        row = self.db.execute(self.sql, {"CountryCode": country}).fetchone()
        return row[0] if row else None

    def test_falls_back_in_locale_first_order_then_reports_empty(self):
        self.consumer(1, country=1, orders=1)
        self.consumer(2, country=1)
        self.consumer(3, country=2, orders=1)
        self.consumer(4)
        for expected in (1, 2, 3, 4):
            self.assertEqual(expected, self.pick())
            self.db.execute("DELETE FROM Person.Person WHERE BusinessEntityID = ?", (expected,))
        self.assertIsNone(self.pick())

    def test_uses_canonical_customer_and_any_matching_address(self):
        self.consumer(1, country=1)
        self.consumer(2, country=2, orders=1)
        self.db.execute("INSERT INTO Sales.Customer VALUES (99, 1)")
        self.db.execute("INSERT INTO Sales.SalesOrderHeader VALUES (99)")
        self.db.execute("INSERT INTO Person.BusinessEntityAddress VALUES (2, 20)")
        self.db.execute("INSERT INTO Person.Address VALUES (20, 1)")
        self.assertEqual(2, self.pick())

    def test_excludes_internal_ambiguous_and_incomplete_accounts(self):
        for beid, person_type in enumerate(("EM", "SC", "VC", "GC", "SP", "IN", "IN", "IN", "IN"), 1):
            self.consumer(beid, country=1, orders=1, person_type=person_type)
        self.db.execute("INSERT INTO HumanResources.Employee VALUES (6)")
        self.db.execute("DELETE FROM Sales.Customer WHERE PersonID = 7")
        self.db.execute("UPDATE Person.EmailAddress SET EmailAddress = ' ' WHERE BusinessEntityID = 8")
        self.db.execute("INSERT INTO Person.EmailAddress VALUES (10, 10, '9@example.invalid')")
        self.assertIsNone(self.pick())

    def test_multiple_addresses_and_orders_do_not_multiply_candidates(self):
        self.consumer(1, country=1, orders=200)
        self.consumer(2, country=1, orders=1)
        self.db.executemany("INSERT INTO Person.BusinessEntityAddress VALUES (1, 1)", [()] * 100)
        results = [self.pick() for _ in range(100)]
        self.assertEqual({1, 2}, set(results))
        self.assertGreater(results.count(2), 25)
        self.assertLess(results.count(2), 75)

    def test_multiple_usable_emails_do_not_multiply_candidates(self):
        self.consumer(1, country=1, orders=1)
        self.consumer(2, country=1, orders=1)
        self.db.executemany(
            "INSERT INTO Person.EmailAddress VALUES (1, ?, ?)",
            [(email_id, f"extra{email_id}@example.invalid") for email_id in range(10, 110)],
        )
        results = [self.pick() for _ in range(100)]
        self.assertGreater(results.count(2), 25)
        self.assertLess(results.count(2), 75)

    def test_duplicate_email_does_not_exclude_a_person_with_another_unique_email(self):
        self.consumer(1, country=1, orders=1)
        self.db.execute("INSERT INTO Person.EmailAddress VALUES (2, 2, '1@example.invalid')")
        self.db.execute("INSERT INTO Person.EmailAddress VALUES (1, 3, 'unique@example.invalid')")
        self.assertEqual(1, self.pick())

    def test_larger_unindexed_population_does_not_repeat_scans_per_person(self):
        for beid in range(1, 4001):
            self.consumer(beid, country=1 if beid % 2 else 2, orders=4)

        # Bound VM work, not wall time; the former correlated predicates exceed this budget.
        steps = 0

        def over_budget():
            nonlocal steps
            steps += 1
            return steps > 2000

        self.db.set_progress_handler(over_budget, 1000)
        try:
            selected = self.pick()
        finally:
            self.db.set_progress_handler(None, 0)
        self.assertIsNotNone(selected)
        self.assertEqual(1, selected % 2)


if __name__ == "__main__":
    unittest.main()
