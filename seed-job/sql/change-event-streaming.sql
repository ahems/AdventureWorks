-- Azure SQL Change Event Streaming (preview): stream committed DML on the realtime-notification
-- tables to Event Hubs, where the Functions DatabaseChanges trigger turns them into Web PubSub
-- cache-invalidation signals and runs post-checkout processing for Sales.SalesOrderHeader inserts.
-- CES streams only changes made after a table is enabled, so seeded orders are never processed.
-- Idempotent; must run outside an explicit transaction.
-- Parameters: @destinationLocation = N'<namespace>.servicebus.windows.net:9093/<hub>'.
SET NOCOUNT ON;

IF @destinationLocation IS NULL
    OR @destinationLocation NOT LIKE N'%.servicebus.windows.net:9093/%'
    OR @destinationLocation LIKE N'%[^a-zA-Z0-9.:/_-]%'
    THROW 51030, 'Invalid Change Event Streaming destination location.', 1;

-- The master key only protects the scoped credential; Azure SQL also encrypts it with the service
-- master key, so the random password is never stored or needed again.
IF NOT EXISTS (SELECT 1 FROM sys.symmetric_keys WHERE name = N'##MS_DatabaseMasterKey##')
BEGIN
    DECLARE @password nvarchar(128) = CONVERT(nvarchar(128), CRYPT_GEN_RANDOM(32), 2) + N'aA1!';
    DECLARE @createKey nvarchar(max) = N'CREATE MASTER KEY ENCRYPTION BY PASSWORD = ' + QUOTENAME(@password, '''') + N';';
    EXEC sp_executesql @createKey;
END;

-- 'Managed Identity' resolves to the logical server's primary identity (the runtime UAI), which
-- holds Azure Event Hubs Data Sender on the destination hub.
IF NOT EXISTS (SELECT 1 FROM sys.database_scoped_credentials WHERE name = N'SqlChangesEventHubCredential')
    EXEC (N'CREATE DATABASE SCOPED CREDENTIAL SqlChangesEventHubCredential WITH IDENTITY = ''Managed Identity'';');

IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_event_stream_enabled = 1)
    EXEC sys.sp_enable_event_stream;

DECLARE @tables TABLE (name nvarchar(256) NOT NULL PRIMARY KEY);
INSERT INTO @tables VALUES
    ('Sales.SalesOrderHeader'), ('Sales.ShoppingCartItem'), ('Sales.SalesOrderDetail'),
    ('Production.WorkOrder'), ('Production.WorkOrderRouting'), ('Production.ProductInventory'),
    ('Production.Location'), ('Production.BillOfMaterials'), ('Production.Product'),
    ('Production.ProductCostHistory'), ('Production.ProductListPriceHistory'), ('Production.ProductModel'),
    ('Production.TransactionHistory'), ('Production.TransactionHistoryArchive'),
    ('Purchasing.Vendor'), ('Purchasing.ProductVendor'),
    ('Purchasing.PurchaseOrderHeader'), ('Purchasing.PurchaseOrderDetail'),
    ('Production.ProductReview'), ('Production.ProductReviewReply'),
    ('Sales.SpecialOffer'), ('Sales.SpecialOfferProduct'), ('Sales.CurrencyRate'),
    ('Finance.Account'),
    ('People.Timecard'), ('People.TimeOffRequest'), ('People.RosterAssignment'),
    ('HumanResources.EmployeeDepartmentHistory'), ('HumanResources.EmployeePayHistory');

IF EXISTS (SELECT 1 FROM @tables WHERE OBJECT_ID(name, 'U') IS NULL)
    THROW 51031, 'A Change Event Streaming source table is missing.', 1;
IF EXISTS (SELECT 1 FROM @tables t WHERE NOT EXISTS (
    SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(t.name) AND i.is_primary_key = 1))
    THROW 51032, 'Change Event Streaming source tables require a primary key.', 1;

-- A table can belong to only one stream group, so any streamed source table means the group exists.
IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE is_replicated = 1 AND object_id IN (SELECT OBJECT_ID(name) FROM @tables))
BEGIN
    BEGIN TRY
        EXEC sys.sp_create_event_stream_group
            @stream_group_name = N'RealtimeNotifications',
            @destination_type = N'AzureEventHubs',
            @destination_location = @destinationLocation,
            @destination_credential = SqlChangesEventHubCredential,
            @max_message_size_kb = 1024,
            @partition_key_scheme = N'Table';
    END TRY
    BEGIN CATCH
        -- Re-run after a partial setup: the group exists but no table was added yet.
        IF ERROR_MESSAGE() NOT LIKE N'%exist%'
            THROW;
    END CATCH;
END;

DECLARE @table nvarchar(256);
DECLARE stream_tables CURSOR LOCAL FAST_FORWARD FOR
    SELECT t.name FROM @tables t
    JOIN sys.tables st ON st.object_id = OBJECT_ID(t.name)
    WHERE st.is_replicated = 0;
OPEN stream_tables;
FETCH NEXT FROM stream_tables INTO @table;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_add_object_to_event_stream_group N'RealtimeNotifications', @table;
    FETCH NEXT FROM stream_tables INTO @table;
END;
CLOSE stream_tables;
DEALLOCATE stream_tables;

IF EXISTS (SELECT 1 FROM @tables t JOIN sys.tables st ON st.object_id = OBJECT_ID(t.name) WHERE st.is_replicated = 0)
    THROW 51033, 'Change Event Streaming did not enable every realtime notification table.', 1;
