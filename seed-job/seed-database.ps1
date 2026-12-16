# Database Seeding Script for Container App Job
# Uses Managed Identity for authentication (configured in infrastructure)

param([switch] $ManufacturingOverlaysOnly, [switch] $VerifyOnly, [switch] $RealtimeNotificationsOnly, [switch] $GuestCartsOnly)

if ($GuestCartsOnly -and ($ManufacturingOverlaysOnly -or $VerifyOnly -or $RealtimeNotificationsOnly)) {
    [Console]::Error.WriteLine('-GuestCartsOnly cannot be combined with other migration modes.')
    exit 1
}

if ($RealtimeNotificationsOnly -and ($ManufacturingOverlaysOnly -or $VerifyOnly)) {
    [Console]::Error.WriteLine('-RealtimeNotificationsOnly cannot be combined with overlay modes.')
    exit 1
}

if ($VerifyOnly -and -not $ManufacturingOverlaysOnly) {
    [Console]::Error.WriteLine('-VerifyOnly requires -ManufacturingOverlaysOnly; refusing to run the full seed.')
    exit 1
}

# Script version = short hash of this file (so logs reflect exact script that ran)
try {
    $ScriptVersion = (Get-FileHash -Path $PSCommandPath -Algorithm SHA256).Hash.Substring(0, 8)
} catch {
    $ScriptVersion = 'unknown'
}

# CRITICAL: Setup error handling FIRST before anything else
$ErrorActionPreference = 'Continue'  # Don't stop on errors initially
$ProgressPreference = 'SilentlyContinue'

# Setup logging to volume mount - do this FIRST
$logDir = "/logs"
$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logFile = "$logDir/seed-$timestamp.log"

# Function to write to both console and log file
function Write-Log {
    param([string]$Message)
    $timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    $logMessage = "[$timestamp] $Message"
    Write-Output $logMessage
    try {
        Add-Content -Path $script:logFile -Value $logMessage -ErrorAction Stop
    } catch {
        Write-Output "WARNING: Could not write to log file: $_"
    }
}

# Global error handler
trap {
    if (Get-Command Send-SeedLifecycleEvent -ErrorAction SilentlyContinue) {
        $null = Send-SeedLifecycleEvent -Phase failed -Stage startup -Mode $seedMode -ScriptVersion $ScriptVersion
    }
    Write-Log "FATAL ERROR TRAPPED: $($_.Exception.Message)"
    Write-Log "Error Type: $($_.Exception.GetType().FullName)"
    Write-Log "Stack Trace: $($_.ScriptStackTrace)"
    exit 1
}

# Now set strict error handling
$ErrorActionPreference = 'Stop'

$seedMode = if ($GuestCartsOnly) { 'guest-carts' } elseif ($RealtimeNotificationsOnly) { 'realtime-notifications' }
    elseif ($VerifyOnly) { 'manufacturing-overlays-verify' } elseif ($ManufacturingOverlaysOnly) { 'manufacturing-overlays' } else { 'full' }
try {
    Import-Module (Join-Path $PSScriptRoot 'SeedTelemetry.psm1') -Force -ErrorAction Stop
    $seedTelemetryEnabled = Initialize-SeedTelemetry $env:APPLICATIONINSIGHTS_CONNECTION_STRING
} catch {
    $seedTelemetryEnabled = $false
}

# Capture start time for duration tracking
$scriptStartTime = Get-Date
$script:seedSuccess = $false  # Set to $true only on successful completion
if ($seedTelemetryEnabled) {
    $null = Send-SeedLifecycleEvent -Phase started -Mode $seedMode -ScriptVersion $ScriptVersion
    $null = Send-SeedLifecycleEvent -Phase stage -Stage modules -Mode $seedMode -ScriptVersion $ScriptVersion
}
Write-Log "=========================================="
Write-Log "DATABASE SEEDING SCRIPT STARTED"
Write-Log "Seed script version: $ScriptVersion"
Write-Log "Start Time: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Write-Log "Log File: $logFile"
Write-Log "PowerShell Version: $($PSVersionTable.PSVersion)"
Write-Log "OS: $($PSVersionTable.OS)"
Write-Log "=========================================="

# Import required modules
Write-Log "Importing PowerShell modules..."
try {
    Import-Module Az.Accounts -ErrorAction Stop
    Write-Log "  ✓ Az.Accounts imported"
    Import-Module Az.Resources -ErrorAction Stop
    Write-Log "  ✓ Az.Resources imported"
    # Provides Microsoft.Data.SqlClient, which supports Encrypt=Strict (TDS 8.0 / TLS 1.3).
    Import-Module SqlServer -ErrorAction Stop
    Write-Log "  ✓ SqlServer imported"
} catch {
    if ($seedTelemetryEnabled) {
        $null = Send-SeedLifecycleEvent -Phase failed -Stage modules -Mode $seedMode -ScriptVersion $ScriptVersion
    }
    Write-Log "FATAL: Failed to import required modules: $($_.Exception.Message)"
    Write-Log "Stack trace: $($_.ScriptStackTrace)"
    exit 1
}

# Get environment variables from container environment (set by infrastructure)
$resourceGroupName = $env:AZURE_RESOURCE_GROUP
$sqlServerName = $env:SQL_SERVER_NAME
$sqlDatabaseName = $env:SQL_DATABASE_NAME
$managedIdentityName = $env:USER_MANAGED_IDENTITY_NAME
$tenantId = $env:TENANT_ID
$azureClientId = $env:AZURE_CLIENT_ID

# Validate required environment variables
if ($seedTelemetryEnabled) {
    $null = Send-SeedLifecycleEvent -Phase stage -Stage configuration -Mode $seedMode -ScriptVersion $ScriptVersion
}
if ([string]::IsNullOrWhiteSpace($resourceGroupName)) {
    Write-Error "AZURE_RESOURCE_GROUP environment variable is not set"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($sqlServerName)) {
    Write-Error "SQL_SERVER_NAME environment variable is not set"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($sqlDatabaseName)) {
    Write-Error "SQL_DATABASE_NAME environment variable is not set"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($managedIdentityName)) {
    Write-Error "USER_MANAGED_IDENTITY_NAME environment variable is not set"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($tenantId)) {
    Write-Error "TENANT_ID environment variable is not set"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($azureClientId)) {
    Write-Error "AZURE_CLIENT_ID environment variable is not set"
    exit 1
}

Write-Log "Environment variables:"
Write-Log "  Resource Group: $resourceGroupName"
Write-Log "  SQL Server: $sqlServerName"
Write-Log "  SQL Database: $sqlDatabaseName"
Write-Log "  Managed Identity: $managedIdentityName"
Write-Log "  Tenant ID: $tenantId"
Write-Log "  Client ID: $azureClientId"

# Connect using Managed Identity (no interactive authentication needed)
Write-Log "`nConnecting to Azure using Managed Identity..."
Write-Log "  Client ID: $azureClientId"
Write-Log "  Tenant ID: $tenantId"

try {
    Write-Log "  Attempting Connect-AzAccount -Identity..."
    Connect-AzAccount -Identity -AccountId $azureClientId -TenantId $tenantId -ErrorAction Stop -WarningAction SilentlyContinue
    
    Write-Log "  ✓ Successfully connected to Azure using Managed Identity"
    $context = Get-AzContext
    Write-Log "  Account: $($context.Account.Id)"
    Write-Log "  Subscription: $($context.Subscription.Name)"
    
} catch {
    Write-Log "FATAL: Failed to connect to Azure using Managed Identity"
    Write-Log "Error Message: $($_.Exception.Message)"
    Write-Log "Error Type: $($_.Exception.GetType().FullName)"
    
    if ($_.Exception.InnerException) {
        Write-Log "Inner Exception: $($_.Exception.InnerException.Message)"
    }
    
    Write-Log "Stack Trace: $($_.ScriptStackTrace)"
    exit 1
}

function Convert-SecureIfNeededToPlainText {
    param(
        [Parameter(Mandatory)] $Value
    )
    if ($Value -is [System.Security.SecureString]) {
        $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($Value)
        try { return [System.Runtime.InteropServices.Marshal]::PtrToStringUni($ptr) }
        finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($ptr) }
    }
    return $Value
}

function Convert-HexStringToByteArray {
    param(
        [Parameter(Mandatory)]
        [string] $HexString
    )

    $cleanHex = $HexString.Trim()
    if ([string]::IsNullOrWhiteSpace($cleanHex)) {
        return ,([byte[]]::new(0))
    }

    if ($cleanHex.StartsWith('0x', [System.StringComparison]::OrdinalIgnoreCase)) {
        $cleanHex = $cleanHex.Substring(2)
    }

    if ($cleanHex.Length % 2 -ne 0) {
        throw "Hex string length must be even."
    }

    $byteCount = $cleanHex.Length / 2
    $bytes = New-Object byte[] $byteCount

    for ($i = 0; $i -lt $cleanHex.Length; $i += 2) {
        $bytes[$i / 2] = [System.Convert]::ToByte($cleanHex.Substring($i, 2), 16)
    }

    return ,([byte[]]$bytes)
}

function Remove-TrailingEmptyFields {
    param(
        [Parameter(Mandatory)]
        [object] $Values
    )

    if ($null -eq $Values) {
        return @()
    }

    $arrayValues = if ($Values -is [System.Array]) { $Values } else { ,([string]$Values) }

    if ($arrayValues.Count -eq 0) {
        return @()
    }

    $list = New-Object 'System.Collections.Generic.List[string]'
    foreach ($value in $arrayValues) {
        $list.Add([string]$value)
    }

    while ($list.Count -gt 0 -and [string]::IsNullOrWhiteSpace($list[$list.Count - 1])) {
        $list.RemoveAt($list.Count - 1)
    }

    return $list.ToArray()
}

function Import-JsonTable {
    param(
        [Parameter(Mandatory)]
        [string] $SchemaName,
        
        [Parameter(Mandatory)]
        [string] $TableName,
        
        [Parameter(Mandatory)]
        [string] $JsonFilePath,
        
        [Parameter(Mandatory)]
        [System.Data.Common.DbConnection] $Connection,
        
        [Parameter(Mandatory)]
        [System.Data.Common.DbCommand] $Command
    )
    
    Write-Log "  Loading [$SchemaName].[$TableName] from JSON file..."
    
    try {
        # Read and parse JSON file
        if (-not (Test-Path $JsonFilePath)) {
            Write-Warning "    JSON file not found: $JsonFilePath - Skipping"
            return $false
        }
        
        $jsonContent = Get-Content -Path $JsonFilePath -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($jsonContent)) {
            Write-Log "    JSON file is empty - Skipping"
            return $true
        }
        
        $records = $jsonContent | ConvertFrom-Json
        if (-not $records -or $records.Count -eq 0) {
            Write-Log "    No records in JSON file - Skipping"
            return $true
        }
        
        Write-Log "    Parsed $($records.Count) records from JSON"
        
        # Get column information (excluding IDENTITY and computed columns)
        $Command.CommandText = @"
SELECT 
    c.COLUMN_NAME, 
    c.DATA_TYPE,
    c.IS_NULLABLE,
    COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsComputed') AS IsComputed,
    COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsIdentity') AS IsIdentity
FROM INFORMATION_SCHEMA.COLUMNS c
WHERE c.TABLE_SCHEMA = '$SchemaName' AND c.TABLE_NAME = '$TableName'
    AND COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsComputed') = 0
    AND COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsIdentity') = 0
ORDER BY c.ORDINAL_POSITION
"@
        $reader = $Command.ExecuteReader()
        $columns = @()
        while ($reader.Read()) {
            $columns += @{
                Name = $reader['COLUMN_NAME']
                Type = $reader['DATA_TYPE']
                IsNullable = $reader['IS_NULLABLE'] -eq 'YES'
            }
        }
        $reader.Close()
        
        # Build INSERT statements in batches
        $batchSize = 100
        $insertedRows = 0
        $transaction = $Connection.BeginTransaction()
        $Command.Transaction = $transaction
        
        try {
            for ($i = 0; $i -lt $records.Count; $i += $batchSize) {
                $batchEnd = [Math]::Min($i + $batchSize, $records.Count)
                $batchRecords = $records[$i..($batchEnd - 1)]
                
                # Build column list
                $columnList = ($columns | ForEach-Object { "[$($_.Name)]" }) -join ', '
                $insertSql = "INSERT INTO [$SchemaName].[$TableName] ($columnList) VALUES "
                
                $valuesClauses = @()
                foreach ($record in $batchRecords) {
                    $values = @()
                    foreach ($col in $columns) {
                        $value = $record.($col.Name)
                        
                        if ($null -eq $value -or $value -eq '') {
                            $values += "NULL"
                        }
                        elseif ($col.Type -eq 'xml') {
                            # Escape single quotes and wrap in XML cast
                            $escapedVal = $value.ToString().Replace("'", "''")
                            $values += "CAST(N'$escapedVal' AS XML)"
                        }
                        elseif ($col.Type -eq 'vector') {
                            # VECTOR columns: Cast JSON array to VECTOR
                            # Format: "[0.1,0.2,0.3,...]" -> CAST('[...]' AS VECTOR(1536))
                            $escapedVal = $value.ToString().Replace("'", "''")
                            $values += "CAST('$escapedVal' AS VECTOR(1536))"
                        }
                        elseif ($col.Type -eq 'hierarchyid') {
                            # Use hierarchyid::Parse()
                            $values += "hierarchyid::Parse('$($value.ToString())')"
                        }
                        elseif ($col.Type -eq 'varbinary') {
                            # Value should be hex string with 0x prefix
                            if ($value.ToString().StartsWith('0x')) {
                                $values += $value.ToString()
                            } else {
                                $values += "0x$($value.ToString())"
                            }
                        }
                        elseif ($col.Type -in @('varchar', 'nvarchar', 'char', 'nchar', 'text', 'ntext')) {
                            # Escape single quotes
                            $escapedVal = $value.ToString().Replace("'", "''")
                            $values += "N'$escapedVal'"
                        }
                        elseif ($col.Type -eq 'bit') {
                            $values += if ($value -eq $true -or $value -eq 1) { '1' } else { '0' }
                        }
                        elseif ($col.Type -in @('datetime', 'datetime2', 'date')) {
                            $values += "'$($value.ToString())'"
                        }
                        elseif ($col.Type -eq 'uniqueidentifier') {
                            $values += "'$($value.ToString())'"
                        }
                        else {
                            # Numeric types
                            $values += $value.ToString()
                        }
                    }
                    $valuesClauses += "(" + ($values -join ', ') + ")"
                }
                
                $insertSql += ($valuesClauses -join ",`n")
                $Command.CommandText = $insertSql
                $Command.ExecuteNonQuery() | Out-Null
                
                $insertedRows += ($batchEnd - $i)
                if ($insertedRows % 1000 -eq 0) {
                    Write-Log "    ...inserted $insertedRows rows"
                }
            }
            
            $transaction.Commit()
            Write-Log "    Successfully loaded $insertedRows rows from JSON"
            return $true
        }
        catch {
            $transaction.Rollback()
            throw
        }
        finally {
            $Command.Transaction = $null
        }
    }
    catch {
        Write-Warning "    Failed to load from JSON: $($_.Exception.Message)"
        return $false
    }
}

function Initialize-GuestCartSchema {
    param([Parameter(Mandatory)] $Connection)
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandText = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/guest-cart-sessions.sql'))
        $migration.CommandTimeout = 120
        $null = $migration.ExecuteNonQuery()
        Write-Log 'Guest cart session schema verified without modifying existing carts.'
    } finally {
        $migration.Dispose()
    }
}

function Initialize-DiscountCodeSchema {
    param([Parameter(Mandatory)] $Connection)
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandText = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/discount-codes.sql'))
        $migration.CommandTimeout = 120
        $null = $migration.ExecuteNonQuery()
        Write-Log 'Checkout discount code table verified.'
    } finally {
        $migration.Dispose()
    }
}

function Initialize-PasswordResetTokenSchema {
    param([Parameter(Mandatory)] $Connection)
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandText = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/password-reset-tokens.sql'))
        $migration.CommandTimeout = 120
        $null = $migration.ExecuteNonQuery()
        Write-Log 'Password reset token table verified.'
    } finally {
        $migration.Dispose()
    }
}

function Initialize-ProductReviewVoteSchema {
    param([Parameter(Mandatory)] $Connection)
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandText = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/product-review-votes.sql'))
        $migration.CommandTimeout = 120
        $null = $migration.ExecuteNonQuery()
        Write-Log 'Product review vote table verified.'
    } finally {
        $migration.Dispose()
    }
}

function Initialize-EmailAddressUniqueness {
    param([Parameter(Mandatory)] $Connection)
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandText = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/email-address-uniqueness.sql'))
        $migration.CommandTimeout = 120
        $null = $migration.ExecuteNonQuery()
        Write-Log 'Person.EmailAddress uniqueness constraint verified.'
    } finally {
        $migration.Dispose()
    }
}

# Demo/AI extension: the Finance schema (cash ledger + AI Finance Manager tables) lives in its own
# script so it is clearly separate from the OOB AdventureWorks schema. It must run after the sales
# data load (the opening balance is derived from historical sales) and before Change Event Streaming
# (Finance tables are streamed). Every batch is idempotent.
function Initialize-FinanceLedger {
    param([Parameter(Mandatory)] $Connection)
    $sql = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/AdventureWorks-Finance-AI.sql'))
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandTimeout = 300
        foreach ($batch in ($sql -split '(?mi)^\s*GO\s*$')) {
            if ($batch.Trim().Length -eq 0) { continue }
            $migration.CommandText = $batch
            $null = $migration.ExecuteNonQuery()
        }
        $migration.CommandText = 'EXEC Finance.usp_SeedOpeningBalance'
        $null = $migration.ExecuteNonQuery()
        $migration.CommandText = "SELECT OpeningBalance FROM Finance.Account WHERE CurrencyCode = N'USD'"
        $opening = $migration.ExecuteScalar()
        Write-Log "Finance ledger schema verified; USD opening balance $opening."
    } finally {
        $migration.Dispose()
    }
}

# DAB's Employee entity reads HumanResources.vEmployeeDirectory and DAB refuses to start when an entity
# source is missing. azd deploys DAB while the seed is still loading data, so the directory view is
# created as soon as the base schema exists rather than with the rest of the People extension.
function Initialize-EmployeeDirectory {
    param([Parameter(Mandatory)] $Connection)
    $sql = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/AdventureWorks-People-Directory.sql'))
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandTimeout = 300
        foreach ($batch in ($sql -split '(?mi)^\s*GO\s*$')) {
            if ($batch.Trim().Length -eq 0) { continue }
            $migration.CommandText = $batch
            $null = $migration.ExecuteNonQuery()
        }
    } finally {
        $migration.Dispose()
    }
}

# Demo/HR extension: the People schema (timecards, time off, rostering, qualifications) lives in its
# own script. It must run after the employee load (seed data derives from current assignments) and
# before Change Event Streaming (People tables are streamed). Every batch is idempotent and the
# deterministic seed procedure does nothing when timecards already exist.
function Initialize-PeopleData {
    param([Parameter(Mandatory)] $Connection)
    Initialize-EmployeeDirectory -Connection $Connection
    $sql = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sql/AdventureWorks-People.sql'))
    $migration = $Connection.CreateCommand()
    try {
        $migration.CommandTimeout = 300
        foreach ($batch in ($sql -split '(?mi)^\s*GO\s*$')) {
            if ($batch.Trim().Length -eq 0) { continue }
            $migration.CommandText = $batch
            $null = $migration.ExecuteNonQuery()
        }
        $migration.CommandText = 'DECLARE @SeedTime datetime2 = SYSUTCDATETIME(); EXEC People.usp_SeedPeopleData @SeedTime = @SeedTime;'
        $null = $migration.ExecuteNonQuery()
        $migration.CommandText = @"
SELECT CONCAT(
    (SELECT COUNT(*) FROM People.PayPeriod), ' pay periods, ',
    (SELECT COUNT(*) FROM People.Timecard), ' timecards, ',
    (SELECT COUNT(*) FROM People.TimeOffRequest), ' time-off requests (',
    (SELECT COUNT(*) FROM People.TimeOffRequest WHERE Status = 'Pending'), ' pending), ',
    (SELECT COUNT(*) FROM People.RosterAssignment), ' roster assignments, ',
    (SELECT COUNT(*) FROM People.EmployeeQualification), ' qualifications, ',
    (SELECT COUNT(*) FROM People.StaffingRule), ' staffing rules')
"@
        $counts = $migration.ExecuteScalar()
        Write-Log "People schema verified; $counts."
    } finally {
        $migration.Dispose()
    }
}

# ---------------------------------------------------------------------------
# Acquire Azure AD access token for SQL (scope: https://database.windows.net/.default)
# Using Managed Identity
# ---------------------------------------------------------------------------
Write-Log "`nObtaining access token for SQL Database..."
try {
    $rawToken = (Get-AzAccessToken -ResourceUrl 'https://database.windows.net/').Token
    if (-not $rawToken) { throw 'Access token empty' }
    $sqlToken = Convert-SecureIfNeededToPlainText -Value $rawToken
    if (-not ($sqlToken -is [string])) { $sqlToken = [string]$sqlToken }
    Write-Log "  ✓ Obtained Azure AD access token for SQL using Managed Identity"
}
catch {
    Write-Log "FATAL: Failed to obtain Azure AD access token"
    Write-Log "Error: $($_.Exception.Message)"
    Write-Log "Error Type: $($_.Exception.GetType().FullName)"
    exit 1
}

# -----------------------------------------------------------------------------
# Connect to SQL Database and perform seeding operations
# This job connects as its dedicated seed UAMI, which the database module makes the
# Entra SQL administrator. The runtime identity's database grants are applied below by
# RuntimeDatabaseAccess.psm1; the postprovision.sh role script is a legacy path that
# runs only when SQL public network access is enabled.
# -----------------------------------------------------------------------------

# server FQDN
$serverFqdn = "$sqlServerName.database.windows.net"

Write-Log "`nConnecting to SQL Database..."
if ($seedTelemetryEnabled) {
    $null = Send-SeedLifecycleEvent -Phase stage -Stage sql -Mode $seedMode -ScriptVersion $ScriptVersion `
        -DurationSeconds ((Get-Date) - $scriptStartTime).TotalSeconds
}
Write-Log "  Server: $serverFqdn"
Write-Log "  Database: $sqlDatabaseName"

try {
    $connectionString = "Server=$serverFqdn;Database=$sqlDatabaseName;Encrypt=Strict;";
    $connType = [System.Type]::GetType('Microsoft.Data.SqlClient.SqlConnection, Microsoft.Data.SqlClient')
    if (-not $connType) { throw 'Microsoft.Data.SqlClient is unavailable; Encrypt=Strict (TDS 8.0) requires the SqlServer module.' }
    $conn = [Activator]::CreateInstance($connType, $connectionString)
    $accessTokenProp = $connType.GetProperty('AccessToken')
    if (-not $accessTokenProp) { throw 'Current SQL client library does not expose AccessToken property; install Microsoft.Data.SqlClient package.' }
    # Ensure token is a plain string (some environments may still hand back SecureString)
    $plainToken = Convert-SecureIfNeededToPlainText -Value $sqlToken
    $accessTokenProp.SetValue($conn, $plainToken)
    $conn.Open()
    Write-Log "  ✓ Successfully connected to SQL Database"
    if ($seedTelemetryEnabled) {
        $null = Send-SeedSqlPrincipalEvent -Connection $conn -Scope "seed:$seedMode" -ExpectedClientId $env:AZURE_CLIENT_ID
    }
    $cmd = $conn.CreateCommand()
    if ($seedTelemetryEnabled) {
        $null = Send-SeedLifecycleEvent -Phase stage -Stage data -Mode $seedMode -ScriptVersion $ScriptVersion `
            -DurationSeconds ((Get-Date) - $scriptStartTime).TotalSeconds
    }

    if ($GuestCartsOnly) {
        Initialize-GuestCartSchema -Connection $conn
        $script:seedSuccess = $true
        return
    }

    if ($RealtimeNotificationsOnly) {
        if ([string]::IsNullOrWhiteSpace($env:RUNTIME_MANAGED_IDENTITY_NAME)) {
            throw 'RUNTIME_MANAGED_IDENTITY_NAME is required for the realtime migration.'
        }
        Import-Module (Join-Path $PSScriptRoot 'RuntimeDatabaseAccess.psm1') -Force -ErrorAction Stop
        Initialize-FinanceLedger -Connection $conn
        Initialize-PeopleData -Connection $conn
        Initialize-ChangeEventStreaming -Connection $conn -EventHubNamespace $env:SQL_CHANGES_EVENT_HUB_NAMESPACE -EventHubName $env:SQL_CHANGES_EVENT_HUB
        Write-Log 'Realtime and order-processing Change Event Streaming verified.'
        $script:seedSuccess = $true
        return
    }

    Import-Module (Join-Path $PSScriptRoot 'ManufacturingOverlays.psm1') -Force -ErrorAction Stop
    Import-Module (Join-Path $PSScriptRoot 'SeedDataFiles.psm1') -Force -ErrorAction Stop
    # Validate all shipped artifacts before either importing or resetting a fresh database.
    $null = Read-ManufacturingOverlays -SqlFolder (Join-Path $PSScriptRoot 'sql')
    if ($ManufacturingOverlaysOnly) {
        Write-Log "TARGETED MODE: importing only the approved manufacturing overlay artifacts."
        $result = Import-ManufacturingOverlays -Connection $conn -SqlFolder (Join-Path $PSScriptRoot 'sql') -VerifyOnly:$VerifyOnly
        Write-Log "Manufacturing overlays verified and committed: $($result | ConvertTo-Json -Compress -Depth 5)"
        $script:seedSuccess = $true
        return
    }

    if ($env:RUNTIME_MANAGED_IDENTITY_CLIENT_ID) {
        Import-Module (Join-Path $PSScriptRoot 'RuntimeDatabaseAccess.psm1') -Force -ErrorAction Stop
        Initialize-RuntimeDatabaseAccess -Connection $conn -IdentityName $env:RUNTIME_MANAGED_IDENTITY_NAME `
            -ClientId $env:RUNTIME_MANAGED_IDENTITY_CLIENT_ID
        Write-Log "Runtime identity database access initialized by SID (reader/writer/EXECUTE; existing roles preserved)."
    }

    if ($env:SEED_SKIP_EXISTING -eq 'true') {
        $cmd.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0"
        $existingTables = [int]$cmd.ExecuteScalar()
        if ($existingTables -gt 0) {
            $cmd.CommandText = @"
IF OBJECT_ID('Production.ProductModel', 'U') IS NULL
    THROW 51011, 'Existing database is not a completed AdventureWorks seed; refusing automatic reset.', 1;
IF NOT EXISTS (SELECT 1 FROM Production.ProductModel)
    THROW 51012, 'Existing ProductModel is empty; refusing automatic reset of a partial seed.', 1;
IF OBJECT_ID('Production.Product', 'U') IS NULL
    OR OBJECT_ID('Person.Person', 'U') IS NULL
    OR OBJECT_ID('Sales.SalesOrderHeader', 'U') IS NULL
    THROW 51013, 'Existing database is missing core base-seed tables; refusing automatic reset.', 1;
IF NOT EXISTS (SELECT 1 FROM Production.Product)
    OR NOT EXISTS (SELECT 1 FROM Person.Person)
    OR NOT EXISTS (SELECT 1 FROM Sales.SalesOrderHeader)
    THROW 51014, 'Existing database has empty core base-seed data; refusing automatic reset of a partial seed.', 1;
"@
            $null = $cmd.ExecuteNonQuery()
            Write-Log "Existing base seed detected; preserving schema/data and applying manufacturing overlays only."
            Initialize-GuestCartSchema -Connection $conn
            Initialize-DiscountCodeSchema -Connection $conn
            Initialize-PasswordResetTokenSchema -Connection $conn
            Initialize-ProductReviewVoteSchema -Connection $conn
            Initialize-EmailAddressUniqueness -Connection $conn
            Initialize-FinanceLedger -Connection $conn
            Initialize-PeopleData -Connection $conn
            $result = Import-ManufacturingOverlays -Connection $conn -SqlFolder (Join-Path $PSScriptRoot 'sql')
            Write-Log "Manufacturing overlays verified and committed: $($result | ConvertTo-Json -Compress -Depth 5)"
            if ($env:RUNTIME_MANAGED_IDENTITY_CLIENT_ID) {
                Initialize-ChangeEventStreaming -Connection $conn -EventHubNamespace $env:SQL_CHANGES_EVENT_HUB_NAMESPACE -EventHubName $env:SQL_CHANGES_EVENT_HUB
                Grant-RuntimeXmlSchemaAccess -Connection $conn -IdentityName $env:RUNTIME_MANAGED_IDENTITY_NAME
                Grant-RuntimeDefaultMetadataAccess -Connection $conn -IdentityName $env:RUNTIME_MANAGED_IDENTITY_NAME
                Write-Log "Change Event Streaming, manufacturing XML schema and default metadata access configured."
            }
            $script:seedSuccess = $true
            return
        }
        Write-Log "Empty database detected; running the complete base seed and manufacturing overlays."
    }

    # ---------------------------------------------------------------------
    # NUCLEAR CLEANUP: Drop ALL user objects to guarantee a clean slate.
    # This ensures identical results whether the database was empty or had
    # existing data from a previous run. Order: FK constraints → views →
    # stored procedures → functions → tables → types → schemas.
    # ---------------------------------------------------------------------
    Write-Log "`nDropping ALL user objects (nuclear cleanup)..."
    
    $nuclearCleanupSql = @"
-- 1. Drop all foreign key constraints
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(s.name) + '.' + QUOTENAME(t.name) 
    + ' DROP CONSTRAINT ' + QUOTENAME(f.name) + ';' + CHAR(13)
FROM sys.foreign_keys f
INNER JOIN sys.tables t ON f.parent_object_id = t.object_id
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id;
EXEC sp_executesql @sql;

-- 2. Drop all views
SET @sql = N'';
SELECT @sql += N'DROP VIEW ' + QUOTENAME(s.name) + '.' + QUOTENAME(v.name) + ';' + CHAR(13)
FROM sys.views v
INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
WHERE s.name NOT IN ('sys', 'INFORMATION_SCHEMA');
EXEC sp_executesql @sql;

-- 3. Drop all tables (must be before functions - computed columns reference functions)
SET @sql = N'';
SELECT @sql += N'DROP TABLE ' + QUOTENAME(s.name) + '.' + QUOTENAME(t.name) + ';' + CHAR(13)
FROM sys.tables t
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name NOT IN ('sys', 'INFORMATION_SCHEMA');
EXEC sp_executesql @sql;

-- 4. Drop all stored procedures
SET @sql = N'';
SELECT @sql += N'DROP PROCEDURE ' + QUOTENAME(s.name) + '.' + QUOTENAME(p.name) + ';' + CHAR(13)
FROM sys.procedures p
INNER JOIN sys.schemas s ON p.schema_id = s.schema_id
WHERE s.name NOT IN ('sys', 'INFORMATION_SCHEMA');
EXEC sp_executesql @sql;

-- 5. Drop all user-defined functions
SET @sql = N'';
SELECT @sql += N'DROP FUNCTION ' + QUOTENAME(s.name) + '.' + QUOTENAME(o.name) + ';' + CHAR(13)
FROM sys.objects o
INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
WHERE o.type IN ('FN', 'IF', 'TF')
AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA');
EXEC sp_executesql @sql;

-- 6. Drop all user-defined types
SET @sql = N'';
SELECT @sql += N'DROP TYPE ' + QUOTENAME(s.name) + '.' + QUOTENAME(t.name) + ';' + CHAR(13)
FROM sys.types t
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE t.is_user_defined = 1;
EXEC sp_executesql @sql;

-- 6b. Drop all XML schema collections (these reference schemas and must go before schema drop)
SET @sql = N'';
SELECT @sql += N'DROP XML SCHEMA COLLECTION ' + QUOTENAME(s.name) + '.' + QUOTENAME(x.name) + ';' + CHAR(13)
FROM sys.xml_schema_collections x
INNER JOIN sys.schemas s ON x.schema_id = s.schema_id
WHERE x.xml_collection_id > 1;
EXEC sp_executesql @sql;

-- 7. Drop non-system schemas (except dbo, guest, and built-in schemas)
SET @sql = N'';
SELECT @sql += N'DROP SCHEMA ' + QUOTENAME(s.name) + ';' + CHAR(13)
FROM sys.schemas s
WHERE s.name NOT IN ('dbo', 'guest', 'sys', 'INFORMATION_SCHEMA')
AND s.schema_id > 4
AND s.principal_id IS NOT NULL;
EXEC sp_executesql @sql;
"@
    
    try {
        $cmd.CommandText = $nuclearCleanupSql
        $null = $cmd.ExecuteNonQuery()
        Write-Log "  ✓ All user objects dropped successfully"
    }
    catch {
        Write-Log "  Warning: Nuclear cleanup encountered an issue: $($_.Exception.Message)"
        Write-Log "  Attempting cleanup in steps..."
        # Fallback: execute each section individually
        $sections = $nuclearCleanupSql -split '(?m)^-- \d+\.' | Where-Object { $_.Trim().Length -gt 0 }
        foreach ($section in $sections) {
            try {
                $cmd.CommandText = $section.Trim()
                $null = $cmd.ExecuteNonQuery()
            }
            catch {
                Write-Log "  Note: Step failed (may be empty): $($_.Exception.Message)"
            }
        }
        Write-Log "  ✓ Stepped cleanup complete"
    }

    # ---------------------------------------------------------------------
    # Load and execute SQL to create table(s)
    # ---------------------------------------------------------------------
    $createTableSqlPath = Join-Path $PSScriptRoot 'sql' 'AdventureWorks.sql'
    if (-not (Test-Path $createTableSqlPath)) {
        Write-Log "FATAL: SQL script not found: $createTableSqlPath"
        $conn.Close()
        exit 1
    }

    Write-Log "`nLoading AdventureWorks schema SQL script..."
    Write-Log "  Path: $createTableSqlPath"
    $tableSql = Get-Content -Path $createTableSqlPath -Raw -Encoding UTF8
    Write-Log "  ✓ SQL script loaded ($($tableSql.Length) characters)"
    
    # Process SQLCMD variables and split into batches
    # Remove SQLCMD variable declarations and USE statements
    $tableSql = $tableSql -replace '(?m)^\s*:setvar\s+.*$', ''
    $tableSql = $tableSql -replace '(?i)USE\s+\[?master\]?\s*;?\s*', ''
    $tableSql = $tableSql -replace '(?i)USE\s+\$\(DatabaseName\)\s*;?\s*', ''
    
    # Replace $(DatabaseName) variable with actual database name
    $tableSql = $tableSql -replace '\$\(DatabaseName\)', $sqlDatabaseName
    $tableSql = $tableSql -replace '\$\(SqlSamplesSourceDataPath\)', ''
    
    # Split on GO statements (case insensitive, with optional whitespace)
    $batches = $tableSql -split '(?mi)^\s*GO\s*$'
    
    Write-Log "Processing SQL script with $($batches.Count) potential batches..."
    $batchNum = 0
    $successCount = 0
    $skipCount = 0
    $failCount = 0
    $alreadyExistsCount = 0
    $unexpectedErrorCount = 0
    
    foreach ($batch in $batches) {
        # Remove any remaining GO statements from the batch (in case splitting missed any)
        # This handles GO statements that might be on lines with other content or have different formatting
        $cleanBatch = $batch -replace '(?mi)^\s*GO\s*$', ''
        $cleanBatch = $cleanBatch -replace '(?i)\bGO\b(?=\s*$)', ''
        $cleanBatch = $cleanBatch -replace '(?i)\bGO\b(?=\s*\r?\n)', ''
        $trimmedBatch = $cleanBatch.Trim()
        if ($trimmedBatch.Length -eq 0 -or $trimmedBatch -match '^\s*--.*$') { 
            continue 
        }

        # Skip batches with unsupported operations or checks
        $shouldSkip = $false
        $skipReasons = @(
            @{ Pattern = '(?i)DROP\s+DATABASE'; Reason = 'DROP DATABASE' }
            @{ Pattern = '(?i)CREATE\s+DATABASE'; Reason = 'CREATE DATABASE' }
            @{ Pattern = '(?i)ALTER\s+DATABASE'; Reason = 'ALTER DATABASE (unsupported in Azure SQL DB)' }
            @{ Pattern = 'RAISERROR.*SqlSamplesSourceDataPath'; Reason = 'SQLCMD variable check' }
            @{ Pattern = 'sys\.databases.*name\s*='; Reason = 'Database existence check' }
            @{ Pattern = '(?i)SET\s+NOEXEC\s+ON'; Reason = 'SET NOEXEC' }
            @{ Pattern = 'PRINT.*Database does not exist'; Reason = 'Error message print' }
            @{ Pattern = '(?i)CREATE\s+TRIGGER.*ON\s+DATABASE'; Reason = 'Database-level DDL trigger' }
            @{ Pattern = '(?i)sp_addextendedproperty.*ddlDatabaseTriggerLog'; Reason = 'Extended property for skipped database trigger' }
            @{ Pattern = '(?i)IF\s+''.*SqlSamplesSourceDataPath.*IS\s+NULL'; Reason = 'SQLCMD variable validation' }
            @{ Pattern = '(?i)OPENROWSET|BULK\s+INSERT'; Reason = 'OPENROWSET/BULK INSERT (CSV loading not supported)' }
            @{ Pattern = '(?i)\bGO\b'; Reason = 'Contains unremoved GO statement' }
        )

        foreach ($skipCheck in $skipReasons) {
            if ($trimmedBatch -match $skipCheck.Pattern) {
                $shouldSkip = $true
                $skipCount++
                break
            }
        }

        if ($shouldSkip) { continue }

        $batchNum++
        
        try {
            $cmd.CommandText = $trimmedBatch
            $null = $cmd.ExecuteNonQuery()
            $successCount++
        }
        catch {
            $errorMsg = $_.Exception.Message
            # Categorize failures: expected (already exists) vs unexpected
            if ($errorMsg -match 'already exists' -or 
                $errorMsg -match 'Cannot find the object' -or
                $errorMsg -match 'Invalid object name' -or
                $errorMsg -match 'There is already an object named' -or
                $errorMsg -match 'already has a primary key defined on it' -or
                $errorMsg -match 'Altering existing schema components is not allowed' -or
                $errorMsg -match 'A full-text index for table' -or
                $errorMsg -match 'The specified namespace already exists in the specified XML schema collection') {
                $alreadyExistsCount++
            } else {
                $unexpectedErrorCount++
                Write-Log "  ✗ UNEXPECTED ERROR in batch ${batchNum}: $errorMsg"
            }
            $failCount++
        }
    }
    
    # Provide clear summary
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`nSQL script execution completed: [+$([math]::Floor($elapsed.TotalMinutes))m $($elapsed.Seconds)s]"
    if ($successCount -gt 0) {
        Write-Log "  ✓ $successCount objects created/modified"
    }
    if ($alreadyExistsCount -gt 0) {
        Write-Log "  ⊙ $alreadyExistsCount objects already exist (idempotent - OK)"
    }
    if ($skipCount -gt 0) {
        Write-Log "  ⊘ $skipCount batches skipped (unsupported in Azure SQL DB)"
    }
    if ($unexpectedErrorCount -gt 0) {
        Write-Log "  ✗ $unexpectedErrorCount unexpected errors occurred (see errors above)"
    }
    
    # Overall assessment
    if ($unexpectedErrorCount -eq 0) {
        Write-Log "  ✓ Schema is up to date and ready for use"
        Initialize-EmployeeDirectory -Connection $conn
        Write-Log "  ✓ Employee directory view created for DAB"
    } else {
        Write-Log "FATAL: SQL script execution failed with $unexpectedErrorCount unexpected errors. Cannot proceed with AI enhancements and data loading."
        $conn.Close()
        exit 1
    }
    
    # ---------------------------------------------------------------------
    # Apply AI enhancements to schema
    # ---------------------------------------------------------------------
    $aiEnhancementsSqlPath = Join-Path $PSScriptRoot 'sql' 'AdventureWorks-AI.sql'
    if (Test-Path $aiEnhancementsSqlPath) {
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Applying AI schema enhancements from $aiEnhancementsSqlPath..."
        $aiSql = Get-Content -Path $aiEnhancementsSqlPath -Raw
        
        # Split on GO statements
        $aiBatches = $aiSql -split '(?mi)^\s*GO\s*$'
        
        $successCount = 0
        $skipCount = 0
        $hasErrors = $false
        foreach ($batch in $aiBatches) {
            # Remove any remaining GO statements from the batch
            $cleanBatch = $batch -replace '(?mi)^\s*GO\s*$', ''
            $cleanBatch = $cleanBatch -replace '(?i)\bGO\b(?=\s*$)', ''
            $cleanBatch = $cleanBatch -replace '(?i)\bGO\b(?=\s*\r?\n)', ''
            $trimmedBatch = $cleanBatch.Trim()
            if ($trimmedBatch.Length -eq 0) { continue }
            
            # Skip if batch still contains GO statement
            if ($trimmedBatch -match '(?i)\bGO\b') {
                $skipCount++
                continue
            }
            
            try {
                $cmd.CommandText = $trimmedBatch
                $null = $cmd.ExecuteNonQuery()
                # Check if this was a skip message or actual work
                if ($trimmedBatch -match 'already exists - skipping') {
                    $skipCount++
                } else {
                    $successCount++
                }
            }
            catch {
                $errorMsg = $_.Exception.Message
                # Only warn on unexpected errors (not "already exists" type errors)
                if ($errorMsg -match 'already exists' -or 
                    $errorMsg -match 'Cannot find the object' -or
                    $errorMsg -match 'There is already an object named' -or
                    $errorMsg -match 'Could not create constraint or index') {
                    $skipCount++
                } else {
                    Write-Warning "AI enhancement batch failed: $errorMsg"
                    $hasErrors = $true
                }
            }
        }
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "AI schema enhancements completed: $successCount applied, $skipCount already existed [+$([math]::Floor($elapsed.TotalMinutes))m]"
        
        if ($hasErrors) {
            throw "AI schema enhancements completed with errors. Review the warnings above."
        }
    } else {
        Write-Log "`nAI enhancements SQL file not found, skipping..."
    }
    
    # ---------------------------------------------------------------------
    # Generate ProductProductPhoto-ai.csv from filesystem (source of truth)
    # Scan images/product_<ProductID>_photo_<N>.png and assign ProductPhotoIDs 1000+; junction table CSV is derived from the file list.
    # ---------------------------------------------------------------------
    $imagesDirForCsv = Join-Path $PSScriptRoot "images"
    $aiCsvPathOut = Join-Path $PSScriptRoot 'sql' 'ProductProductPhoto-ai.csv'
    if (Test-Path $imagesDirForCsv) {
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Generating ProductProductPhoto-ai.csv from image files (filesystem is source of truth)..."
        $pngFilesForCsv = Get-ChildItem -Path $imagesDirForCsv -Filter "*.png" | Sort-Object Name
        $pairsForCsv = @()
        $excludeSuffixPattern = '_thumb\.png$|_small\.png$'
        foreach ($f in $pngFilesForCsv) {
            $name = $f.Name
            if ($name -notmatch $excludeSuffixPattern) { continue }
            $baseName = $name -replace '_thumb\.png$', '.png' -replace '_small\.png$', '.png'
            $largePath = Join-Path $imagesDirForCsv $baseName
            if (-not (Test-Path $largePath)) { continue }
            if ($baseName -match '^product_(\d+)_photo_(\d+)\.png$') {
                $pairsForCsv += @{ ProductID = [int]$Matches[1]; PhotoNum = [int]$Matches[2]; ThumbPath = $f.FullName; LargePath = $largePath }
            }
        }
        $pairsForCsv = $pairsForCsv | Sort-Object { $_.ProductID }, { $_.PhotoNum }
        $nextPhotoId = 1000
        $junctionRows = @()
        foreach ($p in $pairsForCsv) {
            $junctionRows += @{ ProductID = $p.ProductID; ProductPhotoID = $nextPhotoId }
            $nextPhotoId++
        }
        $csvDate = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
        $csvLinesOut = for ($i = 0; $i -lt $junctionRows.Count; $i++) {
            $r = $junctionRows[$i]
            $isLastForProduct = ($i -eq $junctionRows.Count - 1) -or ($junctionRows[$i + 1].ProductID -ne $r.ProductID)
            $primary = if ($isLastForProduct) { 1 } else { 0 }
            "$($r.ProductID)`t$($r.ProductPhotoID)`t$primary`t$csvDate"
        }
        $csvLinesOut | Set-Content -Path $aiCsvPathOut -Encoding UTF8
        Write-Log "  Wrote $($junctionRows.Count) rows to ProductProductPhoto-ai.csv (ProductPhotoIDs 1000–$($nextPhotoId - 1)) from $($pairsForCsv.Count) image pairs"
    } else {
        Write-Log "`nImages directory not found; ProductProductPhoto-ai.csv will not be regenerated (existing file used if present)."
    }
    
    # ---------------------------------------------------------------------
    # Start PNG image upload as background job (runs concurrently with CSV loading)
    # ---------------------------------------------------------------------
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Starting PNG image upload in background..."
    
    $pngUploadJob = Start-ThreadJob -ScriptBlock {
        param($connString, $scriptRoot, $startTime, $accountId, $tenantId)
        
        $result = @{
            Uploaded = 0
            Skipped = 0
            Failed = 0
            TotalFiles = 0
            ThumbnailCount = 0
            ImagePairCount = 0
            AlreadyLoaded = $false
            NoFiles = $false
            NoDirec = $false
            Error = $null
            StackTrace = $null
        }
        
        try {
        try {
            # Obtain our own token in this thread (passed token may not serialize correctly across runspaces)
            $threadToken = $null
            try {
                Connect-AzAccount -Identity -AccountId $accountId -TenantId $tenantId -ErrorAction Stop -WarningAction SilentlyContinue | Out-Null
                $rawToken = (Get-AzAccessToken -ResourceUrl 'https://database.windows.net/').Token
                if (-not $rawToken) { throw 'Access token empty' }
                if ($rawToken -is [System.Security.SecureString]) {
                    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($rawToken)
                    try { $threadToken = [System.Runtime.InteropServices.Marshal]::PtrToStringUni($ptr) }
                    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($ptr) }
                } else {
                    $threadToken = [string]$rawToken
                }
            } catch {
                $result.Failed = -1
                $result.Error = "Failed to obtain SQL token in PNG job: $($_.Exception.Message)"
                $result.StackTrace = $_.ScriptStackTrace
                return $result
            }
            
            # Create connection for idempotency check
            $connType = [System.Type]::GetType('Microsoft.Data.SqlClient.SqlConnection, Microsoft.Data.SqlClient')
            if (-not $connType) { throw 'Microsoft.Data.SqlClient is unavailable; Encrypt=Strict (TDS 8.0) requires the SqlServer module.' }
            
            $checkConn = [Activator]::CreateInstance($connType, $connString)
            $accessTokenProp = $connType.GetProperty('AccessToken')
            if ($accessTokenProp) {
                $accessTokenProp.SetValue($checkConn, $threadToken)
            }
            $checkConn.Open()
            
            # Build ProductID -> ordered ProductPhotoIDs from ProductProductPhoto-ai.csv so we use the same IDs the junction table expects.
            # Filenames are product_877_photo_2_small.png (ProductID 877, photo 2) -> we use the 1st ProductPhotoID for that product from CSV, etc.
            $aiCsvPath = Join-Path $scriptRoot 'sql' 'ProductProductPhoto-ai.csv'
            $productToPhotoIds = @{}
            $firstAiPhotoId = $null
            if (Test-Path $aiCsvPath) {
                $csvLines = Get-Content -Path $aiCsvPath -Encoding UTF8
                foreach ($line in $csvLines) {
                    if ([string]::IsNullOrWhiteSpace($line)) { continue }
                    $cols = $line -split "`t"
                    if ($cols.Count -lt 2) { continue }
                    $productIdFromCsv = [int]$cols[0]
                    $photoId = [int]$cols[1]
                    if ($null -eq $firstAiPhotoId) { $firstAiPhotoId = $photoId }
                    if (-not $productToPhotoIds.ContainsKey($productIdFromCsv)) { $productToPhotoIds[$productIdFromCsv] = @() }
                    $productToPhotoIds[$productIdFromCsv] += $photoId
                }
            }
            # Idempotency: if any AI CSV ProductPhotoID already exists in ProductPhoto, skip upload
            if ($null -ne $firstAiPhotoId) {
                $cmd = $checkConn.CreateCommand()
                $cmd.CommandText = "SELECT COUNT(*) FROM Production.ProductPhoto WHERE ProductPhotoID = @PhotoID"
                $null = $cmd.Parameters.AddWithValue("@PhotoID", $firstAiPhotoId)
                $aiPhotoExists = [int]$cmd.ExecuteScalar()
                if ($aiPhotoExists -gt 0) {
                    $checkConn.Close()
                    $result.AlreadyLoaded = $true
                    return $result
                }
            }
            $checkConn.Close()
            
            $imagesDir = Join-Path $scriptRoot "images"
            
            if (-not (Test-Path $imagesDir)) {
                $result.NoDirec = $true
                return $result
            }
            
            $pngFiles = Get-ChildItem -Path $imagesDir -Filter "*.png" | Sort-Object Name
            $result.TotalFiles = $pngFiles.Count
            
            if ($result.TotalFiles -eq 0) {
                $result.NoFiles = $true
                return $result
            }
            
            # Images are stored in Git LFS; a build without `git lfs pull` copies text pointers, which must not be stored as photos.
            $pngSignature = [byte[]](0x89, 0x50, 0x4E, 0x47)
            $notPng = @($pngFiles | Where-Object {
                $stream = [System.IO.File]::OpenRead($_.FullName)
                try {
                    $head = [byte[]]::new(4)
                    $read = $stream.Read($head, 0, 4)
                    $read -lt 4 -or [System.Linq.Enumerable]::SequenceEqual($head, $pngSignature) -eq $false
                } finally { $stream.Dispose() }
            })
            if ($notPng.Count -gt 0) {
                $result.NotPngCount = $notPng.Count
                $result.NotPngSample = ($notPng | Select-Object -First 3 | ForEach-Object { $_.Name }) -join ', '
                return $result
            }

            $result.ThumbnailCount = ($pngFiles | Where-Object { $_.Name -like "*_thumb.png" -or $_.Name -like "*_small.png" }).Count
            
            # Pre-process: create image pairs. Only product_<ProductID>_photo_<2|3|4> files are uploaded (no other filenames).
            # Use ProductPhotoID from ProductProductPhoto-ai.csv so junction table rows resolve.
            $imagePairs = @()
            foreach ($pngFile in $pngFiles) {
                $fileName = $pngFile.Name
                $isThumbnail = $fileName -like "*_thumb.png" -or $fileName -like "*_small.png"
                if (-not $isThumbnail) { continue }
                $baseFileName = $fileName -replace '_thumb\.png$', '.png' -replace '_small\.png$', '.png'
                $largeImagePath = Join-Path $imagesDir $baseFileName
                if (-not (Test-Path $largeImagePath)) { continue }
                if ($baseFileName -notmatch '^product_(\d+)_photo_(\d+)\.png$') { continue }
                $productId = [int]$Matches[1]
                $photoNum = [int]$Matches[2]
                $photoIndex = $photoNum - 2
                if (-not $productToPhotoIds.ContainsKey($productId)) { continue }
                if ($photoIndex -lt 0 -or $photoIndex -ge $productToPhotoIds[$productId].Count) { continue }
                $assignedPhotoId = $productToPhotoIds[$productId][$photoIndex]
                $imagePairs += @{
                    PhotoID = $assignedPhotoId
                    ThumbPath = $pngFile.FullName
                    ThumbName = $fileName
                    LargePath = $largeImagePath
                    LargeName = $baseFileName
                }
            }
            
            $result.ImagePairCount = $imagePairs.Count
            
            # Parallel upload (2 threads) - use same token obtained in this job
            $uploadResults = $imagePairs | ForEach-Object -ThrottleLimit 2 -Parallel {
                $pair = $_
                $uploadResult = @{ Success = $false; Skipped = $false; Failed = $false }
                
                try {
                    $thumbBytes = [System.IO.File]::ReadAllBytes($pair.ThumbPath)
                    $largeBytes = [System.IO.File]::ReadAllBytes($pair.LargePath)
                    
                    $connStr = $using:connString
                    $token = $using:threadToken
                    
                    $connType = [System.Type]::GetType('Microsoft.Data.SqlClient.SqlConnection, Microsoft.Data.SqlClient')
                    if (-not $connType) { throw 'Microsoft.Data.SqlClient is unavailable; Encrypt=Strict (TDS 8.0) requires the SqlServer module.' }
                    
                    $threadConn = [Activator]::CreateInstance($connType, $connStr)
                    $accessTokenProp = $connType.GetProperty('AccessToken')
                    if ($accessTokenProp) {
                        $accessTokenProp.SetValue($threadConn, $token)
                    }
                    
                    $threadConn.Open()
                    
                    try {
                        $checkCmd = $threadConn.CreateCommand()
                        $checkCmd.CommandText = "SELECT COUNT(*) FROM Production.ProductPhoto WHERE ProductPhotoID = @PhotoID"
                        $checkCmd.Parameters.AddWithValue("@PhotoID", $pair.PhotoID) | Out-Null
                        $exists = [int]$checkCmd.ExecuteScalar()
                        
                        if ($exists -eq 0) {
                            $insertCmd = $threadConn.CreateCommand()
                            $insertCmd.CommandText = @"
SET IDENTITY_INSERT Production.ProductPhoto ON;
INSERT INTO Production.ProductPhoto 
    (ProductPhotoID, ThumbNailPhoto, ThumbnailPhotoFileName, LargePhoto, LargePhotoFileName, ModifiedDate)
VALUES 
    (@PhotoID, @ThumbBytes, @ThumbFileName, @LargeBytes, @LargeFileName, GETDATE());
SET IDENTITY_INSERT Production.ProductPhoto OFF;
"@
                            $insertCmd.Parameters.AddWithValue("@PhotoID", $pair.PhotoID) | Out-Null
                            $insertCmd.Parameters.Add("@ThumbBytes", [System.Data.SqlDbType]::VarBinary, $thumbBytes.Length).Value = $thumbBytes
                            $insertCmd.Parameters.AddWithValue("@ThumbFileName", $pair.ThumbName) | Out-Null
                            $insertCmd.Parameters.Add("@LargeBytes", [System.Data.SqlDbType]::VarBinary, $largeBytes.Length).Value = $largeBytes
                            $insertCmd.Parameters.AddWithValue("@LargeFileName", $pair.LargeName) | Out-Null
                            
                            $insertCmd.ExecuteNonQuery() | Out-Null
                            $uploadResult.Success = $true
                        }
                        else {
                            $uploadResult.Skipped = $true
                        }
                    }
                    finally {
                        $threadConn.Close()
                        $threadConn.Dispose()
                    }
                }
                catch {
                    $uploadResult.Failed = $true
                    $uploadResult.Error = $_.Exception.Message
                }
                
                $uploadResult
            }
            
            $result.Uploaded = ($uploadResults | Where-Object { $_.Success }).Count
            $result.Skipped = ($uploadResults | Where-Object { $_.Skipped }).Count
            $result.Failed = ($uploadResults | Where-Object { $_.Failed }).Count
            
            if ($result.Failed -gt 0) {
                $result.Errors = ($uploadResults | Where-Object { $_.Failed } | ForEach-Object { $_.Error } | Select-Object -First 5)
            }
        }
        catch {
            $result.Failed = -1
            $result.Error = $_.Exception.Message
            $result.StackTrace = $_.ScriptStackTrace
        }
        return $result
        } catch {
            # Outer catch: any uncaught failure in the job (e.g. assembly load, serialization)
            $result.Failed = -1
            $result.Error = $_.Exception.Message
            $result.StackTrace = $_.ScriptStackTrace
            return $result
        }
    } -ArgumentList $connectionString, $PSScriptRoot, $scriptStartTime, $azureClientId, $tenantId
    
    Write-Log "  PNG upload job started (running in background while CSV data loads)..."
    Write-Log "  Base product images (ProductPhoto.csv) load later in the CSV step so both base and PNG images are present."
    
    # ---------------------------------------------------------------------
    # Load CSV data into tables using SqlBulkCopy
    # ---------------------------------------------------------------------
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Loading CSV data into tables using SqlBulkCopy..."
    
    $csvFolder = Join-Path $PSScriptRoot 'sql'
    
    # Define table load order and CSV configurations
    # Format: @{ Table='SchemaName.TableName'; File='filename.csv'; Delimiter='\t' or '+|'; RowTerminator='\n' or '&|'; IsWideChar=$true/$false }
    # Loading e-commerce relevant tables in dependency order
    $csvLoadConfig = @(
        # ===== LOOKUP/REFERENCE TABLES =====
        @{ Table='Production.UnitMeasure'; File='UnitMeasure.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.Culture'; File='Culture.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Additional cultures for languages added to the website (must be before ProductCategory due to FK)
        @{ Table='Production.Culture'; File='Culture-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.Currency'; File='Currency.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Modern Turkish Lira (TRY, post-2005) to replace old TRL
        @{ Table='Sales.Currency'; File='Currency-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.AddressType'; File='AddressType.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.ContactType'; File='ContactType.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.PhoneNumberType'; File='PhoneNumberType.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Sales.SalesReason'; File='SalesReason.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.CreditCard'; File='CreditCard.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.CurrencyRate'; File='CurrencyRate.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.CountryRegion'; File='CountryRegion.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesTerritory'; File='SalesTerritory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Purchasing.ShipMethod'; File='ShipMethod.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
    # ===== GEOGRAPHY =====
        @{ Table='Person.StateProvince'; File='StateProvince.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.StateProvince'; File='StateProvince-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Person.Address'; File='Address.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }

        # ===== CUSTOMER/PERSON DATA =====
        @{ Table='Person.BusinessEntity'; File='BusinessEntity.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.BusinessEntityAddress'; File='BusinessEntityAddress.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.Person'; File='Person.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.Password'; File='Password.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.EmailAddress'; File='EmailAddress.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.PersonPhone'; File='PersonPhone.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='HumanResources.Employee'; File='Employee.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.JobCandidate'; File='JobCandidate.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Sales.PersonCreditCard'; File='PersonCreditCard.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesPerson'; File='SalesPerson.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.Store'; File='Store.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Sales.Customer'; File='Customer.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== PRODUCT CATALOG =====
        @{ Table='Production.Illustration'; File='Illustration.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Production.Location'; File='Location.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductCategory'; File='ProductCategory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductSubcategory'; File='ProductSubcategory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductModel'; File='ProductModel.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Production.ProductDescription'; File='ProductDescription.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Enhanced product descriptions with embeddings (DescriptionEmbedding VECTOR field, JSON array).
        # ProductDescription-ai.csv adds NEW rows only (IDs 2011+); the 762 base rows from ProductDescription.csv never get embeddings here.
        @{ Table='Production.ProductDescription'; File='ProductDescription-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; VectorColumns=@('DescriptionEmbedding') }
        # AI-translated product descriptions (actual text content for 16 new cultures PLUS AI-enhanced US English for the 127 original 'en' rows).
        # CSV has only ID, Description, ModifiedDate. DefaultColumns omits DescriptionEmbedding so existing embeddings are preserved (not overwritten).
        # UpdateIfExists=$true: rows 2112+ are new inserts; rows 1-762 (original 'en') are UPDATED with AI-enhanced US English text.
        @{ Table='Production.ProductDescription'; File='ProductDescription-ai-translations.csv'; Delimiter="|"; RowTerminator="`n"; IsWideChar=$false; DefaultColumns=@('rowguid', 'DescriptionEmbedding'); UpdateIfExists=$true }
        @{ Table='Production.ProductModelProductDescriptionCulture'; File='ProductModelProductDescriptionCulture.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # AI-translated product description culture mappings (16 additional cultures beyond base AdventureWorks 7)
        @{ Table='Production.ProductModelProductDescriptionCulture'; File='ProductModelProductDescriptionCulture-ai.csv'; Delimiter="|"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductModelIllustration'; File='ProductModelIllustration.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.Product'; File='Product.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # AI-generated standard costs for manufactured sub-assemblies (BOM rollup + labor).
        # UpdateIfExists: rows match existing ProductIDs and UPDATE StandardCost/ListPrice columns.
        @{ Table='Production.Product'; File='Product-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; UpdateIfExists=$true }
        # Translated product names with vector embeddings for all 23 cultures.
        # ProductNameEmbedding is VECTOR(1536) - stored as JSON array in CSV, loaded via CAST(N'...' AS VECTOR(1536)).
        # Must be loaded AFTER Product.csv (FK to Production.Product) and Culture data (FK to Production.Culture).
        @{ Table='Production.ProductName'; File='ProductNames-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; VectorColumns=@('ProductNameEmbedding') }
        @{ Table='Production.ProductReview'; File='ProductReview.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; DefaultColumns=@('CommentsEmbedding','HelpfulVotes','UserID','ModerationStatus','ModerationConfidence','ModerationReason'); MultiLineJoin=$true }
        # AI-generated product reviews: Comments are plain text (not hex); CommentsEmbedding is VECTOR; HelpfulVotes/UserID not in CSV
        @{ Table='Production.ProductReview'; File='ProductReview-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; VectorColumns=@('CommentsEmbedding'); DefaultColumns=@('HelpfulVotes','UserID','ModerationStatus','ModerationConfidence','ModerationReason') }
        @{ Table='Production.ProductCostHistory'; File='ProductCostHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # AI-generated cost history for manufactured sub-assemblies that had zero StandardCost in original data.
        @{ Table='Production.ProductCostHistory'; File='ProductCostHistory-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductListPriceHistory'; File='ProductListPriceHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ProductInventory'; File='ProductInventory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== SALES & PROMOTIONS =====
        @{ Table='Sales.SpecialOffer'; File='SpecialOffer.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SpecialOfferProduct'; File='SpecialOfferProduct.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== SALES ORDERS =====
        @{ Table='Sales.SalesOrderHeader'; File='SalesOrderHeader.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesOrderDetail'; File='SalesOrderDetail.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesOrderHeaderSalesReason'; File='SalesOrderHeaderSalesReason.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== SHOPPING CART =====
        @{ Table='Sales.ShoppingCartItem'; File='ShoppingCartItem.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== ADDITIONAL LOOKUP TABLES =====
        @{ Table='Sales.CountryRegionCurrency'; File='CountryRegionCurrency.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Modern currency mapping for Turkey (TRY)
        @{ Table='Sales.CountryRegionCurrency'; File='CountryRegionCurrency-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesTaxRate'; File='SalesTaxRate.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Additional sales tax rates for new language regions
        @{ Table='Sales.SalesTaxRate'; File='SalesTaxRate-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.ScrapReason'; File='ScrapReason.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='dbo.AWBuildVersion'; File='AWBuildVersion.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== HUMAN RESOURCES =====
        @{ Table='HumanResources.Department'; File='Department.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.Shift'; File='Shift.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.EmployeeDepartmentHistory'; File='EmployeeDepartmentHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.EmployeePayHistory'; File='EmployeePayHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Warehouse simulation employees (3 shifts, Shipping and Receiving dept, LocationID 7)
        @{ Table='Person.BusinessEntity'; File='BusinessEntity-warehouse-ai.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='Person.Person'; File='Person-warehouse-ai.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        @{ Table='HumanResources.Employee'; File='Employee-warehouse-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.EmployeeDepartmentHistory'; File='EmployeeDepartmentHistory-warehouse-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='HumanResources.EmployeePayHistory'; File='EmployeePayHistory-warehouse-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== PERSON CONTACTS =====
        @{ Table='Person.BusinessEntityContact'; File='BusinessEntityContact.csv'; Delimiter='+|'; RowTerminator='&|'; IsWideChar=$false }
        
        # ===== PURCHASING =====
        @{ Table='Purchasing.Vendor'; File='Vendor.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Purchasing.ProductVendor'; File='ProductVendor.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Purchasing.PurchaseOrderHeader'; File='PurchaseOrderHeader.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Purchasing.PurchaseOrderDetail'; File='PurchaseOrderDetail.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== PRODUCTION =====
        @{ Table='Production.BillOfMaterials'; File='BillOfMaterials.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # AI-generated top-level BOM entries for retail products (MakeFlag=0, FinishedGoodsFlag=1) so they
        # appear in the supply chain catalog (GetVendorProductsFromSqlAsync requires BOM membership)
        @{ Table='Production.BillOfMaterials'; File='BillOfMaterials-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # ProductPhoto has ThumbNailPhoto and LargePhoto fields hex-encoded to handle varbinary data
        # Note: ProductPhoto.csv uses &| as row terminator (BCP export format)
        @{ Table='Production.ProductPhoto'; File='ProductPhoto.csv'; Delimiter="+|"; RowTerminator='&|'; IsWideChar=$false; HexColumns=@('ThumbNailPhoto', 'LargePhoto') }
        @{ Table='Production.ProductProductPhoto'; File='ProductProductPhoto.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # AI-generated photo mappings (links AI photos to products)
        @{ Table='Production.ProductProductPhoto'; File='ProductProductPhoto-ai.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        # Document has hierarchyid DocumentNode (hex-encoded), varbinary Document field (hex-encoded), and nvarchar DocumentSummary (hex-encoded to handle newlines)
        # Note: Document.csv uses &| as row terminator (not newline) because hex Document data spans multiple physical lines
        @{ Table='Production.Document'; File='Document.csv'; Delimiter="+|"; RowTerminator='&|'; IsWideChar=$false; HexColumns=@('DocumentNode', 'DocumentSummary', 'Document') }
        # ProductDocument references ProductIDs that all exist in Product.csv - load order ensures Product is loaded first
        @{ Table='Production.ProductDocument'; File='ProductDocument.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false; HexColumns=@('DocumentNode') }
        # Atomic overlay path, after original models, illustrations, products, documents, and their links.
        @{ ManufacturingOverlays=$true }
        @{ Table='Production.TransactionHistory'; File='TransactionHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.TransactionHistoryArchive'; File='TransactionHistoryArchive.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.WorkOrder'; File='WorkOrder.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Production.WorkOrderRouting'; File='WorkOrderRouting.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        
        # ===== SALES HISTORY =====
        @{ Table='Sales.SalesPersonQuotaHistory'; File='SalesPersonQuotaHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
        @{ Table='Sales.SalesTerritoryHistory'; File='SalesTerritoryHistory.csv'; Delimiter="`t"; RowTerminator="`n"; IsWideChar=$false }
    )
    
    $csvLoadSuccess = 0
    $csvLoadFailed = 0
    $csvLoadSkipped = 0
    
    Write-Log "  Total CSV files to process: $($csvLoadConfig.Count)"
    $csvProcessed = 0
    foreach ($config in $csvLoadConfig) {
        if ($config.ManufacturingOverlays) {
            $result = Import-ManufacturingOverlays -Connection $conn -SqlFolder $csvFolder
            Write-Log "Manufacturing overlays verified and committed: $($result | ConvertTo-Json -Compress -Depth 5)"
            continue
        }
        # Large generated files ship as <File>.gz (Git LFS); the resolver accepts either form.
        $csvPath = Resolve-SeedDataFile -Folder $csvFolder -FileName $config.File
        
        if (-not $csvPath) {
            Write-Log "  ⚠ CSV file not found: $(Join-Path $csvFolder $config.File) (or .gz) - Skipping"
            $csvLoadSkipped++
            continue
        }
        
        $elapsed = (Get-Date) - $scriptStartTime
        $csvProcessed++
        Write-Log "  [$csvProcessed/$($csvLoadConfig.Count)] [+$([math]::Floor($elapsed.TotalMinutes))m] Loading $($config.Table) from $($config.File)..."
        
        try {
            # Parse table name
            $tableParts = $config.Table -split '\.'
            if ($tableParts.Count -ne 2) {
                Write-Warning "    Invalid table name format - Skipping"
                $csvLoadSkipped++
                continue
            }
            $schemaName = $tableParts[0]
            $tableName = $tableParts[1]
            $isAiCsv = $config.File -match '-ai\.csv$' -or $config.File -eq 'ProductDescription-ai-translations.csv'
            
            # Schema script drops tables if they exist before create; we assume empty tables for CSV load.
            # Read CSV with proper encoding
            $encoding = if ($config.IsWideChar) { [System.Text.Encoding]::Unicode } else { [System.Text.Encoding]::UTF8 }
            $csvContent = Read-SeedDataText -Path $csvPath -Encoding $encoding
            
            # Detect Git LFS pointer: file was not pulled, so we cannot load real data
            if (Test-GitLfsPointerText $csvContent) {
                Write-Log "    ⚠ File appears to be a Git LFS pointer (actual CSV not present). Run 'git lfs pull' before building the seed-job image, then rebuild and re-run the seed job to load this file."
                $csvLoadSkipped++
                continue
            }
            
            # Parse CSV into DataTable
            $dataTable = New-Object System.Data.DataTable
            
            # Split into rows
            if ($config.RowTerminator -eq '&|') {
                # Split on &| which may be followed by optional newline characters
                $rows = $csvContent -split '&\|(?:\r?\n)?'
            }
            else {
                $rows = $csvContent -split [regex]::Escape($config.RowTerminator)
            }
            $rows = $rows.Where({ -not [string]::IsNullOrWhiteSpace($_) })
            
            # Handle multi-line CSVs where text fields contain embedded newlines.
            # Join continuation lines with the previous row until each row has the expected field count.
            if ($config.MultiLineJoin) {
                $delimiter = $config.Delimiter
                $joinedRows = [System.Collections.Generic.List[string]]::new()
                $currentRow = $null
                foreach ($row in $rows) {
                    if ($null -eq $currentRow) {
                        $currentRow = $row
                    }
                    else {
                        # Check if this line starts a new logical row (first field is a numeric ID)
                        $firstField = ($row -split [regex]::Escape($delimiter))[0]
                        if ($firstField -match '^\d+$') {
                            $joinedRows.Add($currentRow)
                            $currentRow = $row
                        }
                        else {
                            # Continuation line — append with newline to previous row
                            $currentRow += "`n" + $row
                        }
                    }
                }
                if ($null -ne $currentRow) { $joinedRows.Add($currentRow) }
                $rows = $joinedRows
            }
            
            if ($rows.Count -eq 0) {
                Write-Warning "    No data rows found - Skipping"
                $csvLoadSkipped++
                continue
            }
            
            # Check if this table has hierarchyid or geography columns (we'll handle these with INSERT statements)
            # Also use INSERT for tables with hex-encoded columns (varbinary/text with special handling)
            # Also use INSERT for tables with nchar/char columns (SqlBulkCopy cannot handle fixed-width char types)
            $cmd.CommandText = @"
SELECT COUNT(*) 
FROM INFORMATION_SCHEMA.COLUMNS 
WHERE TABLE_SCHEMA = '$schemaName' AND TABLE_NAME = '$tableName'
AND DATA_TYPE IN ('hierarchyid', 'geography', 'geometry', 'nchar', 'char')
"@
            $hasSpecialColumns = ($cmd.ExecuteScalar() -gt 0) -or ($config.HexColumns -and $config.HexColumns.Count -gt 0) -or ($config.Base64Columns -and $config.Base64Columns.Count -gt 0) -or ($config.VectorColumns -and $config.VectorColumns.Count -gt 0)
            
            # First, get ALL columns from the database to understand CSV structure
            $cmd.CommandText = @"
SELECT 
    c.COLUMN_NAME, 
    c.DATA_TYPE, 
    c.ORDINAL_POSITION,
    c.IS_NULLABLE,
    c.COLUMN_DEFAULT,
    COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsComputed') AS IsComputed,
    COLUMNPROPERTY(OBJECT_ID(c.TABLE_SCHEMA + '.' + c.TABLE_NAME), c.COLUMN_NAME, 'IsIdentity') AS IsIdentity
FROM INFORMATION_SCHEMA.COLUMNS c
WHERE c.TABLE_SCHEMA = '$schemaName' AND c.TABLE_NAME = '$tableName'
ORDER BY c.ORDINAL_POSITION
"@
            $reader = $cmd.ExecuteReader()
            $allColumns = @()
            $columns = @()
            $csvColumnIndex = 0
            
            while ($reader.Read()) {
                $colName = $reader['COLUMN_NAME']
                $colType = $reader['DATA_TYPE']
                $isNullable = $reader['IS_NULLABLE'] -eq 'YES'
                $colDefault = $reader['COLUMN_DEFAULT']
                $isComputed = $reader['IsComputed'] -eq 1
                $rawIdentity = $reader['IsIdentity']
                $isIdentity = ($rawIdentity -eq 1 -or $rawIdentity -eq $true -or [string]$rawIdentity -eq '1')
                
                # Track all columns for CSV parsing (to know CSV column positions)
                $allColumns += @{
                    Name = $colName
                    CSVIndex = $csvColumnIndex
                    IsComputed = $isComputed
                    IsIdentity = $isIdentity
                }
                $csvColumnIndex++
                
                # Only process non-computed columns for insertion (INCLUDE identity columns to preserve IDs from CSV)
                if (-not $isComputed) {
                    $columns += @{ 
                        Name = $colName
                        Type = $colType
                        IsNullable = $isNullable
                        Default = $colDefault
                        CSVIndex = $allColumns.Count - 1  # Track original CSV column position
                        IsIdentity = $isIdentity
                    }
                    
                    # Add column to DataTable with appropriate .NET type (include hierarchyid as string for INSERT method)
                    $netType = switch ($colType) {
                        'int' { [int] }
                        'bigint' { [long] }
                        'smallint' { [Int16] }
                        'tinyint' { [byte] }
                        'bit' { [bool] }
                        'decimal' { [decimal] }
                        'numeric' { [decimal] }
                        'money' { [decimal] }
                        'float' { [double] }
                        'datetime' { [datetime] }
                        'datetime2' { [datetime] }
                        'date' { [datetime] }
                        'uniqueidentifier' { [guid] }
                        'varbinary' { [byte[]] }
                        default { [string] }
                    }
                    $dataColumn = $dataTable.Columns.Add($colName, $netType)
                    # Allow DBNull for columns that use DB DEFAULT (even if NOT NULL in schema)
                    $dataColumn.AllowDBNull = $isNullable -or ($config.DefaultColumns -and $colName -in $config.DefaultColumns)
                }
            }
            $reader.Close()
            
            # If config specifies DefaultColumns, CSV has fewer columns - those use DB DEFAULT when inserting
            $defaultCols = @()
            if ($config.DefaultColumns) { $defaultCols = @($config.DefaultColumns) }
            $expectedCsvColumnCount = $allColumns.Count
            foreach ($col in $columns) { $col.UseDefault = $false }
            if ($defaultCols.Count -gt 0) {
                $csvIdx = 0
                foreach ($ac in $allColumns) {
                    if ($ac.Name -in $defaultCols) {
                        $ac.CSVIndex = -1
                    } else {
                        $ac.CSVIndex = $csvIdx++
                    }
                }
                foreach ($col in $columns) {
                    # Wrap in @() to prevent PowerShell's single-result unwrap: without @(), Where-Object
                    # returns the hashtable directly when there's exactly one match, and [0] then treats
                    # it as a hashtable key lookup (returning $null) instead of an array element access.
                    $col.CSVIndex = @($allColumns | Where-Object { $_.Name -eq $col.Name })[0].CSVIndex
                    $col.UseDefault = ($col.Name -in $defaultCols)
                }
                $expectedCsvColumnCount = $allColumns.Count - $defaultCols.Count
                Write-Log "    CSV has $expectedCsvColumnCount columns (using DB DEFAULT for: $($defaultCols -join ', '))"
            }
            
            # Parse CSV rows into DataTable
            $rowCount = 0
            $delimiter = $config.Delimiter
            
            # Track which columns we're actually loading (all columns now, including hierarchyid)
            $loadedColumns = $columns
            
            # For Production.ProductName, only insert rows whose ProductID exists in Production.Product (FK)
            $validProductIds = $null
            if ($schemaName -eq 'Production' -and $tableName -eq 'ProductName') {
                $cmd.CommandText = "SELECT ProductID FROM Production.Product"
                $readerProd = $cmd.ExecuteReader()
                $validProductIds = [System.Collections.Generic.HashSet[int]]::new()
                while ($readerProd.Read()) { $null = $validProductIds.Add([int]$readerProd['ProductID']) }
                $readerProd.Close()
                Write-Log "    Filtering to ProductIDs present in Production.Product ($($validProductIds.Count) products)"
            }
            
            # Hoisted out of the row loop: avoids a pipeline per row on large files.
            $columnNames = [string[]]@($columns | ForEach-Object { $_.Name })
            foreach ($row in $rows) {
                if ([string]::IsNullOrWhiteSpace($row)) { continue }
                
                $values = $row -split [regex]::Escape($delimiter)
                
                # Do NOT strip leading empty fields - an empty first field is legitimate data
                # (e.g., empty CultureID in Culture.csv, empty hierarchyid root in Document.csv).
                # BCP exports place delimiters BETWEEN fields; a leading delimiter means field[0] is empty/null.
                
                # Strip trailing empty fields (e.g. ProductReview.csv has two trailing tabs)
                $values = Remove-TrailingEmptyFields -Values $values
                
                $dataRow = $dataTable.NewRow()
                $dataTableColIndex = 0
                
                # Process only the columns we're inserting (skip IDENTITY/computed)
                for ($i = 0; $i -lt $columns.Count; $i++) {
                    $col = $columns[$i]
                    # Use the CSVIndex to get the correct value from the CSV (or use default for DefaultColumns)
                    if ($col.CSVIndex -lt 0) {
                        $val = $null  # Column uses DB DEFAULT - placeholder for row cell
                    } else {
                        # Guard against out-of-bounds: if CSV has fewer fields than expected,
                        # treat the missing field as null (will use column default or DBNull)
                        $raw = if ($col.CSVIndex -lt $values.Count) { $values[$col.CSVIndex] } else { $null }
                        $val = if ($null -ne $raw) { $raw.ToString().Trim() } else { $null }
                    }
                    
                    # Column uses DB DEFAULT - no value from CSV (use placeholder so non-nullable columns accept the row; INSERT will use DEFAULT/NULL)
                    if ($col.UseDefault) {
                        if ($col.IsNullable) {
                            $dataRow[$dataTableColIndex] = [DBNull]::Value
                        } else {
                            # Placeholder so DataTable accepts the row; INSERT builder will use DEFAULT
                            switch ($col.Type) {
                                'uniqueidentifier' { $dataRow[$dataTableColIndex] = [guid]::Empty }
                                'bit' { $dataRow[$dataTableColIndex] = $false }
                                'int' { $dataRow[$dataTableColIndex] = 0 }
                                'datetime' { $dataRow[$dataTableColIndex] = [datetime]::new(1900, 1, 1, 0, 0, 0) }
                                'datetime2' { $dataRow[$dataTableColIndex] = [datetime]::new(1900, 1, 1, 0, 0, 0) }
                                default { $dataRow[$dataTableColIndex] = [DBNull]::Value }
                            }
                        }
                        $dataTableColIndex++
                        continue
                    }
                    
                    # BCP with -w (Unicode) and -t delimiter may add & prefix to fields - remove it
                    if ($config.IsWideChar -and $null -ne $val -and $val.StartsWith('&')) {
                        $val = $val.Substring(1).Trim()
                    }
                    # Handle NULL values
                    $isNull = [string]::IsNullOrWhiteSpace($val) -or $val -in @('NULL', '\N', 'null')
                    
                    if ($isNull) {
                        if (-not $col.IsNullable) {
                            # Provide default values for non-nullable columns
                            switch ($col.Type) {
                                'bit' { $dataRow[$dataTableColIndex] = $false }
                                'int' {
                                    # Rating CHECK constraint (1-5): use 1 not 0 to satisfy constraint when value is missing
                                    $dataRow[$dataTableColIndex] = if ($col.Name -eq 'Rating') { 1 } else { 0 }
                                }
                                'bigint' { $dataRow[$dataTableColIndex] = 0 }
                                'smallint' { $dataRow[$dataTableColIndex] = 0 }
                                'tinyint' { $dataRow[$dataTableColIndex] = 0 }
                                'decimal' { $dataRow[$dataTableColIndex] = 0 }
                                'numeric' { $dataRow[$dataTableColIndex] = 0 }
                                'money' { $dataRow[$dataTableColIndex] = 0 }
                                'float' { $dataRow[$dataTableColIndex] = 0.0 }
                                { $_ -in @('datetime', 'datetime2', 'date') } { $dataRow[$dataTableColIndex] = [datetime]::new(1900, 1, 1, 0, 0, 0) }
                                'uniqueidentifier' { $dataRow[$dataTableColIndex] = [guid]::Empty }
                                default { $dataRow[$dataTableColIndex] = '' }
                            }
                        }
                        else {
                            $dataRow[$dataTableColIndex] = [DBNull]::Value
                        }
                    }
                    else {
                        try {
                            # Convert string value to appropriate type
                            switch ($col.Type) {
                                'bit' {
                                    $dataRow[$dataTableColIndex] = $val -in @('1', 'true', 'True', 'TRUE')
                                }
                                'int' {
                                    $parsed = [int]::Parse($val)
                                    # Production.ProductReview.Rating has CHECK (1-5); clamp to avoid constraint violation
                                    if ($schemaName -eq 'Production' -and $tableName -eq 'ProductReview' -and $col.Name -eq 'Rating') {
                                        if ($parsed -lt 1) { $parsed = 1 }; if ($parsed -gt 5) { $parsed = 5 }
                                    }
                                    $dataRow[$dataTableColIndex] = $parsed
                                }
                                'bigint' {
                                    $dataRow[$dataTableColIndex] = [long]::Parse($val)
                                }
                                'smallint' {
                                    $dataRow[$dataTableColIndex] = [Int16]::Parse($val)
                                }
                                'tinyint' {
                                    $dataRow[$dataTableColIndex] = [byte]::Parse($val)
                                }
                                'decimal' {
                                    $dataRow[$dataTableColIndex] = [decimal]::Parse($val)
                                }
                                'numeric' {
                                    $dataRow[$dataTableColIndex] = [decimal]::Parse($val)
                                }
                                'money' {
                                    $dataRow[$dataTableColIndex] = [decimal]::Parse($val)
                                }
                                'float' {
                                    $dataRow[$dataTableColIndex] = [double]::Parse($val)
                                }
                                'datetime' {
                                    # Handle extra fractional seconds (truncate to 3 digits for SQL Server datetime)
                                    if ($val -match '\.(\d{4,})') {
                                        $truncated = $val -replace '\.(\d{3})\d+', '.$1'
                                        $dataRow[$dataTableColIndex] = [datetime]::Parse($truncated)
                                    }
                                    else {
                                        try {
                                            $dataRow[$dataTableColIndex] = [datetime]::Parse($val)
                                        }
                                        catch {
                                            Write-Warning "Failed to parse datetime for column '$($col.Name)': Value=[$val], Length=$($val.Length), Chars=$([string]::Join(',', [char[]]$val))"
                                            throw
                                        }
                                    }
                                }
                                'datetime2' {
                                    # Handle extra fractional seconds (truncate to 7 digits for SQL Server)
                                    if ($val -match '\.(\d{8,})') {
                                        $truncated = $val -replace '\.(\d{7})\d+', '.$1'
                                        $dataRow[$dataTableColIndex] = [datetime]::Parse($truncated)
                                    }
                                    else {
                                        $dataRow[$dataTableColIndex] = [datetime]::Parse($val)
                                    }
                                }
                                'date' {
                                    $dataRow[$dataTableColIndex] = [datetime]::Parse($val)
                                }
                                'uniqueidentifier' {
                                    $dataRow[$dataTableColIndex] = [guid]::Parse($val)
                                }
                                'varbinary' {
                                    # Check if this column is base64-encoded (for embeddings from GraphQL API)
                                    if ($config.Base64Columns -and $col.Name -in $config.Base64Columns) {
                                        # Decode base64 string to byte array
                                        if ([string]::IsNullOrWhiteSpace($val)) {
                                            $dataRow[$dataTableColIndex] = [System.DBNull]::Value
                                        } else {
                                            $bytes = [Convert]::FromBase64String($val)
                                            $dataRow[$dataTableColIndex] = $bytes
                                        }
                                    }
                                    # Check if this column is hex-encoded (for large binary data exported via CONVERT)
                                    elseif ($config.HexColumns -and $col.Name -in $config.HexColumns) {
                                        # Decode hex string to byte array using helper function
                                        $bytes = Convert-HexStringToByteArray -HexString $val
                                        $dataRow[$dataTableColIndex] = $bytes
                                    }
                                    else {
                                        # Convert hex string to byte array (original logic for inline hex)
                                        $byteArray = New-Object byte[] ($val.Length / 2)
                                        for ($j = 0; $j -lt $val.Length; $j += 2) {
                                            $byteArray[$j / 2] = [Convert]::ToByte($val.Substring($j, 2), 16)
                                        }
                                        $dataRow[$dataTableColIndex] = $byteArray
                                    }
                                }
                                'vector' {
                                    # VECTOR columns contain JSON arrays of floats
                                    # Format: "[0.1,0.2,0.3,...]"
                                    if ([string]::IsNullOrWhiteSpace($val)) {
                                        $dataRow[$dataTableColIndex] = [System.DBNull]::Value
                                    } else {
                                        # Store as string - will use CAST(@Json AS VECTOR(1536)) in INSERT
                                        $dataRow[$dataTableColIndex] = $val
                                    }
                                }
                                'hierarchyid' {
                                    # Check if this column is hex-encoded (BCP export with CONVERT style 1)
                                    if ($config.HexColumns -and $col.Name -in $config.HexColumns) {
                                        # If value contains non-hex characters (raw binary from BCP), handle specially:
                                        # - Single null byte (\x00) = hierarchyid root node = empty hex string
                                        # - Other raw bytes: convert to hex representation
                                        if ($val -match '[^0-9A-Fa-f]') {
                                            $bytes = [System.Text.Encoding]::UTF8.GetBytes($val)
                                            if ($bytes.Count -eq 1 -and $bytes[0] -eq 0) {
                                                # Root node: hierarchyid root = 0x (empty binary)
                                                $val = ''
                                            }
                                            else {
                                                $val = ($bytes | ForEach-Object { $_.ToString('X2') }) -join ''
                                            }
                                        }
                                        # Store hex string for INSERT method (will use CAST(0x... AS hierarchyid))
                                        $dataRow[$dataTableColIndex] = $val
                                    }
                                    else {
                                        # Store as string for INSERT method (will use hierarchyid::Parse())
                                        $dataRow[$dataTableColIndex] = $val
                                    }
                                }
                                'geography' {
                                    # Store hex string as-is for INSERT method (will use geography::STGeomFromWKB())
                                    $dataRow[$dataTableColIndex] = $val
                                }
                                'geometry' {
                                    # Store hex string as-is for INSERT method (will use geometry::STGeomFromWKB())
                                    $dataRow[$dataTableColIndex] = $val
                                }
                                default {
                                    # Check if this column is hex-encoded (for multi-line text fields)
                                    if ($config.HexColumns -and $col.Name -in $config.HexColumns) {
                                        # Decode hex string back to Unicode text
                                        $bytes = Convert-HexStringToByteArray -HexString $val
                                        $decodedValue = [System.Text.Encoding]::Unicode.GetString($bytes)
                                        $dataRow[$dataTableColIndex] = $decodedValue
                                    }
                                    else {
                                        $dataRow[$dataTableColIndex] = $val
                                    }
                                }
                            }
                        }
                        catch {
                            # If conversion fails, use default or NULL
                            if (-not $col.IsNullable) {
                                switch ($col.Type) {
                                    'bit' { $dataRow[$dataTableColIndex] = $false }
                                    { $_ -in @('int', 'bigint', 'smallint', 'tinyint', 'decimal', 'numeric', 'money', 'float') } {
                                        # Rating on Production.ProductReview must be 1-5 (CHECK constraint); use 1 not 0 on parse failure
                                        $dataRow[$dataTableColIndex] = if ($col.Name -eq 'Rating') { 1 } else { 0 }
                                    }
                                    { $_ -in @('datetime', 'datetime2', 'date') } { $dataRow[$dataTableColIndex] = [datetime]::new(1900, 1, 1, 0, 0, 0) }
                                    'uniqueidentifier' { $dataRow[$dataTableColIndex] = [guid]::Empty }
                                    'varbinary' { $dataRow[$dataTableColIndex] = [byte[]]::new(0) }
                                    default { $dataRow[$dataTableColIndex] = '' }
                                }
                            }
                            else {
                                $dataRow[$dataTableColIndex] = [DBNull]::Value
                            }
                        }
                    }
                    
                    $dataTableColIndex++
                }
                # Skip placeholder/invalid row: Production.ProductDescription must not have ProductDescriptionID 0
                if ($schemaName -eq 'Production' -and $tableName -eq 'ProductDescription') {
                    $pidx = [array]::IndexOf($columnNames, 'ProductDescriptionID')
                    if ($pidx -ge 0) {
                        $pkVal = $dataRow[$pidx]
                        if ($null -ne $pkVal -and [int]$pkVal -eq 0) { continue }
                    }
                }
                # Skip placeholder/invalid row: Production.ProductReview must not have ProductReviewID 0
                if ($schemaName -eq 'Production' -and $tableName -eq 'ProductReview') {
                    $pidx = [array]::IndexOf($columnNames, 'ProductReviewID')
                    if ($pidx -ge 0) {
                        $pkVal = $dataRow[$pidx]
                        if ($null -ne $pkVal -and [int]$pkVal -eq 0) { continue }
                    }
                }
                # Skip ProductName rows whose ProductID is not in Production.Product (FK)
                if ($null -ne $validProductIds) {
                    $pidx = [array]::IndexOf($columnNames, 'ProductID')
                    if ($pidx -ge 0) {
                        $pidVal = $dataRow[$pidx]
                        if ($null -eq $pidVal -or -not $validProductIds.Contains([int]$pidVal)) { continue }
                    }
                }
                $dataTable.Rows.Add($dataRow)
                $rowCount++
                
                if ($rowCount % 10000 -eq 0) {
                    Write-Log "    ...parsed $rowCount rows"
                }
            }
            
            # Check if any column is an IDENTITY column (need to enable IDENTITY_INSERT)
            $hasIdentityColumn = $columns | Where-Object { $_.IsIdentity } | Measure-Object | Select-Object -ExpandProperty Count
            $hasIdentityColumn = $hasIdentityColumn -gt 0
            
            # Use different insert method depending on whether table has special columns, hex encoding, identity columns, or AI CSV files
            # SqlBulkCopy does NOT support IDENTITY_INSERT or idempotent inserts, so we must use batched INSERT for:
            # - Identity columns, special columns (hierarchyid, geography, etc.)
            # - AI CSV files (use INSERT...SELECT WHERE NOT EXISTS for idempotent load; no IF batch to avoid PowerShell parse errors)
            if ($hasSpecialColumns -or $hasIdentityColumn -or $isAiCsv) {
                # AI CSVs: try one bulk-staged, set-based upsert first (a few round trips instead of one per row).
                # Binary/spatial columns stay on the row path; any failure rolls back and falls back to it.
                $stagedEligible = $isAiCsv -and -not $config.HexColumns -and -not $config.Base64Columns -and
                    @($loadedColumns | Where-Object { $_.Type -in @('hierarchyid', 'geography', 'geometry', 'varbinary') }).Count -eq 0
                if ($stagedEligible) {
                    $cmd.Transaction = $null
                    $cmd.CommandText = @"
SELECT kcu.COLUMN_NAME
FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
  ON kcu.CONSTRAINT_SCHEMA = tc.CONSTRAINT_SCHEMA AND kcu.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
WHERE tc.TABLE_SCHEMA = '$schemaName' AND tc.TABLE_NAME = '$tableName' AND tc.CONSTRAINT_TYPE = 'PRIMARY KEY'
ORDER BY kcu.ORDINAL_POSITION
"@
                    $stagedKeys = [System.Collections.Generic.List[string]]::new()
                    $keyReader = $cmd.ExecuteReader()
                    try { while ($keyReader.Read()) { $stagedKeys.Add([string]$keyReader['COLUMN_NAME']) } }
                    finally { $keyReader.Close() }
                    if ($stagedKeys.Count -gt 0) {
                        try {
                            $stagedUpdate = ($config.UpdateIfExists -eq $true) -or ($config.File -eq 'ProductDescription-ai-translations.csv')
                            $staged = Invoke-SeedStagedUpsert -Connection $conn -Schema $schemaName -Table $tableName -Data $dataTable `
                                -Columns $loadedColumns -KeyColumns $stagedKeys.ToArray() -UpdateIfExists $stagedUpdate
                            $msg = "Successfully loaded $($staged.Inserted + $staged.Updated) rows set-based ($($staged.Inserted) inserted, $($staged.Updated) updated)"
                            if ($staged.Skipped -gt 0) { $msg += " ($($staged.Skipped) existing skipped)" }
                            Write-Log "    $msg"
                            $csvLoadSuccess++
                            $dataTable.Dispose()
                            continue
                        }
                        catch {
                            Write-Log "    Set-based load not possible ($($_.Exception.Message)); falling back to row-by-row INSERT"
                            $cmd.Transaction = $null
                        }
                    }
                }
                
                # Use batched INSERT statements for special tables (hierarchyid, geography, hex-encoded columns)
                Write-Log "    Inserting $rowCount rows using batched INSERT (special columns)..."
                
                # Fallback: explicitly detect identity columns from DB (COLUMNPROPERTY/reader can vary by driver)
                if (-not $hasIdentityColumn) {
                    $cmd.CommandText = @"
SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS c
WHERE c.TABLE_SCHEMA = '$schemaName' AND c.TABLE_NAME = '$tableName'
AND COLUMNPROPERTY(OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA)+'.'+QUOTENAME(c.TABLE_NAME)), c.COLUMN_NAME, 'IsIdentity') = 1
"@
                    $identityCount = $cmd.ExecuteScalar()
                    $hasIdentityColumn = $identityCount -gt 0
                }
                
                $batchSize = 100
                $insertedRows = 0
                $skippedRows = 0
                $updatedRows = 0
                $transaction = $conn.BeginTransaction()
                
                # Enable IDENTITY_INSERT if needed
                if ($hasIdentityColumn) {
                    $cmd.Transaction = $transaction
                    $cmd.CommandText = "SET IDENTITY_INSERT [$schemaName].[$tableName] ON"
                    $cmd.ExecuteNonQuery() | Out-Null
                }
                
                # Get primary key or unique constraint columns for idempotent inserts
                $cmd.Transaction = $transaction
                $cmd.CommandText = @"
SELECT COLUMN_NAME
FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
WHERE TABLE_SCHEMA = '$schemaName' AND TABLE_NAME = '$tableName'
AND CONSTRAINT_NAME LIKE 'PK_%' OR CONSTRAINT_NAME LIKE 'AK_%'
ORDER BY ORDINAL_POSITION
"@
                $pkReader = $cmd.ExecuteReader()
                $pkColumns = @()
                while ($pkReader.Read()) {
                    $pkColumns += $pkReader['COLUMN_NAME']
                }
                $pkReader.Close()
                
                $updateErrorLogged = $false
                try {
                    for ($batchStart = 0; $batchStart -lt $dataTable.Rows.Count; $batchStart += $batchSize) {
                        $batchEnd = [Math]::Min($batchStart + $batchSize, $dataTable.Rows.Count)
                        
                        # Build INSERT statement for this batch - use MERGE for AI CSV files to avoid duplicates
                        # Exclude UseDefault columns from the column list; SQL Server will apply their defaults
                        # automatically. Using the DEFAULT keyword in VALUES with IDENTITY_INSERT ON can trigger
                        # spurious CHECK constraint violations on adjacent columns (e.g. CK_ProductReview_Rating).
                        $insertColumns = $loadedColumns | Where-Object { -not $_.UseDefault }
                        $columnList = ($insertColumns | ForEach-Object { "[$($_.Name)]" }) -join ', '
                        
                        # For AI CSV files with PK, use parameterized INSERT...SELECT WHERE NOT EXISTS (no IF batch)
                        if ($isAiCsv -and $pkColumns.Count -gt 0) {
                            if ($batchStart -eq 0) { Write-Log "    Using parameterized INSERT...SELECT for idempotent load (version $ScriptVersion)" }
                            $doUpdateIfExists = ($config.UpdateIfExists -eq $true) -or ($config.File -eq 'ProductDescription-ai-translations.csv')
                            for ($r = $batchStart; $r -lt $batchEnd; $r++) {
                                $row = $dataTable.Rows[$r]
                                $values = @()
                                
                                # Build WHERE clause for existence check using primary/unique key
                                $whereConditions = @()
                                foreach ($pkCol in $pkColumns) {
                                    $colIndex = ($loadedColumns | Where-Object { $_.Name -eq $pkCol }).CSVIndex
                                    if ($null -ne $colIndex) {
                                        $pkValue = $row[$loadedColumns.IndexOf(($loadedColumns | Where-Object { $_.Name -eq $pkCol }))]
                                        $col = $loadedColumns | Where-Object { $_.Name -eq $pkCol }
                                        
                                        if ($pkValue -is [DBNull] -or $null -eq $pkValue) {
                                            $whereConditions += "[$pkCol] IS NULL"
                                        }
                                        elseif ($col.Type -in @('varchar', 'nvarchar', 'char', 'nchar', 'text', 'ntext', 'uniqueidentifier')) {
                                            $escapedVal = $pkValue.ToString().Replace("'", "''")
                                            $whereConditions += "[$pkCol] = N'$escapedVal'"
                                        }
                                        else {
                                            $whereConditions += "[$pkCol] = $($pkValue.ToString())"
                                        }
                                    }
                                }
                                
                                # Build INSERT: use parameterized INSERT...SELECT (no IF) to avoid "if" parse errors; omit UseDefault columns so SELECT has no DEFAULT
                                $insertColumnListParam = @()
                                $selectPlaceholdersParam = @()
                                $insertParamValues = @()
                                $values = @()
                                $paramIdx = 0
                                $canParameterize = @('int', 'bigint', 'smallint', 'tinyint', 'bit', 'datetime', 'datetime2', 'date', 'time', 'datetimeoffset', 'nvarchar', 'varchar', 'nchar', 'char', 'uniqueidentifier', 'decimal', 'numeric', 'money', 'float', 'real')
                                for ($c = 0; $c -lt $loadedColumns.Count; $c++) {
                                    $col = $loadedColumns[$c]
                                    $value = $row[$c]
                                    if ($col.UseDefault) {
                                        $defaultOrNull = if ($col.Default -and [string]::IsNullOrWhiteSpace($col.Default) -eq $false) { "DEFAULT" } else { "NULL" }
                                        $values += $defaultOrNull
                                        continue
                                    }
                                    $insertColumnListParam += "[$($col.Name)]"
                                    if ($col.Type -in $canParameterize -and ($null -eq $value -or $value -is [DBNull] -or $value -is [string] -or $value -is [DateTime] -or $value -is [decimal] -or $value -is [Guid] -or ($null -ne $value -and $value.GetType().IsPrimitive))) {
                                        if ($col.Name -in $pkColumns) {
                                            $pkIdx = [array]::IndexOf($pkColumns, $col.Name)
                                            $selectPlaceholdersParam += "@pk$pkIdx"
                                        } else {
                                            $selectPlaceholdersParam += "@ins$paramIdx"
                                            $insVal = if ($null -eq $value -or $value -is [DBNull]) { [DBNull]::Value } else { $value }
                                            $insertParamValues += $insVal
                                            $paramIdx++
                                        }
                                        $values += "NULL"
                                    }
                                    else {
                                        if ($value -is [DBNull] -or $null -eq $value) { $lit = "NULL" }
                                        elseif ($col.Type -eq 'hierarchyid') { $lit = "CAST(0x$($value.ToString()) AS hierarchyid)" }
                                        elseif ($col.Type -eq 'geography') { $lit = "CAST(0x$($value.ToString()) AS geography)" }
                                        elseif ($col.Type -eq 'geometry') { $lit = "CAST(0x$($value.ToString()) AS geometry)" }
                                        elseif ($col.Type -eq 'varbinary') { $hexStr = ($value | ForEach-Object { $_.ToString('X2') }) -join ''; $lit = "0x$hexStr" }
                                        elseif ($col.Type -eq 'vector') { $escapedVal = $value.ToString().Replace("'", "''"); $lit = "CAST(N'$escapedVal' AS VECTOR(1536))" }
                                        elseif ($col.Type -in @('varchar', 'nvarchar', 'char', 'nchar', 'text', 'ntext', 'uniqueidentifier', 'xml')) { $escapedVal = $value.ToString().Replace("'", "''"); $lit = "N'$escapedVal'" }
                                        elseif ($col.Type -eq 'bit') { $bitVal = if ($value) { '1' } else { '0' }; $lit = $bitVal }
                                        elseif ($col.Type -in @('datetime', 'datetime2', 'date', 'time', 'datetimeoffset')) {
                                            if ($col.Type -eq 'date') { $dateStr = ([datetime]$value).ToString('yyyy-MM-dd') }
                                            elseif ($col.Type -eq 'datetime') { $dateStr = ([datetime]$value).ToString('yyyy-MM-dd HH:mm:ss.fff') }
                                            else { $dateStr = ([datetime]$value).ToString('yyyy-MM-dd HH:mm:ss.fffffff') }
                                            $lit = "'$dateStr'"
                                        }
                                        else { $lit = $value.ToString() }
                                        $selectPlaceholdersParam += $lit
                                        $values += $lit
                                    }
                                }
                                $whereParamParts = @()
                                $whereParamValues = @()
                                $pkIdx = 0
                                foreach ($pkCol in $pkColumns) {
                                    $colIdx = [array]::IndexOf(($loadedColumns | ForEach-Object { $_.Name }), $pkCol)
                                    if ($colIdx -ge 0) {
                                        $whereParamParts += "[$pkCol] = @pk$pkIdx"
                                        $whereParamValues += $row[$colIdx]
                                        $pkIdx++
                                    }
                                }
                                $insertColList = $insertColumnListParam -join ', '
                                $insertSql = "INSERT INTO [$schemaName].[$tableName] ($insertColList) SELECT " + ($selectPlaceholdersParam -join ', ') + " FROM (SELECT 1 AS _d) AS _t WHERE NOT EXISTS (SELECT 1 FROM [$schemaName].[$tableName] WHERE " + ($whereParamParts -join ' AND ') + ")"
                                $cmd.Transaction = $transaction
                                $cmd.CommandText = $insertSql
                                $cmd.Parameters.Clear()
                                for ($i = 0; $i -lt $whereParamValues.Count; $i++) {
                                    $v = $whereParamValues[$i]
                                    $pval = if ($null -eq $v -or $v -is [DBNull]) { [DBNull]::Value } else { $v }
                                    $null = $cmd.Parameters.AddWithValue("@pk$i", $pval)
                                }
                                for ($i = 0; $i -lt $insertParamValues.Count; $i++) {
                                    $null = $cmd.Parameters.AddWithValue("@ins$i", $insertParamValues[$i])
                                }
                                try {
                                    $affected = $cmd.ExecuteNonQuery()
                                    $cmd.Parameters.Clear()
                                    if ($affected -gt 0) {
                                        $insertedRows++
                                    } else {
                                        # Row already exists: update non-PK columns if config requests it (e.g. translations)
                                        if ($doUpdateIfExists -and $pkColumns.Count -gt 0) {
                                            $setParts = @()
                                            $setParamValues = @()
                                            $paramIdx = 0
                                            for ($c = 0; $c -lt $loadedColumns.Count; $c++) {
                                                $col = $loadedColumns[$c]
                                                if ($col.Name -in $pkColumns -or $col.UseDefault) { continue }
                                                $setParts += "[$($col.Name)] = @set$paramIdx"
                                                $setParamValues += $row[$c]
                                                $paramIdx++
                                            }
                                            if ($setParts.Count -gt 0) {
                                                $whereParamParts = @()
                                                $whereParamValues = @()
                                                $pkIdx = 0
                                                foreach ($pkCol in $pkColumns) {
                                                    $colIdx = [array]::IndexOf(($loadedColumns | ForEach-Object { $_.Name }), $pkCol)
                                                    if ($colIdx -ge 0) {
                                                        $whereParamParts += "[$pkCol] = @pk$pkIdx"
                                                        $whereParamValues += $row[$colIdx]
                                                        $pkIdx++
                                                    }
                                                }
                                                $updateSql = "UPDATE [$schemaName].[$tableName] SET " + ($setParts -join ', ') + " WHERE " + ($whereParamParts -join ' AND ')
                                                $cmd.CommandText = $updateSql
                                                $cmd.Parameters.Clear()
                                                for ($i = 0; $i -lt $setParamValues.Count; $i++) {
                                                    $val = $setParamValues[$i]
                                                    $paramVal = if ($null -eq $val -or $val -is [DBNull]) { [DBNull]::Value } else { $val }
                                                    $null = $cmd.Parameters.AddWithValue("@set$i", $paramVal)
                                                }
                                                for ($i = 0; $i -lt $whereParamValues.Count; $i++) {
                                                    $val = $whereParamValues[$i]
                                                    $paramVal = if ($null -eq $val -or $val -is [DBNull]) { [DBNull]::Value } else { $val }
                                                    $null = $cmd.Parameters.AddWithValue("@pk$i", $paramVal)
                                                }
                                                try {
                                                    $cmd.ExecuteNonQuery() | Out-Null
                                                    $updatedRows++
                                                } catch {
                                                    if (-not $updateErrorLogged) {
                                                        Write-Log "    Update failed (first row): $($_.Exception.Message)"
                                                        $updateErrorLogged = $true
                                                    }
                                                    $skippedRows++
                                                }
                                                $cmd.Parameters.Clear()
                                            } else {
                                                $skippedRows++
                                            }
                                        } else {
                                            $skippedRows++
                                        }
                                    }
                                }
                                catch {
                                    # If we still get duplicate errors, just skip this row
                                    if (-not $updateErrorLogged) {
                                        Write-Log "    Insert/Update failed (first row): $($_.Exception.Message)"
                                        if ($_.ScriptStackTrace) { Write-Log "    Stack: $($_.ScriptStackTrace)" }
                                        $updateErrorLogged = $true
                                    }
                                    $skippedRows++
                                }
                                
                                $processed = $insertedRows + $updatedRows + $skippedRows
                                if ($processed % 500 -eq 0) {
                                    $msg = "    ...processed $processed rows ($insertedRows inserted, $updatedRows updated, $skippedRows skipped)"
                                    Write-Log $msg
                                }
                            }
                        }
                        else {
                            # Original batch insert logic for non-AI CSV files
                            $insertSql = "INSERT INTO [$schemaName].[$tableName] ($columnList) VALUES "
                            
                            $valuesClauses = @()
                            for ($r = $batchStart; $r -lt $batchEnd; $r++) {
                                $row = $dataTable.Rows[$r]
                                $values = @()
                            
                            for ($c = 0; $c -lt $loadedColumns.Count; $c++) {
                                $col = $loadedColumns[$c]
                                $value = $row[$c]
                                
                                if ($col.UseDefault) {
                                    # Column excluded from INSERT column list - skip value entirely
                                    continue
                                }
                                elseif ($value -is [DBNull] -or $null -eq $value) {
                                    $values += "NULL"
                                }
                                elseif ($col.Type -eq 'hierarchyid') {
                                    # hierarchyid in CSV is hex-encoded binary, convert to binary format
                                    # Format: CAST(0x6AC0 AS hierarchyid)
                                    $values += "CAST(0x$($value.ToString()) AS hierarchyid)"
                                }
                                elseif ($col.Type -eq 'geography') {
                                    # geography in CSV is hex-encoded in SQL Server's internal format
                                    # Use direct CAST from varbinary to geography
                                    $values += "CAST(0x$($value.ToString()) AS geography)"
                                }
                                elseif ($col.Type -eq 'geometry') {
                                    # geometry in CSV is hex-encoded in SQL Server's internal format
                                    # Use direct CAST from varbinary to geometry
                                    $values += "CAST(0x$($value.ToString()) AS geometry)"
                                }
                                elseif ($col.Type -eq 'varbinary') {
                                    # Convert byte array to hex string with 0x prefix
                                    $hexStr = ($value | ForEach-Object { $_.ToString('X2') }) -join ''
                                    $values += "0x$hexStr"
                                }
                                elseif ($col.Type -eq 'vector') {
                                    # VECTOR columns need CAST from JSON string
                                    $escapedVal = $value.ToString().Replace("'", "''")
                                    $values += "CAST(N'$escapedVal' AS VECTOR(1536))"
                                }
                                elseif ($col.Type -in @('varchar', 'nvarchar', 'char', 'nchar', 'text', 'ntext', 'uniqueidentifier', 'xml')) {
                                    # Escape single quotes
                                    $escapedVal = $value.ToString().Replace("'", "''")
                                    $values += "N'$escapedVal'"
                                }
                                elseif ($col.Type -eq 'bit') {
                                    $values += if ($value) { '1' } else { '0' }
                                }
                                elseif ($col.Type -in @('datetime', 'datetime2', 'date', 'time', 'datetimeoffset')) {
                                    # Format datetime based on column type precision
                                    if ($col.Type -eq 'date') {
                                        $dateStr = ([datetime]$value).ToString('yyyy-MM-dd')
                                    }
                                    elseif ($col.Type -eq 'datetime') {
                                        # datetime has 3 digit precision (milliseconds)
                                        $dateStr = ([datetime]$value).ToString('yyyy-MM-dd HH:mm:ss.fff')
                                    }
                                    else {
                                        # datetime2, time, datetimeoffset have 7 digit precision
                                        $dateStr = ([datetime]$value).ToString('yyyy-MM-dd HH:mm:ss.fffffff')
                                    }
                                    $values += "'$dateStr'"
                                }
                                else {
                                    # Numeric types
                                    $values += $value.ToString()
                                }
                            }
                            
                            $valuesClauses += "(" + ($values -join ', ') + ")"
                        }
                        
                        $insertSql += ($valuesClauses -join ",`n")
                        
                        $cmd.Transaction = $transaction
                        $cmd.CommandText = $insertSql
                        $cmd.ExecuteNonQuery() | Out-Null
                        
                        $insertedRows += ($batchEnd - $batchStart)
                        
                        if ($insertedRows % 1000 -eq 0) {
                            Write-Log "    ...inserted $insertedRows rows"
                        }
                        }
                    }
                    
                    # Disable IDENTITY_INSERT if it was enabled
                    if ($hasIdentityColumn) {
                        $cmd.CommandText = "SET IDENTITY_INSERT [$schemaName].[$tableName] OFF"
                        $cmd.ExecuteNonQuery() | Out-Null
                    }
                    
                    $transaction.Commit()
                    $loadedCount = $insertedRows + $updatedRows
                    $msg = "Successfully loaded $loadedCount rows"
                    if ($insertedRows -gt 0 -and $updatedRows -gt 0) { $msg += " ($insertedRows inserted, $updatedRows updated)" }
                    elseif ($updatedRows -gt 0) { $msg += " ($updatedRows updated)" }
                    if ($skippedRows -gt 0) { $msg += " ($skippedRows duplicates skipped)" }
                    Write-Log "    $msg"
                    $csvLoadSuccess++
                }
                catch {
                    $transaction.Rollback()
                    throw
                }
                finally {
                    if ($hasIdentityColumn) {
                        $cmd.Transaction = $null
                        try {
                            $cmd.CommandText = "SET IDENTITY_INSERT [$schemaName].[$tableName] OFF"
                            $cmd.ExecuteNonQuery() | Out-Null
                        } catch { }
                    }
                    $cmd.Transaction = $null
                }
            }
            else {
                # Use SqlBulkCopy for fast insert (tables without special columns or identity columns)
                Write-Log "    Bulk inserting $rowCount rows..."
                
                $bulkCopy = New-Object Microsoft.Data.SqlClient.SqlBulkCopy($conn)
                $bulkCopy.DestinationTableName = "[$schemaName].[$tableName]"
                $bulkCopy.BatchSize = 5000
                $bulkCopy.BulkCopyTimeout = 300
                
                # Map columns
                foreach ($col in $loadedColumns) {
                    $null = $bulkCopy.ColumnMappings.Add($col.Name, $col.Name)
                }
                
                $bulkCopy.WriteToServer($dataTable)
                $bulkCopy.Close()
                
                Write-Log "    Successfully loaded $rowCount rows"
                $csvLoadSuccess++
            }
        }
        catch {
            Write-Log "    ✗ Failed to load $($config.Table) from $($config.File): $($_.Exception.Message)"
            if ($_.Exception.InnerException) {
                Write-Log "    Inner: $($_.Exception.InnerException.Message)"
            }
            Write-Log "    Error type: $($_.Exception.GetType().FullName)"
            if ($_.ScriptStackTrace) {
                $stackLines = $_.ScriptStackTrace -split "`n"
                foreach ($line in $stackLines | Select-Object -First 5) {
                    Write-Log "    at $line"
                }
            }
            $csvLoadFailed++
        }
    }
    
$elapsed = (Get-Date) - $scriptStartTime
Write-Log "`nCSV Data Loading Summary: [+$([math]::Floor($elapsed.TotalMinutes))m]"
    Write-Log "  - $csvLoadSuccess tables loaded successfully"
    Write-Log "  - $csvLoadFailed tables failed to load"
    Write-Log "  - $csvLoadSkipped tables skipped"
    
    # CSV loading summary
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] CSV Data Loading Complete"
    Write-Log "  ✓ Successfully loaded: $csvLoadSuccess tables"
    Write-Log "  ⊙ Skipped (file not found / no data): $csvLoadSkipped tables"
    if ($csvLoadFailed -gt 0) {
        Write-Log "  ✗ Failed: $csvLoadFailed tables"
    }

    # Post-load updates from generated CSVs: each file is parsed into a de-duplicated table (last row per key
    # wins, matching the former row-by-row order), applied with one staged set-based UPDATE, and falls back to
    # per-row parameterized UPDATEs if the set-based statement cannot run.
    function Invoke-SeedFileUpdate {
        param(
            [string] $FileName, [string] $Label, [string] $KeyColumn,
            [System.Data.DataTable] $Data, [string] $StageDefinition, [string] $StagedSql, [string] $RowSql,
            [switch] $QuietRowErrors
        )
        if ($Data.Rows.Count -eq 0) { Write-Log "  No rows found in $FileName"; return }
        try {
            $applied = Invoke-SeedStagedUpdate -Connection $conn -Data $Data -StageDefinition $StageDefinition -UpdateSql $StagedSql
            Write-Log "  Applied $applied $Label updates from $FileName (set-based)"
            return
        }
        catch {
            Write-Log "  Set-based $Label update not possible ($($_.Exception.Message)); applying row by row"
        }
        $cmd.Transaction = $null
        $cmd.CommandText = $RowSql
        $applied = 0
        foreach ($row in $Data.Rows) {
            $cmd.Parameters.Clear()
            foreach ($column in $Data.Columns) { $null = $cmd.Parameters.AddWithValue("@$($column.ColumnName)", $row[$column]) }
            try {
                if ($cmd.ExecuteNonQuery() -gt 0) { $applied++ }
            } catch {
                if (-not $QuietRowErrors) { Write-Log "  Warning: $Label update failed for $KeyColumn $($row[$KeyColumn]) : $($_.Exception.Message)" }
            }
        }
        $cmd.Parameters.Clear()
        Write-Log "  Applied $applied $Label updates from $FileName"
    }

    # Parses "<int id>\t<embedding json>[\t<modified date>]" rows (header skipped) into Id/Emb/Mod.
    function Read-SeedEmbeddingTable {
        param([string] $Path)
        $byId = [System.Collections.Generic.Dictionary[int, object[]]]::new()
        $lines = (Read-SeedDataText -Path $Path) -split '\r?\n'
        for ($i = 1; $i -lt $lines.Count; $i++) {
            if ([string]::IsNullOrWhiteSpace($lines[$i])) { continue }
            $parts = $lines[$i] -split "`t", 3
            $id = 0
            if ($parts.Count -lt 2 -or -not [int]::TryParse($parts[0].Trim(), [ref]$id) -or $id -eq 0) { continue }
            $mod = [DateTime]::UtcNow
            if ($parts.Count -ge 3 -and -not [string]::IsNullOrWhiteSpace($parts[2])) {
                $parsedMod = [DateTime]::MinValue
                if ([DateTime]::TryParse($parts[2].Trim(), [ref]$parsedMod)) { $mod = $parsedMod }
            }
            $byId[$id] = @($id, $parts[1].Trim(), $mod)
        }
        $table = [System.Data.DataTable]::new()
        $null = $table.Columns.Add('Id', [int]); $null = $table.Columns.Add('Emb', [string]); $null = $table.Columns.Add('Mod', [datetime])
        foreach ($values in $byId.Values) { $null = $table.Rows.Add($values) }
        return ,$table
    }

    # Apply ProductDescription embeddings from source API CSV (updates existing rows only).
    # Build the CSV with: scripts/data-management/export-ai-seed-data.py description-embeddings
    $embeddingsFromSourcePath = Resolve-SeedDataFile -Folder $csvFolder -FileName 'ProductDescription-ai-embeddings.csv'
    if ($embeddingsFromSourcePath) {
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Applying ProductDescription embeddings from source API CSV..."
        Invoke-SeedFileUpdate -FileName 'ProductDescription-ai-embeddings.csv' -Label 'ProductDescription embedding' -KeyColumn 'Id' `
            -Data (Read-SeedEmbeddingTable -Path $embeddingsFromSourcePath) `
            -StageDefinition '[Id] int NOT NULL PRIMARY KEY, [Emb] nvarchar(max) NOT NULL, [Mod] datetime NOT NULL' `
            -StagedSql 'UPDATE d SET DescriptionEmbedding = CAST(s.Emb AS VECTOR(1536)), ModifiedDate = s.Mod FROM Production.ProductDescription d INNER JOIN #seed_update_stage s ON d.ProductDescriptionID = s.Id' `
            -RowSql 'UPDATE Production.ProductDescription SET DescriptionEmbedding = CAST(@Emb AS VECTOR(1536)), ModifiedDate = @Mod WHERE ProductDescriptionID = @Id'
    }

    # Apply ProductReview UserID from ProductReview-ai-UserID.csv (assigns random Individual Person IDs to reviews).
    # Generate with: node scripts/utilities/generate-product-review-userids.js (requires API_URL pointing at DAB).
    $productReviewUserIDPath = Resolve-SeedDataFile -Folder $csvFolder -FileName 'ProductReview-ai-UserID.csv'
    if ($productReviewUserIDPath) {
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Applying ProductReview UserID from ProductReview-ai-UserID.csv..."
        $userByReview = [System.Collections.Generic.Dictionary[int, int]]::new()
        $lines = (Read-SeedDataText -Path $productReviewUserIDPath) -split '\r?\n'
        for ($i = 1; $i -lt $lines.Count; $i++) {
            if ([string]::IsNullOrWhiteSpace($lines[$i])) { continue }
            $parts = $lines[$i] -split "`t", 2
            $rid = 0; $uid = 0
            if ($parts.Count -lt 2 -or -not [int]::TryParse($parts[0].Trim(), [ref]$rid) -or -not [int]::TryParse($parts[1].Trim(), [ref]$uid)) { continue }
            $userByReview[$rid] = $uid
        }
        $userTable = [System.Data.DataTable]::new()
        $null = $userTable.Columns.Add('Rid', [int]); $null = $userTable.Columns.Add('Uid', [int])
        foreach ($pair in $userByReview.GetEnumerator()) { $null = $userTable.Rows.Add($pair.Key, $pair.Value) }
        # Reviews whose person is not seeded are left unassigned (the FK would reject them), as before.
        Invoke-SeedFileUpdate -FileName 'ProductReview-ai-UserID.csv' -Label 'ProductReview UserID' -KeyColumn 'Rid' -QuietRowErrors `
            -Data $userTable `
            -StageDefinition '[Rid] int NOT NULL PRIMARY KEY, [Uid] int NOT NULL' `
            -StagedSql 'UPDATE r SET UserID = s.Uid, ModifiedDate = GETDATE() FROM Production.ProductReview r INNER JOIN #seed_update_stage s ON r.ProductReviewID = s.Rid WHERE EXISTS (SELECT 1 FROM Person.Person p WHERE p.BusinessEntityID = s.Uid)' `
            -RowSql 'UPDATE Production.ProductReview SET UserID = @Uid, ModifiedDate = GETDATE() WHERE ProductReviewID = @Rid'
    }

    # Apply CommentsEmbedding for the 4 original AdventureWorks ProductReview records.
    # These rows are seeded from ProductReview.csv with CommentsEmbedding left NULL because
    # the hex-encoded comments cannot be embedded at bulk-insert time.
    # Generate this file with: scripts/generators/generate-original-review-embeddings.sh
    $reviewEmbeddingsPath = Resolve-SeedDataFile -Folder $csvFolder -FileName 'ProductReview-ai-Embeddings.csv'
    if ($reviewEmbeddingsPath) {
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Applying ProductReview embeddings from ProductReview-ai-Embeddings.csv..."
        Invoke-SeedFileUpdate -FileName 'ProductReview-ai-Embeddings.csv' -Label 'ProductReview embedding' -KeyColumn 'Id' `
            -Data (Read-SeedEmbeddingTable -Path $reviewEmbeddingsPath) `
            -StageDefinition '[Id] int NOT NULL PRIMARY KEY, [Emb] nvarchar(max) NOT NULL, [Mod] datetime NOT NULL' `
            -StagedSql 'UPDATE r SET CommentsEmbedding = CAST(s.Emb AS VECTOR(1536)), ModifiedDate = s.Mod FROM Production.ProductReview r INNER JOIN #seed_update_stage s ON r.ProductReviewID = s.Id WHERE r.CommentsEmbedding IS NULL' `
            -RowSql 'UPDATE Production.ProductReview SET CommentsEmbedding = CAST(@Emb AS VECTOR(1536)), ModifiedDate = @Mod WHERE ProductReviewID = @Id AND CommentsEmbedding IS NULL'
    }

    # Remove any stray ProductDescriptionID 0 row (placeholder from malformed CSV or parse fallback)
    try {
        $cmd.CommandText = "DELETE FROM Production.ProductDescription WHERE ProductDescriptionID = 0"
        $deleted = $cmd.ExecuteNonQuery()
        if ($deleted -gt 0) { Write-Log "  Removed $deleted placeholder row(s) (ProductDescriptionID = 0)" }
    } catch { }

    # Remove any stray ProductReviewID 0 row (parse-error fallback from a failed seed run)
    try {
        $cmd.CommandText = "DELETE FROM Production.ProductReview WHERE ProductReviewID = 0"
        $deleted = $cmd.ExecuteNonQuery()
        if ($deleted -gt 0) { Write-Log "  Removed $deleted placeholder row(s) (ProductReviewID = 0)" }
    } catch { }

    # Log ProductDescription embedding coverage (after applying source CSV if present)
    try {
        $cmd.CommandText = "SELECT SUM(CASE WHEN DescriptionEmbedding IS NOT NULL THEN 1 ELSE 0 END) AS WithEmb, SUM(CASE WHEN DescriptionEmbedding IS NULL THEN 1 ELSE 0 END) AS MissingEmb, COUNT(*) AS Total FROM Production.ProductDescription"
        $cmd.Transaction = $null
        $rd = $cmd.ExecuteReader()
        if ($rd.Read()) {
            $withEmb = [int64]($rd.GetValue(0)); $missEmb = [int64]($rd.GetValue(1)); $tot = [int64]($rd.GetValue(2))
            $rd.Close()
            Write-Log "  ProductDescription embeddings: $withEmb with embedding, $missEmb missing (of $tot total). Backfill NULLs via GenerateProductEmbeddings if needed."
        } else { $rd.Close() }
    } catch {
        # Non-fatal: schema or table may differ
    }

    # Remove placeholder image (ProductPhotoID 1 "no image available") from product-photo mappings.
    # This must run AFTER ProductProductPhoto.csv and ProductProductPhoto-ai.csv are loaded;
    # AdventureWorks-AI.sql used to run this before any CSV load (empty table), so it had no effect.
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Removing placeholder ProductPhotoID 1 and setting Primary photo..."
    try {
        $cmd.CommandText = "DELETE FROM [Production].[ProductProductPhoto] WHERE [ProductPhotoID] = 1"
        $deleted = $cmd.ExecuteNonQuery()
        Write-Log "  Removed $deleted ProductProductPhoto row(s) referencing placeholder image (ProductPhotoID 1)"
        $cmd.CommandText = @"
WITH RankedPhotos AS (
    SELECT ProductID, ProductPhotoID,
           ROW_NUMBER() OVER (PARTITION BY ProductID ORDER BY ModifiedDate DESC) AS PhotoRank
    FROM [Production].[ProductProductPhoto]
)
UPDATE pp
SET pp.[Primary] = CASE WHEN rp.PhotoRank = 1 THEN 1 ELSE 0 END
FROM [Production].[ProductProductPhoto] pp
INNER JOIN RankedPhotos rp ON pp.ProductID = rp.ProductID AND pp.ProductPhotoID = rp.ProductPhotoID
"@
        $null = $cmd.ExecuteNonQuery()
        Write-Log "  Updated Primary flag: most recent photo set as Primary for all products"
    } catch {
        Write-Warning "  Placeholder photo cleanup failed: $($_.Exception.Message)"
    }
    
    # -------------------------------------------------------------------------
    # Demo portal logins: give EXISTING AdventureWorks employees a known password
    # so each portal can be demonstrated with a realistic, least-privilege account.
    # The api-mcp authorization server derives the role from the employee's current
    # department (HumanResources.EmployeeDepartmentHistory), and each portal only
    # accepts its own user category:
    #
    #   Business Management   ken0@adventure-works.com     / Admin1234!
    #     Ken Sánchez, Chief Executive Officer (dept 16 Executive)  -> executive-admin
    #   Business Management   jean0@adventure-works.com    / ItAdmin1234!
    #     Jean Trenary, Information Services Manager (dept 11)      -> it-admin
    #   Business Management   wendy0@adventure-works.com   / Finance1234!
    #     Wendy Kahn, Finance Manager (dept 10)                      -> finance-admin
    #   Business Management   paula0@adventure-works.com   / People1234!
    #     Paula Barreto de Mattos, Human Resources Manager (dept 9)  -> hr-admin
    #   Business Management   brian3@adventure-works.com   / Sales1234!
    #     Brian Welcker, Vice President of Sales (dept 3)            -> sales-admin
    #   Business Management   david0@adventure-works.com   / Marketing1234!
    #     David Bradley, Marketing Manager (dept 4)                  -> marketing-admin
    #   Business Management   sheela0@adventure-works.com  / Purchasing1234!
    #     Sheela Word, Purchasing Manager (dept 5)                   -> inventory-admin
    #   Manufacturing portal  peter0@adventure-works.com  / Factory1234!
    #     Peter Krebs, Production Control Manager (dept 8)        -> manufacturing-engineer
    #
    # Algorithm mirrors PasswordService.cs exactly:
    #   SaltSize=6, HashSize=96, Iterations=100000, SHA256
    # Fixed salt bytes "AWDemo" (0x41,0x57,0x44,0x65,0x6D,0x6F) -> base64 "QVdEZW1v"
    # The original AdventureWorks password hashes are incompatible with this
    # verifier, so seeded users can only sign in once a compatible hash is set here.
    # -------------------------------------------------------------------------
    Write-Log "`nSeeding demo portal logins (business management personas and Peter Krebs = manufacturing)..."
    $demoSaltB64 = 'QVdEZW1v'  # base64([byte[]](0x41,0x57,0x44,0x65,0x6D,0x6F))
    $demoLogins = @(
        @{ Email = 'ken0@adventure-works.com';   Password = 'Admin1234!';   Label = 'admin portal (executive-admin)' },
        @{ Email = 'jean0@adventure-works.com';  Password = 'ItAdmin1234!'; Label = 'admin portal (it-admin, no Finance)' },
        @{ Email = 'wendy0@adventure-works.com'; Password = 'Finance1234!'; Label = 'admin portal (finance-admin)' },
        @{ Email = 'paula0@adventure-works.com'; Password = 'People1234!';  Label = 'admin portal (hr-admin)' },
        @{ Email = 'brian3@adventure-works.com';  Password = 'Sales1234!';      Label = 'admin portal (sales-admin)' },
        @{ Email = 'david0@adventure-works.com';  Password = 'Marketing1234!';  Label = 'admin portal (marketing-admin)' },
        @{ Email = 'sheela0@adventure-works.com'; Password = 'Purchasing1234!'; Label = 'admin portal (inventory-admin)' },
        @{ Email = 'peter0@adventure-works.com'; Password = 'Factory1234!'; Label = 'manufacturing portal (manufacturing-engineer)' }
    )
    foreach ($demo in $demoLogins) {
        try {
            $saltBytes = [System.Convert]::FromBase64String($demoSaltB64)
            $pbkdf2 = New-Object System.Security.Cryptography.Rfc2898DeriveBytes(
                $demo.Password,
                $saltBytes,
                100000,
                [System.Security.Cryptography.HashAlgorithmName]::SHA256
            )
            $demoHashB64 = [System.Convert]::ToBase64String($pbkdf2.GetBytes(96))
            $pbkdf2.Dispose()

            $cmd.CommandText = @"
DECLARE @id INT = (
    SELECT TOP 1 e.BusinessEntityID
    FROM Person.EmailAddress e
    JOIN Person.Person p ON p.BusinessEntityID = e.BusinessEntityID AND p.PersonType = 'EM'
    WHERE e.EmailAddress = '$($demo.Email)'
    ORDER BY e.BusinessEntityID);
IF @id IS NULL
    SELECT CAST(NULL AS INT);
ELSE
BEGIN
    MERGE Person.Password AS tgt
    USING (SELECT @id AS BusinessEntityID) AS src ON tgt.BusinessEntityID = src.BusinessEntityID
    WHEN MATCHED THEN
        UPDATE SET PasswordHash='$demoHashB64', PasswordSalt='$demoSaltB64', ModifiedDate=GETDATE()
    WHEN NOT MATCHED THEN
        INSERT (BusinessEntityID, PasswordHash, PasswordSalt, rowguid, ModifiedDate)
        VALUES (@id, '$demoHashB64', '$demoSaltB64', NEWID(), GETDATE());
    SELECT @id;
END
"@
            $seededId = $cmd.ExecuteScalar()
            if ($seededId -is [System.DBNull] -or $null -eq $seededId) {
                Write-Log "  WARNING: Employee $($demo.Email) not found; demo login for the $($demo.Label) not seeded."
            } else {
                Write-Log "  ✓ $($demo.Email) (BusinessEntityID=$seededId) ready for the $($demo.Label)"
            }
        }
        catch {
            Write-Log "  WARNING: Failed to seed demo login $($demo.Email): $($_.Exception.Message)"
        }
    }

    # Retire the former shared synthetic demo account (demo.admin@adventureworks.com,
    # BusinessEntityID 99001) by removing its password so it can no longer sign in.
    try {
        $cmd.CommandText = @"
DELETE pw FROM Person.Password pw
JOIN Person.EmailAddress e ON e.BusinessEntityID = pw.BusinessEntityID
WHERE e.EmailAddress = 'demo.admin@adventureworks.com';
"@
        $retired = $cmd.ExecuteNonQuery()
        if ($retired -gt 0) { Write-Log "  ✓ Retired legacy demo.admin@adventureworks.com login" }
    }
    catch {
        Write-Log "  WARNING: Failed to retire legacy demo.admin login: $($_.Exception.Message)"
    }

    # -------------------------------------------------------------------------
    # Bring all AdventureWorks dates forward so the most recent activity
    # appears to have happened yesterday in real time.
    #
    # Step A: Deploy / refresh both stored procedures from date-shift-procedures.sql.
    # Step B: Run dbo.uspFindDateHighWatermark to discover the seed-era high
    #         watermark.  The procedure returns two result sets; the second
    #         contains a single row with HighWatermarkDate.
    # Step C: Pass that value to dbo.uspShiftDatesForward which applies a
    #         uniform offset to every qualifying date column.  The procedure is
    #         idempotent — it skips silently if the data has already been shifted.
    # -------------------------------------------------------------------------
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Deploying date-shift stored procedures..."

    $dateShiftSqlPath = Join-Path $PSScriptRoot 'sql' 'date-shift-procedures.sql'
    if (Test-Path $dateShiftSqlPath) {
        $dateShiftSql = Get-Content -Path $dateShiftSqlPath -Raw -Encoding UTF8
        $dateShiftBatches = $dateShiftSql -split '(?mi)^\s*GO\s*$'

        # Clear any leftover parameters from previous operations.
        # If cmd.Parameters is non-empty, Microsoft.Data.SqlClient wraps the SQL
        # in sp_executesql — which forbids CREATE PROCEDURE inside it.
        $cmd.Parameters.Clear()
        $cmd.Transaction = $null

        $dsSuccessCount = 0
        foreach ($batch in $dateShiftBatches) {
            $cleanBatch = $batch -replace '(?mi)^\s*GO\s*$', ''
            $trimmedBatch = $cleanBatch.Trim()
            if ($trimmedBatch.Length -eq 0) { continue }
            try {
                $cmd.CommandText = $trimmedBatch
                $null = $cmd.ExecuteNonQuery()
                $dsSuccessCount++
            }
            catch {
                Write-Log "  WARNING: Failed to deploy date-shift batch: $($_.Exception.Message)"
            }
        }
        Write-Log "  ✓ Date-shift procedures deployed ($dsSuccessCount batch(es))"

        # --- Step B: discover the seed-era high watermark ---
        $elapsed = (Get-Date) - $scriptStartTime
        Write-Log "[+$([math]::Floor($elapsed.TotalMinutes))m] Running dbo.uspFindDateHighWatermark..."

        $highWatermark = $null
        try {
            $cmd.CommandText = 'EXEC dbo.uspFindDateHighWatermark'
            $reader = $cmd.ExecuteReader()

            # Skip result set 1 (per-column audit rows) — advance to result set 2
            $null = $reader.NextResult()

            if ($reader.Read()) {
                $hwValue = $reader['HighWatermarkDate']
                if ($hwValue -ne [System.DBNull]::Value) {
                    $highWatermark = $hwValue
                }
            }
            $reader.Close()

            if ($null -ne $highWatermark) {
                Write-Log "  ✓ High watermark: $highWatermark"
            } else {
                Write-Log "  WARNING: uspFindDateHighWatermark returned no watermark — skipping date shift."
            }
        }
        catch {
            Write-Log "  WARNING: uspFindDateHighWatermark failed: $($_.Exception.Message) — skipping date shift."
        }

        # --- Step C: shift all dates forward ---
        if ($null -ne $highWatermark) {
            $elapsed = (Get-Date) - $scriptStartTime
            Write-Log "[+$([math]::Floor($elapsed.TotalMinutes))m] Running dbo.uspShiftDatesForward..."
            try {
                $hwStr = ([datetime]$highWatermark).ToString('yyyy-MM-dd HH:mm:ss')
                $cmd.CommandText = "EXEC dbo.uspShiftDatesForward @OriginalHighWatermark = '$hwStr'"
                $null = $cmd.ExecuteNonQuery()
                $elapsed = (Get-Date) - $scriptStartTime
                Write-Log "  ✓ Date shift complete [+$([math]::Floor($elapsed.TotalMinutes))m]"
            }
            catch {
                Write-Log "  WARNING: uspShiftDatesForward failed: $($_.Exception.Message)"
            }
        }
    }
    else {
        Write-Log "  date-shift-procedures.sql not found at $dateShiftSqlPath — skipping date shift."
    }

    # -------------------------------------------------------------------------
    # Wait for background PNG image upload to complete.
    # Intentionally last: the upload runs concurrently with all other work and
    # we don't want it to block CSV loading, schema changes, or date shifting.
    # -------------------------------------------------------------------------
    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`n[+$([math]::Floor($elapsed.TotalMinutes))m] Waiting for PNG image upload to complete..."

    $pngResult = Receive-Job -Job $pngUploadJob -Wait
    $pngJobState = $pngUploadJob.State
    $pngJobError = $pngUploadJob.Error
    Remove-Job -Job $pngUploadJob

    $elapsed = (Get-Date) - $scriptStartTime
    Write-Log "`nPNG Upload Summary: [+$([math]::Floor($elapsed.TotalMinutes))m]"

    # Job failed before returning (e.g. runspace/assembly error)
    if ($pngJobState -eq 'Failed') {
        Write-Log "  PNG upload job failed (job state: Failed). Error: $($pngJobError | Out-String)"
    }
    # No result object (serialization or job never produced output)
    elseif ($null -eq $pngResult) {
        Write-Log "  PNG upload job returned no output (job may have failed or serialization issue). Job state: $pngJobState"
    }
    # Result may be a hashtable with string keys from deserialization
    elseif ($true -eq $pngResult.AlreadyLoaded) {
        Write-Log "  AI-generated photos already uploaded - Skipping"
    }
    elseif ($true -eq $pngResult.NoDirec) {
        Write-Log "  Images directory not found - Skipping"
    }
    elseif ($true -eq $pngResult.NoFiles) {
        Write-Log "  No PNG files found in images directory"
    }
    elseif ([int]$pngResult.NotPngCount -gt 0) {
        Write-Log "  ERROR: $($pngResult.NotPngCount) image file(s) are not PNG data (likely Git LFS pointers; run 'git lfs pull' before building the seed image). Skipping upload. Examples: $($pngResult.NotPngSample)"
    }
    elseif ($pngResult.Failed -eq -1) {
        Write-Log "  PNG upload job failed: $($pngResult.Error)"
        if ($pngResult.StackTrace) {
            Write-Log "  Stack trace: $($pngResult.StackTrace)"
        }
    }
    elseif ($null -ne $pngResult.TotalFiles -or $null -ne $pngResult.Uploaded) {
        $largeImageCount = [int]$pngResult.TotalFiles - [int]$pngResult.ThumbnailCount
        Write-Log "  Found $($pngResult.TotalFiles) PNG files ($($pngResult.ThumbnailCount) thumbnails, $largeImageCount large images)"
        Write-Log "  Processed $($pngResult.ImagePairCount) image pairs using parallel upload (2 threads)"
        if ($pngResult.ImagePairCount -eq 0 -and $pngResult.TotalFiles -gt 0) {
            Write-Log "  No image pairs formed (expected *_thumb.png / *_small.png with matching .png; check images/ naming)"
        }
        Write-Log "  - $($pngResult.Uploaded) image pairs uploaded successfully"
        if ($pngResult.Skipped -gt 0) {
            Write-Log "  - $($pngResult.Skipped) files skipped (already exist)"
        }
        if ($pngResult.Failed -gt 0) {
            Write-Log "  - $($pngResult.Failed) files failed"
            if ($pngResult.Errors) {
                Write-Log "  First few errors: $($pngResult.Errors -join '; ')"
            }
        }
    }
    else {
        Write-Log "  PNG upload result was unexpected. Job state: $pngJobState. Result: $($pngResult | ConvertTo-Json -Compress -Depth 3)"
    }
    # Note: ProductProductPhoto-ai.csv mappings are loaded earlier in the CSV data loading section

    # Finance ledger after the sales load/date shift (opening balance) and before CES (streamed tables).
    Initialize-FinanceLedger -Connection $conn
    # People (HR) after the employee load/date shift (seed dates derive from it) and before CES (streamed tables).
    Initialize-PeopleData -Connection $conn

    # ==========================================
    # Enable Change Event Streaming after the data load: CES streams only changes made after a table is
    # enabled, so the bulk-loaded orders above never trigger post-checkout processing.
    # ==========================================
    if ($env:RUNTIME_MANAGED_IDENTITY_CLIENT_ID) {
        Initialize-ChangeEventStreaming -Connection $conn -EventHubNamespace $env:SQL_CHANGES_EVENT_HUB_NAMESPACE -EventHubName $env:SQL_CHANGES_EVENT_HUB
        Write-Log "Change Event Streaming enabled for realtime notification and order-processing tables."
        Grant-RuntimeXmlSchemaAccess -Connection $conn -IdentityName $env:RUNTIME_MANAGED_IDENTITY_NAME
        Write-Log "Runtime XML schema access granted on Production.ManuInstructionsSchemaCollection."
    }

    Initialize-GuestCartSchema -Connection $conn
    Initialize-DiscountCodeSchema -Connection $conn
    Initialize-PasswordResetTokenSchema -Connection $conn
    Initialize-ProductReviewVoteSchema -Connection $conn
    Initialize-EmailAddressUniqueness -Connection $conn
    if ($env:RUNTIME_MANAGED_IDENTITY_CLIENT_ID) {
        Grant-RuntimeDefaultMetadataAccess -Connection $conn -IdentityName $env:RUNTIME_MANAGED_IDENTITY_NAME
        Write-Log "Runtime object-scoped default/computed-column metadata access granted."
    }
    $script:seedSuccess = $true
    $conn.Close()
}
catch {
    Write-Error "Failed to execute database seeding: $($_.Exception.Message)"
} finally {
    if ($cmd) { $cmd.Dispose() }
    if ($conn) { $conn.Dispose() }
    $scriptEndTime = Get-Date
    $scriptDuration = $scriptEndTime - $scriptStartTime
    Write-Log "`n=========================================="
    if ($script:seedSuccess) {
        Write-Log "DATABASE SEEDING SCRIPT COMPLETED SUCCESSFULLY"
    } else {
        Write-Log "DATABASE SEEDING SCRIPT FAILED"
    }
    Write-Log "Finished at: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
    Write-Log "Total duration: $([math]::Floor($scriptDuration.TotalMinutes))m $($scriptDuration.Seconds)s"
    Write-Log "=========================================="
    if ($seedTelemetryEnabled) {
        $null = Send-SeedLifecycleEvent -Phase $(if ($script:seedSuccess) { 'completed' } else { 'failed' }) `
            -Stage finalize -Mode $seedMode -ScriptVersion $ScriptVersion -DurationSeconds $scriptDuration.TotalSeconds
    }
}
