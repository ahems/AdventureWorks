"""Static checks for the People (HR) schema seed script and its seed-job wiring."""

import json
import pathlib
import re
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
PEOPLE_SQL = ROOT / "seed-job/sql/AdventureWorks-People.sql"
DIRECTORY_SQL = ROOT / "seed-job/sql/AdventureWorks-People-Directory.sql"
DAB_CONFIG = ROOT / "api/dab-config.json"
SEED_SCRIPT = ROOT / "seed-job/seed-database.ps1"
CES_SQL = ROOT / "seed-job/sql/change-event-streaming.sql"

TABLES = (
    "PayPeriod", "Timecard", "TimeOffRequest", "RosterAssignment",
    "EmployeeQualification", "StaffingRule", "PayrollRun", "PayrollLine",
)
VIEWS = ("People.vCurrentAssignment", "HumanResources.vEmployeeDirectory", "People.vStaffingDemand")
PROCEDURES = ("People.usp_DecideTimeOff", "People.usp_TransferEmployee", "People.usp_SeedPeopleData")


def batch(sql, header):
    start = sql.index(header)
    end = sql.find("\nGO", start)
    return sql[start:] if end < 0 else sql[start:end]


class PeopleSchemaTests(unittest.TestCase):
    def setUp(self):
        self.sql = PEOPLE_SQL.read_text(encoding="utf-8") + DIRECTORY_SQL.read_text(encoding="utf-8")

    def test_tables_are_created_idempotently(self):
        for table in TABLES:
            self.assertRegex(
                self.sql,
                rf"IF OBJECT_ID\(N?'People\.{table}', N?'U'\) IS NULL\s+(BEGIN\s+)?CREATE TABLE People\.{table} \(",
                table,
            )
        self.assertEqual(len(re.findall(r"CREATE TABLE People\.", self.sql)), len(TABLES))
        self.assertRegex(self.sql, r"IF SCHEMA_ID\(N?'People'\) IS NULL")
        for index in re.findall(r"CREATE (?:UNIQUE )?(?:NONCLUSTERED )?INDEX (\w+)", self.sql):
            self.assertIn(f"'{index}'", self.sql, f"{index} has an existence guard")

    def test_views_and_procedures_use_create_or_alter(self):
        for view in VIEWS:
            self.assertIn(f"CREATE OR ALTER VIEW {view}", self.sql)
        for procedure in PROCEDURES:
            self.assertIn(f"CREATE OR ALTER PROCEDURE {procedure}", self.sql)
        self.assertNotRegex(self.sql, r"CREATE (VIEW|PROCEDURE) ")

    def test_seed_procedure_is_deterministic_and_idempotent(self):
        seed = batch(self.sql, "CREATE OR ALTER PROCEDURE People.usp_SeedPeopleData")
        self.assertNotRegex(seed, r"(?i)\b(RAND|NEWID|CRYPT_GEN_RANDOM|CHECKSUM)\s*\(")
        self.assertRegex(seed, r"IF EXISTS \(SELECT 1 FROM People\.Timecard\) RETURN;")
        # Same row order as WorkforceService.LoadManufacturingEmployeesAsync, index % 7.
        self.assertIn("ORDER BY edh.DepartmentID, edh.ShiftID, e.BusinessEntityID", seed)
        self.assertIn("% 7", seed)

    def test_employee_directory_excludes_personal_data(self):
        view = batch(self.sql, "CREATE OR ALTER VIEW HumanResources.vEmployeeDirectory")
        for column in ("NationalIDNumber", "BirthDate", "MaritalStatus", "Gender", "LoginID",
                       "VacationHours", "SickLeaveHours", "Rate"):
            self.assertNotRegex(view, rf"\b{column}\b", column)
        self.assertIn("GetAncestor(1)", view)

    def test_time_off_decision_respects_leave_balance_check(self):
        decide = batch(self.sql, "CREATE OR ALTER PROCEDURE People.usp_DecideTimeOff")
        self.assertIn("THROW 51200", decide)
        self.assertIn("-40", decide)
        self.assertIn("'Draft'", decide)


class PeopleSeedWiringTests(unittest.TestCase):
    def test_people_data_is_initialized_before_change_event_streaming(self):
        seed = SEED_SCRIPT.read_text(encoding="utf-8")
        self.assertIn("function Initialize-PeopleData", seed)
        self.assertIn("sql/AdventureWorks-People.sql", seed)
        calls = [m.start() for m in re.finditer(r"^\s*Initialize-PeopleData -Connection \$conn", seed, re.M)]
        ledgers = [m.start() for m in re.finditer(r"^\s*Initialize-FinanceLedger -Connection \$conn", seed, re.M)]
        streams = [m.start() for m in re.finditer(r"^\s*Initialize-ChangeEventStreaming -Connection", seed, re.M)]
        # Realtime-only, SEED_SKIP_EXISTING and full-seed paths.
        self.assertEqual(len(calls), 3)
        self.assertEqual(len(calls), len(ledgers))
        for ledger, call in zip(ledgers, calls):
            self.assertLess(ledger, call)
            self.assertLess(call, min(s for s in streams if s > ledger))

    def test_employee_directory_exists_before_dab_is_deployed(self):
        # azd deploys DAB while the seed is still loading data; DAB will not start if the
        # Employee entity's view is missing, so the full seed creates it with the base schema.
        seed = SEED_SCRIPT.read_text(encoding="utf-8")
        self.assertIn(
            "HumanResources.vEmployeeDirectory",
            json.loads(DAB_CONFIG.read_text(encoding="utf-8"))["entities"]["Employee"]["source"]["object"],
        )
        self.assertIn("CREATE OR ALTER VIEW HumanResources.vEmployeeDirectory", DIRECTORY_SQL.read_text(encoding="utf-8"))
        self.assertNotIn("VIEW HumanResources.vEmployeeDirectory", PEOPLE_SQL.read_text(encoding="utf-8"))
        schema_ready = seed.index('Write-Log "  ✓ Schema is up to date and ready for use"')
        early = seed.index("Initialize-EmployeeDirectory -Connection $conn", schema_ready)
        self.assertLess(early, seed.index("Applying AI schema enhancements", schema_ready))
        people = seed.index("function Initialize-PeopleData")
        self.assertIn("Initialize-EmployeeDirectory -Connection $Connection", seed[people:seed.index("$sql =", people)])

    def test_people_tables_are_streamed(self):
        ces = CES_SQL.read_text(encoding="utf-8")
        for table in ("People.Timecard", "People.TimeOffRequest", "People.RosterAssignment",
                      "HumanResources.EmployeeDepartmentHistory", "HumanResources.EmployeePayHistory"):
            self.assertIn(f"('{table}')", ces)


if __name__ == "__main__":
    unittest.main()
