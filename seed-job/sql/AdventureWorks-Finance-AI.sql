-- =============================================================================
-- AdventureWorks-Finance-AI.sql
--
-- Demo/AI extension (NOT part of the out-of-the-box AdventureWorks schema).
-- Creates the Finance schema that backs the admin Finance pages and the
-- AI Finance Manager:
--   * Finance.Account            running cash balance per currency
--   * Finance.CashLedger         every simulated cash movement, idempotent by ReferenceId
--   * Finance.StoreAccountStatus B2B store credit holds (AI Finance Manager action)
--   * Finance.vCashLedgerDetail  ledger joined to readable dimension names
--   * Finance.usp_PostCashEntry  atomic, idempotent post + balance update
--   * Finance.usp_SeedOpeningBalance  deterministic opening balance
--
-- Run by seed-database.ps1 (Initialize-FinanceLedger) AFTER the OOB data load
-- and date shift, and BEFORE Change Event Streaming is enabled. Every batch is
-- idempotent so the SEED_SKIP_EXISTING path can re-run it safely.
-- Batches are separated by GO lines.
-- =============================================================================
IF SCHEMA_ID(N'Finance') IS NULL
    EXEC (N'CREATE SCHEMA Finance AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'Finance.Account', N'U') IS NULL
CREATE TABLE Finance.Account (
    CurrencyCode   nchar(3)       NOT NULL CONSTRAINT PK_FinanceAccount PRIMARY KEY,
    CurrencyName   nvarchar(50)   NOT NULL,
    Balance        decimal(19, 4) NOT NULL CONSTRAINT DF_FinanceAccount_Balance DEFAULT (0),
    OpeningBalance decimal(19, 4) NOT NULL CONSTRAINT DF_FinanceAccount_Opening DEFAULT (0),
    ModifiedDate   datetime2(3)   NOT NULL CONSTRAINT DF_FinanceAccount_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_FinanceAccount_Currency FOREIGN KEY (CurrencyCode) REFERENCES Sales.Currency (CurrencyCode)
);
GO

IF OBJECT_ID(N'Finance.CashLedger', N'U') IS NULL
CREATE TABLE Finance.CashLedger (
    LedgerEntryID   bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_FinanceCashLedger PRIMARY KEY,
    -- Business idempotency key: one row per real-world cash event (e.g. PO-123, SO-456).
    ReferenceId     nvarchar(100)  NOT NULL,
    OccurredAt      datetime2(3)   NOT NULL CONSTRAINT DF_FinanceCashLedger_OccurredAt DEFAULT (SYSUTCDATETIME()),
    CurrencyCode    nchar(3)       NOT NULL,
    AmountLocal     decimal(19, 4) NOT NULL,
    -- Sales.CurrencyRate convention: foreign units per 1 USD (USD = 1).
    FxRateToUsd     decimal(19, 8) NOT NULL,
    AmountUsd       decimal(19, 4) NOT NULL,
    BalanceAfter    decimal(19, 4) NOT NULL,
    Category        varchar(30)    NOT NULL,
    TransactionType varchar(20)    NOT NULL,
    SourceType      varchar(30)    NOT NULL,
    Description     nvarchar(400)  NOT NULL,
    Channel         varchar(3)     NULL,
    VendorID        int            NULL,
    ProductID       int            NULL,
    SalesOrderID    int            NULL,
    PurchaseOrderID int            NULL,
    WorkOrderID     int            NULL,
    StoreID         int            NULL,
    TerritoryID     int            NULL,
    LocationID      smallint       NULL,
    EmployeeID      int            NULL,
    CONSTRAINT UQ_FinanceCashLedger_ReferenceId UNIQUE (ReferenceId),
    CONSTRAINT FK_FinanceCashLedger_Account FOREIGN KEY (CurrencyCode) REFERENCES Finance.Account (CurrencyCode),
    CONSTRAINT CK_FinanceCashLedger_Category CHECK (Category IN (
        'Opening', 'Revenue', 'Procurement', 'ProcurementRefund', 'ManufacturingOverhead',
        'Payroll', 'Scrap', 'WarehouseDamage', 'Adjustment')),
    CONSTRAINT CK_FinanceCashLedger_Channel CHECK (Channel IS NULL OR Channel IN ('B2C', 'B2B')),
    CONSTRAINT CK_FinanceCashLedger_Amount CHECK (AmountLocal <> 0)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_FinanceCashLedger_OccurredAt' AND object_id = OBJECT_ID(N'Finance.CashLedger'))
    CREATE INDEX IX_FinanceCashLedger_OccurredAt ON Finance.CashLedger (OccurredAt DESC) INCLUDE (Category, AmountUsd);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_FinanceCashLedger_Category' AND object_id = OBJECT_ID(N'Finance.CashLedger'))
    CREATE INDEX IX_FinanceCashLedger_Category ON Finance.CashLedger (Category, OccurredAt) INCLUDE (AmountUsd, VendorID, ProductID, EmployeeID, LocationID);
GO

IF OBJECT_ID(N'Finance.StoreAccountStatus', N'U') IS NULL
CREATE TABLE Finance.StoreAccountStatus (
    StoreID      int            NOT NULL CONSTRAINT PK_FinanceStoreAccountStatus PRIMARY KEY,
    CreditHold   bit            NOT NULL,
    Reason       nvarchar(400)  NOT NULL,
    ProposalID   uniqueidentifier NULL,
    ModifiedBy   nvarchar(100)  NOT NULL,
    ModifiedDate datetime2(3)   NOT NULL CONSTRAINT DF_FinanceStoreAccountStatus_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_FinanceStoreAccountStatus_Store FOREIGN KEY (StoreID) REFERENCES Sales.Store (BusinessEntityID)
);
GO

CREATE OR ALTER VIEW Finance.vCashLedgerDetail
AS
SELECT l.LedgerEntryID, l.ReferenceId, l.OccurredAt, l.CurrencyCode, l.AmountLocal, l.FxRateToUsd,
       l.AmountUsd, l.BalanceAfter, l.Category, l.TransactionType, l.SourceType, l.Description, l.Channel,
       l.VendorID, v.Name AS VendorName,
       l.ProductID, p.Name AS ProductName,
       psc.ProductSubcategoryID, psc.Name AS SubcategoryName,
       pc.ProductCategoryID, pc.Name AS CategoryName,
       l.SalesOrderID, l.PurchaseOrderID, l.WorkOrderID,
       l.StoreID, s.Name AS StoreName,
       l.TerritoryID, st.Name AS TerritoryName, st.[Group] AS TerritoryGroup,
       l.LocationID, loc.Name AS LocationName,
       l.EmployeeID, LTRIM(CONCAT(per.FirstName, N' ', per.LastName)) AS EmployeeName,
       dept.Name AS DepartmentName
FROM Finance.CashLedger l
LEFT JOIN Purchasing.Vendor v            ON v.BusinessEntityID = l.VendorID
LEFT JOIN Production.Product p           ON p.ProductID = l.ProductID
-- Subcategory/category rows exist once per CultureID; join only the English row.
LEFT JOIN Production.ProductSubcategory psc ON psc.ProductSubcategoryID = p.ProductSubcategoryID AND RTRIM(psc.CultureID) = 'en'
LEFT JOIN Production.ProductCategory pc  ON pc.ProductCategoryID = psc.ProductCategoryID AND RTRIM(pc.CultureID) = 'en'
LEFT JOIN Sales.Store s                  ON s.BusinessEntityID = l.StoreID
LEFT JOIN Sales.SalesTerritory st        ON st.TerritoryID = l.TerritoryID
LEFT JOIN Production.Location loc        ON loc.LocationID = l.LocationID
LEFT JOIN Person.Person per              ON per.BusinessEntityID = l.EmployeeID
OUTER APPLY (
    SELECT TOP (1) d.Name
    FROM HumanResources.EmployeeDepartmentHistory edh
    JOIN HumanResources.Department d ON d.DepartmentID = edh.DepartmentID
    WHERE edh.BusinessEntityID = l.EmployeeID AND edh.EndDate IS NULL
    ORDER BY edh.StartDate DESC
) dept;
GO

-- Posts one cash movement atomically. Re-posting an existing ReferenceId is a
-- no-op that returns the original row (@Inserted = 0), which makes every
-- simulator posting safe under at-least-once queue/event delivery.
CREATE OR ALTER PROCEDURE Finance.usp_PostCashEntry
    @ReferenceId     nvarchar(100),
    @CurrencyCode    nchar(3),
    @AmountLocal     decimal(19, 4),
    @Category        varchar(30),
    @TransactionType varchar(20),
    @SourceType      varchar(30),
    @Description     nvarchar(400),
    @Channel         varchar(3) = NULL,
    @VendorID        int = NULL,
    @ProductID       int = NULL,
    @SalesOrderID    int = NULL,
    @PurchaseOrderID int = NULL,
    @WorkOrderID     int = NULL,
    @StoreID         int = NULL,
    @TerritoryID     int = NULL,
    @LocationID      smallint = NULL,
    @EmployeeID      int = NULL,
    @Inserted        bit = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET @CurrencyCode = UPPER(@CurrencyCode);
    SET @Inserted = 0;

    IF @AmountLocal = 0 THROW 51100, 'Cash ledger amount must be non-zero.', 1;
    IF NULLIF(LTRIM(@ReferenceId), N'') IS NULL THROW 51101, 'Cash ledger reference is required.', 1;

    DECLARE @rate decimal(19, 8) = 1;
    IF @CurrencyCode <> N'USD'
    BEGIN
        SELECT TOP (1) @rate = AverageRate
        FROM Sales.CurrencyRate
        WHERE FromCurrencyCode = N'USD' AND ToCurrencyCode = @CurrencyCode
        ORDER BY CurrencyRateDate DESC;
        IF @rate IS NULL OR @rate = 0 THROW 51102, 'No USD exchange rate exists for the currency.', 1;
    END;

    -- Derive drill-down dimensions from the source document so callers only pass its ID.
    IF @SalesOrderID IS NOT NULL
        SELECT @TerritoryID = COALESCE(@TerritoryID, soh.TerritoryID),
               @StoreID = COALESCE(@StoreID, c.StoreID),
               @Channel = COALESCE(@Channel, CASE WHEN c.StoreID IS NULL THEN 'B2C' ELSE 'B2B' END)
        FROM Sales.SalesOrderHeader soh
        JOIN Sales.Customer c ON c.CustomerID = soh.CustomerID
        WHERE soh.SalesOrderID = @SalesOrderID;
    IF @PurchaseOrderID IS NOT NULL AND @VendorID IS NULL
        SELECT @VendorID = VendorID FROM Purchasing.PurchaseOrderHeader WHERE PurchaseOrderID = @PurchaseOrderID;
    IF @WorkOrderID IS NOT NULL AND @ProductID IS NULL
        SELECT @ProductID = ProductID FROM Production.WorkOrder WHERE WorkOrderID = @WorkOrderID;

    BEGIN TRY
    BEGIN TRANSACTION;

    IF NOT EXISTS (SELECT 1 FROM Finance.CashLedger WITH (UPDLOCK, HOLDLOCK) WHERE ReferenceId = @ReferenceId)
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM Finance.Account WITH (UPDLOCK, HOLDLOCK) WHERE CurrencyCode = @CurrencyCode)
        BEGIN
            INSERT INTO Finance.Account (CurrencyCode, CurrencyName)
            SELECT CurrencyCode, Name FROM Sales.Currency WHERE CurrencyCode = @CurrencyCode;
            IF @@ROWCOUNT = 0 THROW 51103, 'Currency is not listed in Sales.Currency.', 1;
        END;

        DECLARE @balance TABLE (Balance decimal(19, 4));
        UPDATE Finance.Account
        SET Balance = Balance + @AmountLocal, ModifiedDate = SYSUTCDATETIME()
        OUTPUT inserted.Balance INTO @balance
        WHERE CurrencyCode = @CurrencyCode;

        INSERT INTO Finance.CashLedger (
            ReferenceId, CurrencyCode, AmountLocal, FxRateToUsd, AmountUsd, BalanceAfter, Category,
            TransactionType, SourceType, Description, Channel, VendorID, ProductID, SalesOrderID,
            PurchaseOrderID, WorkOrderID, StoreID, TerritoryID, LocationID, EmployeeID)
        SELECT @ReferenceId, @CurrencyCode, @AmountLocal, @rate, ROUND(@AmountLocal / @rate, 4), b.Balance, @Category,
               @TransactionType, @SourceType, LEFT(@Description, 400), @Channel, @VendorID, @ProductID, @SalesOrderID,
               @PurchaseOrderID, @WorkOrderID, @StoreID, @TerritoryID, @LocationID, @EmployeeID
        FROM @balance b;

        SET @Inserted = 1;
    END;

    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT LedgerEntryID, ReferenceId, OccurredAt, CurrencyCode, AmountLocal, AmountUsd, BalanceAfter,
           Category, TransactionType, Description
    FROM Finance.CashLedger
    WHERE ReferenceId = @ReferenceId;
END;
GO

-- Opening cash = lifetime gross profit on historical finished-goods sales (excluding
-- rejected/cancelled orders). Runs once, after the OOB sales data is loaded, so the
-- result is deterministic instead of depending on when the first simulator posts.
CREATE OR ALTER PROCEDURE Finance.usp_SeedOpeningBalance
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF EXISTS (SELECT 1 FROM Finance.CashLedger WHERE ReferenceId = N'OPENING-USD') RETURN;

    DECLARE @opening decimal(19, 4) = (
        SELECT ISNULL(SUM(sod.LineTotal - p.StandardCost * sod.OrderQty), 0)
        FROM Sales.SalesOrderDetail sod
        JOIN Sales.SalesOrderHeader soh ON soh.SalesOrderID = sod.SalesOrderID
        JOIN Production.Product p ON p.ProductID = sod.ProductID
        WHERE soh.Status NOT IN (4, 6) AND p.FinishedGoodsFlag = 1);

    IF @opening <= 0 THROW 51104, 'Historical sales are not loaded; refusing to seed a zero opening balance.', 1;

    EXEC Finance.usp_PostCashEntry
        @ReferenceId = N'OPENING-USD', @CurrencyCode = N'USD', @AmountLocal = @opening,
        @Category = 'Opening', @TransactionType = 'initial', @SourceType = 'Opening',
        @Description = N'Opening balance: lifetime gross profit on historical finished-goods sales';

    UPDATE Finance.Account SET OpeningBalance = @opening WHERE CurrencyCode = N'USD';
END;
GO
