-- =============================================================================
-- AdventureWorks-People.sql
--
-- Demo/AI extension (NOT part of the out-of-the-box AdventureWorks schema).
-- Creates the People schema that backs the admin People (HR) pages and the
-- AI HR Assistant:
--   * People.PayPeriod              biweekly, Monday-aligned pay periods
--   * People.Timecard               one card per employee per work day
--   * People.TimeOffRequest         vacation/sick/unpaid leave requests
--   * People.RosterAssignment       draft/published shift roster
--   * People.EmployeeQualification  station (Production.Location) skill levels
--   * People.StaffingRule           minimum headcount per department/location/shift
--   * People.PayrollRun/PayrollLine payroll runs reconciled to the cash ledger
--   * HumanResources.vEmployeeDirectory  employee directory without personal data
--   * People.vCurrentAssignment     current department/shift per employee
--   * People.vStaffingDemand        open work-order routing hours for the next 14 days
--   * People.usp_DecideTimeOff      approve/reject leave, deducting balances atomically
--   * People.usp_TransferEmployee   move an employee to a new department/shift
--   * People.usp_SeedPeopleData     deterministic demo data relative to the seed time
--
-- Run by seed-database.ps1 (Initialize-PeopleData) AFTER the OOB data load and
-- date shift and AFTER Initialize-FinanceLedger, and BEFORE Change Event
-- Streaming is enabled (People tables are streamed). Every batch is idempotent
-- so the SEED_SKIP_EXISTING path can re-run it safely.
-- Batches are separated by GO lines.
-- =============================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID(N'People') IS NULL
    EXEC (N'CREATE SCHEMA People AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'People.PayPeriod', N'U') IS NULL
CREATE TABLE People.PayPeriod (
    PayPeriodID int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeoplePayPeriod PRIMARY KEY,
    StartDate   date        NOT NULL,
    EndDate     date        NOT NULL,
    Status      varchar(12) NOT NULL CONSTRAINT DF_PeoplePayPeriod_Status DEFAULT ('Open'),
    CONSTRAINT UQ_PeoplePayPeriod_StartDate UNIQUE (StartDate),
    CONSTRAINT CK_PeoplePayPeriod_Status CHECK (Status IN ('Open', 'Locked', 'Reconciled')),
    CONSTRAINT CK_PeoplePayPeriod_Dates CHECK (EndDate >= StartDate)
);
GO

IF OBJECT_ID(N'People.Timecard', N'U') IS NULL
CREATE TABLE People.Timecard (
    TimecardID       bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeopleTimecard PRIMARY KEY,
    BusinessEntityID int           NOT NULL,
    WorkDate         date          NOT NULL,
    ShiftID          tinyint       NOT NULL,
    DepartmentID     smallint      NOT NULL,
    LocationID       smallint      NULL,
    ClockIn          datetime2(0)  NULL,
    ClockOut         datetime2(0)  NULL,
    BreakMinutes     smallint      NOT NULL CONSTRAINT DF_PeopleTimecard_Break DEFAULT (30),
    RegularHours     decimal(5, 2) NOT NULL CONSTRAINT DF_PeopleTimecard_Regular DEFAULT (0),
    OvertimeHours    decimal(5, 2) NOT NULL CONSTRAINT DF_PeopleTimecard_Overtime DEFAULT (0),
    OperationHours   decimal(6, 2) NOT NULL CONSTRAINT DF_PeopleTimecard_Operation DEFAULT (0),
    -- Comma list of MissedPunch, LateArrival, EarlyLeave, NoShow, UnapprovedOvertime, OperationMismatch, RestBreach.
    ExceptionCodes   varchar(200)  NULL,
    Status           varchar(12)   NOT NULL CONSTRAINT DF_PeopleTimecard_Status DEFAULT ('Open'),
    DecidedBy        nvarchar(100) NULL,
    DecidedAt        datetime2(0)  NULL,
    DecisionNote     nvarchar(400) NULL,
    PayPeriodID      int           NOT NULL,
    ModifiedDate     datetime2(3)  NOT NULL CONSTRAINT DF_PeopleTimecard_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UQ_PeopleTimecard_EmployeeDate UNIQUE (BusinessEntityID, WorkDate),
    CONSTRAINT FK_PeopleTimecard_Employee FOREIGN KEY (BusinessEntityID) REFERENCES HumanResources.Employee (BusinessEntityID),
    CONSTRAINT FK_PeopleTimecard_Shift FOREIGN KEY (ShiftID) REFERENCES HumanResources.Shift (ShiftID),
    CONSTRAINT FK_PeopleTimecard_Department FOREIGN KEY (DepartmentID) REFERENCES HumanResources.Department (DepartmentID),
    CONSTRAINT FK_PeopleTimecard_Location FOREIGN KEY (LocationID) REFERENCES Production.Location (LocationID),
    CONSTRAINT FK_PeopleTimecard_PayPeriod FOREIGN KEY (PayPeriodID) REFERENCES People.PayPeriod (PayPeriodID),
    CONSTRAINT CK_PeopleTimecard_Status CHECK (Status IN ('Open', 'Submitted', 'Approved', 'Rejected', 'Corrected')),
    CONSTRAINT CK_PeopleTimecard_Hours CHECK (RegularHours >= 0 AND OvertimeHours >= 0 AND OperationHours >= 0 AND BreakMinutes >= 0),
    CONSTRAINT CK_PeopleTimecard_Clock CHECK (ClockOut IS NULL OR ClockIn IS NULL OR ClockOut > ClockIn)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleTimecard_PayPeriod_Status' AND object_id = OBJECT_ID(N'People.Timecard'))
    CREATE INDEX IX_PeopleTimecard_PayPeriod_Status ON People.Timecard (PayPeriodID, Status)
        INCLUDE (BusinessEntityID, WorkDate, DepartmentID, ExceptionCodes);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleTimecard_WorkDate' AND object_id = OBJECT_ID(N'People.Timecard'))
    CREATE INDEX IX_PeopleTimecard_WorkDate ON People.Timecard (WorkDate)
        INCLUDE (BusinessEntityID, Status, DepartmentID, LocationID, RegularHours, OvertimeHours, OperationHours);
GO

IF OBJECT_ID(N'People.TimeOffRequest', N'U') IS NULL
CREATE TABLE People.TimeOffRequest (
    RequestID        int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeopleTimeOffRequest PRIMARY KEY,
    BusinessEntityID int           NOT NULL,
    Type             varchar(10)   NOT NULL,
    StartDate        date          NOT NULL,
    EndDate          date          NOT NULL,
    Hours            decimal(6, 2) NOT NULL,
    Status           varchar(10)   NOT NULL CONSTRAINT DF_PeopleTimeOffRequest_Status DEFAULT ('Pending'),
    RequestedAt      datetime2(0)  NOT NULL CONSTRAINT DF_PeopleTimeOffRequest_RequestedAt DEFAULT (SYSUTCDATETIME()),
    DecidedBy        nvarchar(100) NULL,
    DecidedAt        datetime2(0)  NULL,
    Note             nvarchar(400) NULL,
    ModifiedDate     datetime2(3)  NOT NULL CONSTRAINT DF_PeopleTimeOffRequest_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_PeopleTimeOffRequest_Employee FOREIGN KEY (BusinessEntityID) REFERENCES HumanResources.Employee (BusinessEntityID),
    CONSTRAINT CK_PeopleTimeOffRequest_Type CHECK (Type IN ('Vacation', 'Sick', 'Unpaid')),
    CONSTRAINT CK_PeopleTimeOffRequest_Status CHECK (Status IN ('Pending', 'Approved', 'Rejected', 'Cancelled')),
    CONSTRAINT CK_PeopleTimeOffRequest_Dates CHECK (EndDate >= StartDate),
    CONSTRAINT CK_PeopleTimeOffRequest_Hours CHECK (Hours > 0)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleTimeOffRequest_Status_Dates' AND object_id = OBJECT_ID(N'People.TimeOffRequest'))
    CREATE INDEX IX_PeopleTimeOffRequest_Status_Dates ON People.TimeOffRequest (Status, StartDate, EndDate)
        INCLUDE (BusinessEntityID, Type, Hours);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleTimeOffRequest_Employee' AND object_id = OBJECT_ID(N'People.TimeOffRequest'))
    CREATE INDEX IX_PeopleTimeOffRequest_Employee ON People.TimeOffRequest (BusinessEntityID, StartDate)
        INCLUDE (EndDate, Status, Type);
GO

IF OBJECT_ID(N'People.RosterAssignment', N'U') IS NULL
CREATE TABLE People.RosterAssignment (
    RosterID         bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeopleRosterAssignment PRIMARY KEY,
    WorkDate         date          NOT NULL,
    ShiftID          tinyint       NOT NULL,
    DepartmentID     smallint      NOT NULL,
    LocationID       smallint      NULL,
    BusinessEntityID int           NOT NULL,
    Status           varchar(10)   NOT NULL CONSTRAINT DF_PeopleRosterAssignment_Status DEFAULT ('Draft'),
    Source           varchar(5)    NOT NULL CONSTRAINT DF_PeopleRosterAssignment_Source DEFAULT ('Human'),
    AgentRunID       nvarchar(64)  NULL,
    ProposalID       nvarchar(64)  NULL,
    CreatedBy        nvarchar(100) NOT NULL,
    CreatedAt        datetime2(0)  NOT NULL CONSTRAINT DF_PeopleRosterAssignment_CreatedAt DEFAULT (SYSUTCDATETIME()),
    PublishedBy      nvarchar(100) NULL,
    PublishedAt      datetime2(0)  NULL,
    ModifiedDate     datetime2(3)  NOT NULL CONSTRAINT DF_PeopleRosterAssignment_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_PeopleRosterAssignment_Employee FOREIGN KEY (BusinessEntityID) REFERENCES HumanResources.Employee (BusinessEntityID),
    CONSTRAINT FK_PeopleRosterAssignment_Shift FOREIGN KEY (ShiftID) REFERENCES HumanResources.Shift (ShiftID),
    CONSTRAINT FK_PeopleRosterAssignment_Department FOREIGN KEY (DepartmentID) REFERENCES HumanResources.Department (DepartmentID),
    CONSTRAINT FK_PeopleRosterAssignment_Location FOREIGN KEY (LocationID) REFERENCES Production.Location (LocationID),
    CONSTRAINT CK_PeopleRosterAssignment_Status CHECK (Status IN ('Draft', 'Published', 'Cancelled')),
    CONSTRAINT CK_PeopleRosterAssignment_Source CHECK (Source IN ('Human', 'AI'))
);
GO

-- One live (non-cancelled) assignment per employee per day; cancelled rows are kept for history.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_PeopleRosterAssignment_EmployeeDate' AND object_id = OBJECT_ID(N'People.RosterAssignment'))
    CREATE UNIQUE INDEX UX_PeopleRosterAssignment_EmployeeDate ON People.RosterAssignment (BusinessEntityID, WorkDate)
        WHERE Status <> 'Cancelled';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleRosterAssignment_WorkDate_Status' AND object_id = OBJECT_ID(N'People.RosterAssignment'))
    CREATE INDEX IX_PeopleRosterAssignment_WorkDate_Status ON People.RosterAssignment (WorkDate, Status)
        INCLUDE (ShiftID, DepartmentID, LocationID, BusinessEntityID, Source, AgentRunID);
GO

IF OBJECT_ID(N'People.EmployeeQualification', N'U') IS NULL
CREATE TABLE People.EmployeeQualification (
    BusinessEntityID int        NOT NULL,
    LocationID       smallint   NOT NULL,
    Level            tinyint    NOT NULL,
    Source           varchar(8) NOT NULL CONSTRAINT DF_PeopleEmployeeQualification_Source DEFAULT ('HR'),
    CONSTRAINT PK_PeopleEmployeeQualification PRIMARY KEY (BusinessEntityID, LocationID),
    CONSTRAINT FK_PeopleEmployeeQualification_Employee FOREIGN KEY (BusinessEntityID) REFERENCES HumanResources.Employee (BusinessEntityID),
    CONSTRAINT FK_PeopleEmployeeQualification_Location FOREIGN KEY (LocationID) REFERENCES Production.Location (LocationID),
    CONSTRAINT CK_PeopleEmployeeQualification_Level CHECK (Level BETWEEN 1 AND 3),
    CONSTRAINT CK_PeopleEmployeeQualification_Source CHECK (Source IN ('Derived', 'HR'))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PeopleEmployeeQualification_Location' AND object_id = OBJECT_ID(N'People.EmployeeQualification'))
    CREATE INDEX IX_PeopleEmployeeQualification_Location ON People.EmployeeQualification (LocationID, Level) INCLUDE (BusinessEntityID);
GO

IF OBJECT_ID(N'People.StaffingRule', N'U') IS NULL
CREATE TABLE People.StaffingRule (
    StaffingRuleID   int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeopleStaffingRule PRIMARY KEY,
    DepartmentID     smallint      NOT NULL,
    LocationID       smallint      NULL,
    ShiftID          tinyint       NOT NULL,
    MinHeadcount     smallint      NOT NULL,
    HoursPerOperator decimal(4, 2) NOT NULL CONSTRAINT DF_PeopleStaffingRule_HoursPerOperator DEFAULT (8),
    -- SQL Server unique constraints treat NULLs as equal: one department-wide rule per shift.
    CONSTRAINT UQ_PeopleStaffingRule_Cell UNIQUE (DepartmentID, LocationID, ShiftID),
    CONSTRAINT FK_PeopleStaffingRule_Department FOREIGN KEY (DepartmentID) REFERENCES HumanResources.Department (DepartmentID),
    CONSTRAINT FK_PeopleStaffingRule_Location FOREIGN KEY (LocationID) REFERENCES Production.Location (LocationID),
    CONSTRAINT FK_PeopleStaffingRule_Shift FOREIGN KEY (ShiftID) REFERENCES HumanResources.Shift (ShiftID),
    CONSTRAINT CK_PeopleStaffingRule_Values CHECK (MinHeadcount >= 0 AND HoursPerOperator > 0)
);
GO

IF OBJECT_ID(N'People.PayrollRun', N'U') IS NULL
CREATE TABLE People.PayrollRun (
    PayrollRunID int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PeoplePayrollRun PRIMARY KEY,
    PayPeriodID  int            NOT NULL,
    Status       varchar(10)    NOT NULL CONSTRAINT DF_PeoplePayrollRun_Status DEFAULT ('Draft'),
    CreatedBy    nvarchar(100)  NOT NULL,
    CreatedAt    datetime2(0)   NOT NULL CONSTRAINT DF_PeoplePayrollRun_CreatedAt DEFAULT (SYSUTCDATETIME()),
    ApprovedBy   nvarchar(100)  NULL,
    ApprovedAt   datetime2(0)   NULL,
    PostedAt     datetime2(0)   NULL,
    TotalAmount  decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollRun_Total DEFAULT (0),
    CONSTRAINT UQ_PeoplePayrollRun_PayPeriod UNIQUE (PayPeriodID),
    CONSTRAINT FK_PeoplePayrollRun_PayPeriod FOREIGN KEY (PayPeriodID) REFERENCES People.PayPeriod (PayPeriodID),
    CONSTRAINT CK_PeoplePayrollRun_Status CHECK (Status IN ('Draft', 'Approved', 'Posted'))
);
GO

IF OBJECT_ID(N'People.PayrollLine', N'U') IS NULL
CREATE TABLE People.PayrollLine (
    PayrollRunID          int            NOT NULL,
    BusinessEntityID      int            NOT NULL,
    SalariedAmount        decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_Salaried DEFAULT (0),
    TimecardHours         decimal(7, 2)  NOT NULL CONSTRAINT DF_PeoplePayrollLine_Hours DEFAULT (0),
    OperationPostedAmount decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_OperationPosted DEFAULT (0),
    IndirectAmount        decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_Indirect DEFAULT (0),
    OvertimePremium       decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_Overtime DEFAULT (0),
    PaidLeaveAmount       decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_PaidLeave DEFAULT (0),
    AmountToPost          decimal(19, 4) NOT NULL CONSTRAINT DF_PeoplePayrollLine_AmountToPost DEFAULT (0),
    CONSTRAINT PK_PeoplePayrollLine PRIMARY KEY (PayrollRunID, BusinessEntityID),
    CONSTRAINT FK_PeoplePayrollLine_Run FOREIGN KEY (PayrollRunID) REFERENCES People.PayrollRun (PayrollRunID),
    CONSTRAINT FK_PeoplePayrollLine_Employee FOREIGN KEY (BusinessEntityID) REFERENCES HumanResources.Employee (BusinessEntityID)
);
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

-- Labour demand per production location and day for the next 14 days (today = UTC date of the
-- query), from OPEN work-order operations (ActualEndDate IS NULL). Each operation contributes the
-- hours of its scheduled window that fall on that day, capped at 24 per day; a zero-length window
-- contributes ActualResourceHrs, else PlannedCost / Location.CostRate, else 1 hour on its start day.
-- Seed-time routings are all historical, so demand comes from work orders the simulator creates.
CREATE OR ALTER VIEW People.vStaffingDemand
AS
WITH days AS (
    SELECT DATEADD(day, n.n, CONVERT(date, SYSUTCDATETIME())) AS WorkDate
    FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12), (13)) n(n)
),
op_day AS (
    SELECT d.WorkDate, wor.LocationID,
           CASE
               WHEN wor.ScheduledEndDate > wor.ScheduledStartDate THEN
                   DATEDIFF(minute,
                       CASE WHEN wor.ScheduledStartDate > CONVERT(datetime, d.WorkDate) THEN wor.ScheduledStartDate ELSE CONVERT(datetime, d.WorkDate) END,
                       CASE WHEN wor.ScheduledEndDate < DATEADD(day, 1, CONVERT(datetime, d.WorkDate)) THEN wor.ScheduledEndDate ELSE DATEADD(day, 1, CONVERT(datetime, d.WorkDate)) END
                   ) / 60.0
               ELSE COALESCE(NULLIF(wor.ActualResourceHrs, 0), wor.PlannedCost / NULLIF(CONVERT(decimal(19, 4), loc.CostRate), 0), 1)
           END AS Hours
    FROM days d
    JOIN Production.WorkOrderRouting wor
      ON wor.ActualEndDate IS NULL
     AND wor.ScheduledStartDate < DATEADD(day, 1, CONVERT(datetime, d.WorkDate))
     AND (wor.ScheduledEndDate > CONVERT(datetime, d.WorkDate)
          OR (wor.ScheduledEndDate = wor.ScheduledStartDate AND CONVERT(date, wor.ScheduledStartDate) = d.WorkDate))
    JOIN Production.Location loc ON loc.LocationID = wor.LocationID
)
SELECT WorkDate, LocationID,
       CONVERT(decimal(9, 2), SUM(CASE WHEN Hours > 24 THEN 24 ELSE Hours END)) AS DemandHours,
       COUNT(*) AS OpenOperations
FROM op_day
WHERE Hours > 0
GROUP BY WorkDate, LocationID;
GO

-- Approves or rejects a pending time-off request. Approval deducts Vacation/Sick hours from
-- HumanResources.Employee in the same transaction (Unpaid deducts nothing) and cancels the
-- employee's conflicting Draft roster rows. Error numbers:
--   51200 balance would breach CK_Employee_VacationHours (>= -40) / CK_Employee_SickLeaveHours (>= 0)
--   51201 invalid input, 51202 request not found, 51203 request is not pending.
CREATE OR ALTER PROCEDURE People.usp_DecideTimeOff
    @RequestID int,
    @Decision  varchar(10),
    @DecidedBy nvarchar(100),
    @Note      nvarchar(400) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @RequestID IS NULL OR @Decision IS NULL OR @Decision NOT IN ('Approved', 'Rejected')
        THROW 51201, 'Decision must be Approved or Rejected for an existing request.', 1;
    IF NULLIF(LTRIM(RTRIM(@DecidedBy)), N'') IS NULL
        THROW 51201, 'DecidedBy is required.', 1;

    BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @employee int, @type varchar(10), @status varchar(10), @start date, @end date, @hours decimal(6, 2);
    SELECT @employee = BusinessEntityID, @type = Type, @status = Status, @start = StartDate, @end = EndDate, @hours = Hours
    FROM People.TimeOffRequest WITH (UPDLOCK, HOLDLOCK)
    WHERE RequestID = @RequestID;

    IF @employee IS NULL THROW 51202, 'Time-off request not found.', 1;
    IF @status <> 'Pending' THROW 51203, 'Time-off request is not pending.', 1;

    IF @Decision = 'Approved' AND @type IN ('Vacation', 'Sick')
    BEGIN
        DECLARE @deduct int = CONVERT(int, CEILING(@hours)), @vacation int, @sick int;
        SELECT @vacation = VacationHours, @sick = SickLeaveHours
        FROM HumanResources.Employee WITH (UPDLOCK, HOLDLOCK)
        WHERE BusinessEntityID = @employee;

        IF (@type = 'Vacation' AND @vacation - @deduct < -40) OR (@type = 'Sick' AND @sick - @deduct < 0)
            THROW 51200, 'Approving this request would exceed the employee''s leave balance.', 1;

        UPDATE HumanResources.Employee
        SET VacationHours = CASE WHEN @type = 'Vacation' THEN VacationHours - @deduct ELSE VacationHours END,
            SickLeaveHours = CASE WHEN @type = 'Sick' THEN SickLeaveHours - @deduct ELSE SickLeaveHours END,
            ModifiedDate = GETDATE()
        WHERE BusinessEntityID = @employee;
    END;

    UPDATE People.TimeOffRequest
    SET Status = @Decision, DecidedBy = @DecidedBy, DecidedAt = SYSUTCDATETIME(),
        Note = COALESCE(@Note, Note), ModifiedDate = SYSUTCDATETIME()
    WHERE RequestID = @RequestID;

    IF @Decision = 'Approved'
        UPDATE People.RosterAssignment
        SET Status = 'Cancelled', ModifiedDate = SYSUTCDATETIME()
        WHERE BusinessEntityID = @employee AND Status = 'Draft' AND WorkDate BETWEEN @start AND @end;

    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT r.RequestID, r.BusinessEntityID, r.Type, r.StartDate, r.EndDate, r.Hours, r.Status, r.RequestedAt,
           r.DecidedBy, r.DecidedAt, r.Note, e.VacationHours, e.SickLeaveHours
    FROM People.TimeOffRequest r
    JOIN HumanResources.Employee e ON e.BusinessEntityID = r.BusinessEntityID
    WHERE r.RequestID = @RequestID;
END;
GO

-- Moves an employee to a new department/shift from @StartDate: closes the open
-- EmployeeDepartmentHistory row (EndDate = @StartDate - 1) and inserts the new open row.
-- Error numbers: 51210 invalid input/unknown employee, department or shift,
--   51211 @StartDate must be after the current assignment's StartDate, 51212 no change.
CREATE OR ALTER PROCEDURE People.usp_TransferEmployee
    @BusinessEntityID int,
    @DepartmentID     smallint,
    @ShiftID          tinyint,
    @StartDate        date,
    @ChangedBy        nvarchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @BusinessEntityID IS NULL OR @DepartmentID IS NULL OR @ShiftID IS NULL OR @StartDate IS NULL
        OR NULLIF(LTRIM(RTRIM(@ChangedBy)), N'') IS NULL
        THROW 51210, 'Employee, department, shift, start date and ChangedBy are required.', 1;
    IF NOT EXISTS (SELECT 1 FROM HumanResources.Employee WHERE BusinessEntityID = @BusinessEntityID AND CurrentFlag = 1)
        THROW 51210, 'Employee not found or not current.', 1;
    IF NOT EXISTS (SELECT 1 FROM HumanResources.Department WHERE DepartmentID = @DepartmentID)
        THROW 51210, 'Department not found.', 1;
    IF NOT EXISTS (SELECT 1 FROM HumanResources.Shift WHERE ShiftID = @ShiftID)
        THROW 51210, 'Shift not found.', 1;

    BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @currentStart date, @currentDepartment smallint, @currentShift tinyint;
    SELECT TOP (1) @currentStart = StartDate, @currentDepartment = DepartmentID, @currentShift = ShiftID
    FROM HumanResources.EmployeeDepartmentHistory WITH (UPDLOCK, HOLDLOCK)
    WHERE BusinessEntityID = @BusinessEntityID AND EndDate IS NULL
    ORDER BY StartDate DESC;

    IF @currentStart IS NOT NULL AND @StartDate <= @currentStart
        THROW 51211, 'The transfer must start after the current assignment started.', 1;
    IF @currentDepartment = @DepartmentID AND @currentShift = @ShiftID
        THROW 51212, 'The employee is already assigned to that department and shift.', 1;

    UPDATE HumanResources.EmployeeDepartmentHistory
    SET EndDate = DATEADD(day, -1, @StartDate), ModifiedDate = GETDATE()
    WHERE BusinessEntityID = @BusinessEntityID AND EndDate IS NULL;

    INSERT INTO HumanResources.EmployeeDepartmentHistory (BusinessEntityID, DepartmentID, ShiftID, StartDate, EndDate, ModifiedDate)
    VALUES (@BusinessEntityID, @DepartmentID, @ShiftID, @StartDate, NULL, GETDATE());

    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT BusinessEntityID, DepartmentID, ShiftID, StartDate
    FROM People.vCurrentAssignment
    WHERE BusinessEntityID = @BusinessEntityID;
END;
GO

-- Deterministic demo data relative to @SeedTime (no RAND/NEWID: every choice is a hash/modulo of
-- BusinessEntityID and the day number). Does nothing when People.Timecard already has rows.
-- Production (dept 7/8) employees get the station WorkforceService.LoadManufacturingEmployeesAsync
-- assigns: current Manufacturing-group employees ordered by DepartmentID, ShiftID, BusinessEntityID,
-- position index % 7 over {10, 20, 30, 40, 45, 50, 60}. Warehouse staff (dept 5) work location 7.
CREATE OR ALTER PROCEDURE People.usp_SeedPeopleData
    @SeedTime datetime2
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @SeedTime IS NULL THROW 51220, 'SeedTime is required.', 1;
    IF EXISTS (SELECT 1 FROM People.Timecard) RETURN;

    DECLARE @today date = CONVERT(date, @SeedTime);
    -- 1900-01-01 was a Monday, so this is independent of SET DATEFIRST.
    DECLARE @weekStart date = DATEADD(day, -(DATEDIFF(day, '19000101', @today) % 7), @today);
    DECLARE @periodAnchor date = '20000103';  -- a Monday; periods are biweekly from here
    DECLARE @periodStart date = DATEADD(day, (DATEDIFF(day, @periodAnchor, @today) / 14) * 14, @periodAnchor);
    -- Early in a pay period the previous one is still under review, so Paula always has Submitted
    -- timecards to approve; it is locked from the third day of the new period.
    DECLARE @reviewFrom date = CASE WHEN DATEDIFF(day, @periodStart, @today) < 3
                                    THEN DATEADD(day, -14, @periodStart) ELSE @periodStart END;
    DECLARE @seedBy nvarchar(100) = N'seed-job';
    DECLARE @hrBy nvarchar(100) = N'paula0@adventure-works.com';

    CREATE TABLE #loc (Pos int NOT NULL PRIMARY KEY, LocationID smallint NOT NULL);
    INSERT INTO #loc VALUES (0, 10), (1, 20), (2, 30), (3, 40), (4, 45), (5, 50), (6, 60);

    CREATE TABLE #staff (
        BusinessEntityID int NOT NULL PRIMARY KEY,
        SalariedFlag bit NOT NULL,
        HireDate date NOT NULL,
        DepartmentID smallint NOT NULL,
        ShiftID tinyint NOT NULL,
        ShiftStartMinutes int NOT NULL,
        HomePos int NULL,
        HomeLocationID smallint NULL);

    INSERT INTO #staff (BusinessEntityID, SalariedFlag, HireDate, DepartmentID, ShiftID, ShiftStartMinutes)
    SELECT e.BusinessEntityID, e.SalariedFlag, e.HireDate, ca.DepartmentID, ca.ShiftID,
           DATEDIFF(minute, CONVERT(time, '00:00'), s.StartTime)
    FROM HumanResources.Employee e
    JOIN People.vCurrentAssignment ca ON ca.BusinessEntityID = e.BusinessEntityID
    JOIN HumanResources.Shift s ON s.ShiftID = ca.ShiftID
    WHERE e.CurrentFlag = 1;

    -- Same row set and ORDER BY as WorkforceService.LoadManufacturingEmployeesAsync.
    WITH mfg AS (
        SELECT e.BusinessEntityID,
               ROW_NUMBER() OVER (ORDER BY edh.DepartmentID, edh.ShiftID, e.BusinessEntityID) - 1 AS idx
        FROM HumanResources.Employee e
        INNER JOIN Person.Person p ON e.BusinessEntityID = p.BusinessEntityID
        INNER JOIN HumanResources.EmployeeDepartmentHistory edh ON e.BusinessEntityID = edh.BusinessEntityID AND edh.EndDate IS NULL
        INNER JOIN HumanResources.Department d ON edh.DepartmentID = d.DepartmentID
        INNER JOIN HumanResources.Shift s ON edh.ShiftID = s.ShiftID
        WHERE e.CurrentFlag = 1 AND d.GroupName = N'Manufacturing'
    ), first_idx AS (
        SELECT BusinessEntityID, MIN(idx) AS idx FROM mfg GROUP BY BusinessEntityID
    )
    UPDATE st
    SET HomePos = fi.idx % 7, HomeLocationID = l.LocationID
    FROM #staff st
    JOIN first_idx fi ON fi.BusinessEntityID = st.BusinessEntityID
    JOIN #loc l ON l.Pos = fi.idx % 7;

    UPDATE #staff SET HomeLocationID = 7 WHERE DepartmentID = 5 AND SalariedFlag = 0;

    BEGIN TRY
    BEGIN TRANSACTION;

    -- Pay periods: the last 6, the current one and the next 2.
    INSERT INTO People.PayPeriod (StartDate, EndDate, Status)
    SELECT DATEADD(day, 14 * v.n, @periodStart), DATEADD(day, 14 * v.n + 13, @periodStart),
           CASE WHEN DATEADD(day, 14 * v.n, @periodStart) < @reviewFrom THEN 'Locked' ELSE 'Open' END
    FROM (VALUES (-6), (-5), (-4), (-3), (-2), (-1), (0), (1), (2)) v(n)
    WHERE NOT EXISTS (SELECT 1 FROM People.PayPeriod pp WHERE pp.StartDate = DATEADD(day, 14 * v.n, @periodStart));

    -- Qualifications: Level 3 at the home station, Level 2 at the next station and (for even IDs)
    -- Level 1 at the previous one. Warehouse operatives are Level 3 at Finished Goods Storage.
    INSERT INTO People.EmployeeQualification (BusinessEntityID, LocationID, Level, Source)
    SELECT q.BusinessEntityID, q.LocationID, q.Level, 'Derived'
    FROM (
        SELECT st.BusinessEntityID, st.HomeLocationID AS LocationID, CONVERT(tinyint, 3) AS Level
        FROM #staff st
        WHERE st.SalariedFlag = 0 AND ((st.DepartmentID = 7 AND st.HomePos IS NOT NULL) OR st.DepartmentID = 5)
        UNION ALL
        SELECT st.BusinessEntityID, l.LocationID, 2
        FROM #staff st JOIN #loc l ON l.Pos = (st.HomePos + 1) % 7
        WHERE st.SalariedFlag = 0 AND st.DepartmentID = 7
        UNION ALL
        SELECT st.BusinessEntityID, l.LocationID, 1
        FROM #staff st JOIN #loc l ON l.Pos = (st.HomePos + 6) % 7
        WHERE st.SalariedFlag = 0 AND st.DepartmentID = 7 AND st.BusinessEntityID % 2 = 0
    ) q
    WHERE NOT EXISTS (SELECT 1 FROM People.EmployeeQualification eq
                      WHERE eq.BusinessEntityID = q.BusinessEntityID AND eq.LocationID = q.LocationID);

    -- Staffing rules: 80% (rounded up, at least 1) of today's hourly headcount per cell.
    INSERT INTO People.StaffingRule (DepartmentID, LocationID, ShiftID, MinHeadcount, HoursPerOperator)
    SELECT c.DepartmentID, c.LocationID, c.ShiftID,
           CONVERT(smallint, CASE WHEN CEILING(c.Headcount * 0.8) < 1 THEN 1 ELSE CEILING(c.Headcount * 0.8) END), 8
    FROM (
        SELECT CONVERT(smallint, 7) AS DepartmentID, l.LocationID, sh.ShiftID,
               (SELECT COUNT(*) FROM #staff st WHERE st.DepartmentID = 7 AND st.SalariedFlag = 0
                    AND st.HomeLocationID = l.LocationID AND st.ShiftID = sh.ShiftID) AS Headcount
        FROM #loc l CROSS JOIN HumanResources.Shift sh
        UNION ALL
        SELECT dep.DepartmentID, CONVERT(smallint, NULL), sh.ShiftID,
               (SELECT COUNT(*) FROM #staff st WHERE st.DepartmentID = dep.DepartmentID AND st.SalariedFlag = 0
                    AND st.ShiftID = sh.ShiftID)
        FROM (VALUES (CONVERT(smallint, 8)), (CONVERT(smallint, 15))) dep(DepartmentID) CROSS JOIN HumanResources.Shift sh
        UNION ALL
        SELECT CONVERT(smallint, 5), CONVERT(smallint, 7), sh.ShiftID,
               (SELECT COUNT(*) FROM #staff st WHERE st.DepartmentID = 5 AND st.SalariedFlag = 0
                    AND st.ShiftID = sh.ShiftID)
        FROM HumanResources.Shift sh
    ) c
    WHERE NOT EXISTS (SELECT 1 FROM People.StaffingRule r
                      WHERE r.DepartmentID = c.DepartmentID AND r.ShiftID = c.ShiftID
                        AND (r.LocationID = c.LocationID OR (r.LocationID IS NULL AND c.LocationID IS NULL)));

    -- Time off: 30 requests over 30 hourly employees (8 Pending: 2 next week, 3 this week against
    -- the published roster, 3 later; 12 Approved; 6 Rejected; 4 Cancelled), Monday-Friday only.
    WITH pick AS (
        SELECT TOP (30) st.BusinessEntityID,
               ROW_NUMBER() OVER (ORDER BY (st.BusinessEntityID * 7919) % 1009, st.BusinessEntityID) AS i
        FROM #staff st
        WHERE st.SalariedFlag = 0 AND st.DepartmentID IN (5, 7, 8, 15) AND st.HireDate <= DATEADD(day, -60, @today)
        ORDER BY (st.BusinessEntityID * 7919) % 1009, st.BusinessEntityID
    ), shaped AS (
        SELECT p.BusinessEntityID, p.i,
               CASE WHEN p.i <= 8 THEN 'Pending' WHEN p.i <= 20 THEN 'Approved' WHEN p.i <= 26 THEN 'Rejected' ELSE 'Cancelled' END AS Status,
               CASE WHEN p.i IN (4, 10, 12) THEN 'Sick' WHEN p.i IN (17, 25) THEN 'Unpaid' ELSE 'Vacation' END AS Type,
               CASE
                   WHEN p.i <= 2 THEN 1
                   WHEN p.i <= 5 THEN 0
                   WHEN p.i <= 8 THEN 2 + p.i % 2
                   WHEN p.i <= 14 THEN -1 - (p.i - 9) % 4
                   WHEN p.i <= 20 THEN 2 + (p.i - 15) % 4
                   WHEN p.i <= 26 THEN CASE WHEN p.i % 2 = 0 THEN -2 ELSE 3 END
                   ELSE CASE WHEN p.i % 2 = 0 THEN -1 ELSE 1 END
               END AS WeekOffset,
               (p.BusinessEntityID + p.i) % 3 AS DayOffset,
               1 + p.BusinessEntityID % 3 AS Days
        FROM pick p
    ), dated AS (
        SELECT s.*, DATEADD(day, 7 * s.WeekOffset + s.DayOffset, @weekStart) AS StartDate,
               DATEADD(day, 7 * s.WeekOffset + s.DayOffset + s.Days - 1, @weekStart) AS EndDate
        FROM shaped s
    ), requested AS (
        SELECT d.*, DATEADD(hour, 9, CONVERT(datetime2(0), DATEADD(day, -(7 + d.i % 5),
                   CASE WHEN d.StartDate < @today THEN d.StartDate ELSE @today END))) AS RequestedAt
        FROM dated d
    )
    INSERT INTO People.TimeOffRequest (BusinessEntityID, Type, StartDate, EndDate, Hours, Status, RequestedAt,
                                       DecidedBy, DecidedAt, Note, ModifiedDate)
    SELECT r.BusinessEntityID, r.Type, r.StartDate, r.EndDate, r.Days * 8, r.Status, r.RequestedAt,
           CASE WHEN r.Status IN ('Approved', 'Rejected') THEN @hrBy WHEN r.Status = 'Cancelled' THEN @seedBy END,
           CASE WHEN r.Status <> 'Pending' THEN DATEADD(day, 1, r.RequestedAt) END,
           CASE r.Status
               WHEN 'Rejected' THEN N'Declined: minimum staffing on that shift.'
               WHEN 'Cancelled' THEN N'Withdrawn by the employee.'
               ELSE CASE r.Type WHEN 'Sick' THEN N'Sick leave.' WHEN 'Unpaid' THEN N'Personal leave (unpaid).' ELSE N'Vacation.' END
           END,
           SYSUTCDATETIME()
    FROM requested r;

    -- Timecards for the previous 28 days (Monday-Friday), skipping approved leave and pre-hire days.
    WITH days AS (
        SELECT DATEADD(day, -n.n, @today) AS WorkDate
        FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12), (13), (14),
                     (15), (16), (17), (18), (19), (20), (21), (22), (23), (24), (25), (26), (27), (28)) n(n)
    ), base AS (
        SELECT st.BusinessEntityID, st.SalariedFlag, st.DepartmentID, st.ShiftID, d.WorkDate,
               CASE WHEN st.DepartmentID IN (5, 7) AND st.SalariedFlag = 0 THEN st.HomeLocationID END AS LocationID,
               DATEADD(minute, CASE WHEN st.SalariedFlag = 1 THEN 480 ELSE st.ShiftStartMinutes END,
                       CONVERT(datetime2(0), d.WorkDate)) AS Starts,
               CONVERT(int, (CONVERT(bigint, st.BusinessEntityID) * 7919
                   + CONVERT(bigint, DATEDIFF(day, '19000101', d.WorkDate)) * 104729
                   + (CONVERT(bigint, st.BusinessEntityID) * DATEDIFF(day, '19000101', d.WorkDate)) % 997) % 1000) AS h,
               pp.PayPeriodID, pp.StartDate AS PeriodStart, pp.EndDate AS PeriodEnd
        FROM #staff st
        CROSS JOIN days d
        JOIN People.PayPeriod pp ON d.WorkDate BETWEEN pp.StartDate AND pp.EndDate
        WHERE DATEDIFF(day, '19000101', d.WorkDate) % 7 < 5
          AND d.WorkDate >= st.HireDate
          AND NOT EXISTS (SELECT 1 FROM People.TimeOffRequest t
                          WHERE t.BusinessEntityID = st.BusinessEntityID AND t.Status = 'Approved'
                            AND d.WorkDate BETWEEN t.StartDate AND t.EndDate)
    ), coded AS (
        SELECT b.*,
               CASE WHEN b.SalariedFlag = 1 THEN NULL
                    WHEN b.h < 6 THEN 'MissedPunch'
                    WHEN b.h < 14 THEN 'LateArrival'
                    WHEN b.h < 20 THEN 'EarlyLeave'
                    WHEN b.h < 24 THEN 'NoShow'
                    WHEN b.h < 28 THEN 'OperationMismatch'
                    WHEN b.h < 31 THEN 'RestBreach'
                    WHEN b.h BETWEEN 400 AND 409 THEN 'UnapprovedOvertime'
               END AS Code,
               CASE WHEN b.SalariedFlag = 0 AND b.h BETWEEN 400 AND 459 THEN 1 + b.h % 3 ELSE 0 END AS OvertimeWhole
        FROM base b
    ), timed AS (
        SELECT c.*,
               CASE c.Code WHEN 'LateArrival' THEN 15 + c.h % 30 ELSE 0 END AS LateMinutes,
               CASE c.Code WHEN 'EarlyLeave' THEN 45 + c.h % 60 ELSE 0 END AS EarlyMinutes,
               CASE WHEN c.PeriodStart < @reviewFrom THEN 1 ELSE 0 END AS Closed
        FROM coded c
    ), hours AS (
        SELECT t.*,
               CASE WHEN t.Code = 'NoShow' THEN NULL
                    WHEN t.Code = 'LateArrival' THEN DATEADD(minute, t.LateMinutes, t.Starts)
                    WHEN t.Code = 'RestBreach' THEN DATEADD(minute, -120, t.Starts)
                    ELSE DATEADD(minute, t.h % 7 - 4, t.Starts) END AS ClockIn,
               CASE WHEN t.Code = 'NoShow' OR (t.Code = 'MissedPunch' AND t.Closed = 0) THEN NULL
                    ELSE DATEADD(minute, 510 - t.EarlyMinutes + 60 * t.OvertimeWhole, t.Starts) END AS ClockOut,
               CONVERT(decimal(5, 2), CASE
                    WHEN t.Code = 'NoShow' OR (t.Code = 'MissedPunch' AND t.Closed = 0) THEN 0
                    ELSE 8 - ROUND((t.LateMinutes + t.EarlyMinutes) / 15.0, 0) * 0.25 END) AS RegularHours,
               CONVERT(decimal(5, 2), CASE WHEN t.Code = 'RestBreach' THEN 2 ELSE t.OvertimeWhole END) AS OvertimeHours
        FROM timed t
    )
    INSERT INTO People.Timecard (BusinessEntityID, WorkDate, ShiftID, DepartmentID, LocationID, ClockIn, ClockOut,
                                 BreakMinutes, RegularHours, OvertimeHours, OperationHours, ExceptionCodes, Status,
                                 DecidedBy, DecidedAt, DecisionNote, PayPeriodID)
    SELECT x.BusinessEntityID, x.WorkDate, x.ShiftID, x.DepartmentID, x.LocationID, x.ClockIn, x.ClockOut,
           CASE WHEN x.Code = 'NoShow' THEN 0 ELSE 30 END,
           x.RegularHours, x.OvertimeHours,
           CONVERT(decimal(6, 2), CASE
               WHEN x.DepartmentID <> 7 OR x.SalariedFlag = 1 THEN 0
               WHEN x.Code = 'OperationMismatch' THEN x.RegularHours + x.OvertimeHours + 2.5
               ELSE ROUND((x.RegularHours + x.OvertimeHours) * (0.70 + (x.h % 20) / 100.0), 2) END),
           x.Code,
           CASE WHEN x.Closed = 0 THEN 'Submitted' WHEN x.Code IS NULL THEN 'Approved' ELSE 'Corrected' END,
           CASE WHEN x.Closed = 1 THEN @hrBy END,
           CASE WHEN x.Closed = 1 THEN
               CASE WHEN DATEADD(hour, 33, CONVERT(datetime2(0), x.PeriodEnd)) < @SeedTime
                    THEN DATEADD(hour, 33, CONVERT(datetime2(0), x.PeriodEnd)) ELSE CONVERT(datetime2(0), @SeedTime) END END,
           CASE WHEN x.Closed = 1 AND x.Code IS NOT NULL THEN N'Reviewed and corrected at period close.' END,
           x.PayPeriodID
    FROM hours x;

    -- Roster: this week (Mon-Sun containing @SeedTime) published Monday-Friday for hourly
    -- production, production control, warehouse and shipping staff on their current shift.
    -- Next week is deliberately left empty so the staffing plan shows gaps.
    INSERT INTO People.RosterAssignment (WorkDate, ShiftID, DepartmentID, LocationID, BusinessEntityID, Status, Source,
                                         CreatedBy, CreatedAt, PublishedBy, PublishedAt)
    SELECT d.WorkDate, st.ShiftID, st.DepartmentID,
           CASE WHEN st.DepartmentID IN (5, 7) THEN st.HomeLocationID END,
           st.BusinessEntityID, 'Published', 'Human',
           @hrBy, DATEADD(hour, -60, CONVERT(datetime2(0), @weekStart)),
           @hrBy, DATEADD(hour, -60, CONVERT(datetime2(0), @weekStart))
    FROM #staff st
    CROSS JOIN (VALUES (0), (1), (2), (3), (4)) n(n)
    CROSS APPLY (SELECT DATEADD(day, n.n, @weekStart) AS WorkDate) d
    WHERE st.SalariedFlag = 0
      AND st.DepartmentID IN (5, 7, 8, 15)
      AND (st.DepartmentID <> 7 OR st.HomeLocationID IS NOT NULL)
      AND d.WorkDate >= st.HireDate
      AND NOT EXISTS (SELECT 1 FROM People.TimeOffRequest t
                      WHERE t.BusinessEntityID = st.BusinessEntityID AND t.Status = 'Approved'
                        AND d.WorkDate BETWEEN t.StartDate AND t.EndDate);

    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO
