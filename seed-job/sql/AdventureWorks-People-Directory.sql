-- =============================================================================
-- AdventureWorks-People-Directory.sql
--
-- Demo/HR extension: the People schema and the PII-free employee directory
-- that DAB exposes as the Employee entity:
--   * HumanResources.vEmployeeDirectory  employee directory without personal data
--   * People.vCurrentAssignment          current department/shift per employee
--
-- DAB validates every entity source at startup and azd deploys it while the
-- seed job is still loading data, so seed-database.ps1 runs this script
-- (Initialize-EmployeeDirectory) straight after the base schema is created.
-- Initialize-PeopleData runs it again before AdventureWorks-People.sql.
-- Every batch is idempotent. Batches are separated by GO lines.
-- =============================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID(N'People') IS NULL
    EXEC (N'CREATE SCHEMA People AUTHORIZATION dbo;');
GO

-- Current department/shift per employee: the open EmployeeDepartmentHistory row (latest if several).
CREATE OR ALTER VIEW People.vCurrentAssignment
AS
SELECT BusinessEntityID, DepartmentID, ShiftID, StartDate
FROM (
    SELECT edh.BusinessEntityID, edh.DepartmentID, edh.ShiftID, edh.StartDate,
           ROW_NUMBER() OVER (PARTITION BY edh.BusinessEntityID ORDER BY edh.StartDate DESC, edh.DepartmentID, edh.ShiftID) AS rn
    FROM HumanResources.EmployeeDepartmentHistory edh
    WHERE edh.EndDate IS NULL
) current_rows
WHERE rn = 1;
GO

-- Directory view with NO personal data: never add NationalIDNumber, BirthDate, MaritalStatus,
-- Gender, LoginID, pay or leave balances here (HumanResources.vEmployee is the hr-admin-only view).
CREATE OR ALTER VIEW HumanResources.vEmployeeDirectory
AS
SELECT e.BusinessEntityID,
       p.FirstName,
       p.LastName,
       LTRIM(CONCAT(p.FirstName, N' ', p.LastName)) AS FullName,
       e.JobTitle,
       ca.DepartmentID,
       d.Name AS Department,
       d.GroupName,
       ca.ShiftID,
       s.Name AS Shift,
       e.HireDate,
       e.SalariedFlag,
       e.CurrentFlag,
       CONVERT(smallint, COALESCE(e.OrganizationLevel, CASE WHEN e.OrganizationNode IS NULL AND e.JobTitle = N'Chief Executive Officer' THEN 0 END)) AS OrganizationLevel,
       COALESCE(mgr.BusinessEntityID, ceo.BusinessEntityID) AS ManagerID,
       em.EmailAddress
FROM HumanResources.Employee e
JOIN Person.Person p ON p.BusinessEntityID = e.BusinessEntityID
LEFT JOIN People.vCurrentAssignment ca ON ca.BusinessEntityID = e.BusinessEntityID
LEFT JOIN HumanResources.Department d ON d.DepartmentID = ca.DepartmentID
LEFT JOIN HumanResources.Shift s ON s.ShiftID = ca.ShiftID
OUTER APPLY (
    SELECT TOP (1) m.BusinessEntityID
    FROM HumanResources.Employee m
    WHERE e.OrganizationNode IS NOT NULL AND e.OrganizationNode.GetLevel() > 0
      AND m.OrganizationNode = e.OrganizationNode.GetAncestor(1)
    ORDER BY m.BusinessEntityID
) mgr
-- The seed loads the CEO's root node (0x) as NULL, so first-level employees fall back to the CEO.
OUTER APPLY (
    SELECT TOP (1) c.BusinessEntityID
    FROM HumanResources.Employee c
    WHERE e.OrganizationNode IS NOT NULL AND e.OrganizationNode.GetLevel() = 1 AND mgr.BusinessEntityID IS NULL
      AND (c.OrganizationNode = hierarchyid::GetRoot()
           OR (c.OrganizationNode IS NULL AND c.JobTitle = N'Chief Executive Officer'))
    ORDER BY c.BusinessEntityID
) ceo
OUTER APPLY (
    SELECT TOP (1) ea.EmailAddress
    FROM Person.EmailAddress ea
    WHERE ea.BusinessEntityID = e.BusinessEntityID
    ORDER BY CASE WHEN ea.EmailAddress LIKE N'%@adventure-works.com' THEN 0 ELSE 1 END, ea.EmailAddressID
) em;
GO
