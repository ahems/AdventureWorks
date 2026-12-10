using System.Data;
using System.Text;
using Azure.Core;
using Azure.Identity;
using Dapper;
using Microsoft.Data.SqlClient;

namespace api_functions.Services;

/// <summary>
/// Service for querying sales orders and order details from AdventureWorks database
/// </summary>
public class OrderService
{
    private readonly string _connectionString;

    public OrderService(string connectionString)
    {
        _connectionString = connectionString;
    }

    private async Task<IDbConnection> GetConnectionAsync()
    {
        // Connection string contains Authentication=Active Directory Default
        // which handles credential acquisition automatically
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// Get order status for a specific customer by CustomerID
    /// </summary>
    public async Task<string> GetCustomerOrderStatusAsync(int customerId)
    {
        using var connection = await GetConnectionAsync();

        var sql = @"
            SELECT TOP 10
                soh.SalesOrderID,
                soh.OrderDate,
                soh.Status,
                soh.TotalDue,
                soh.ShipDate,
                sm.Name AS ShipMethod,
                CASE 
                    WHEN soh.Status = 1 THEN 'In Process'
                    WHEN soh.Status = 2 THEN 'Approved'
                    WHEN soh.Status = 3 THEN 'Backordered'
                    WHEN soh.Status = 4 THEN 'Rejected'
                    WHEN soh.Status = 5 THEN 'Shipped'
                    WHEN soh.Status = 6 THEN 'Cancelled'
                    WHEN soh.Status = 7 THEN 'Delivered'
                    ELSE 'Unknown'
                END AS StatusText,
                c.FirstName,
                c.LastName,
                ea.EmailAddress
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Sales.Customer cust ON soh.CustomerID = cust.CustomerID
            INNER JOIN Person.Person c ON cust.PersonID = c.BusinessEntityID
            LEFT JOIN Person.EmailAddress ea ON c.BusinessEntityID = ea.BusinessEntityID
            LEFT JOIN Purchasing.ShipMethod sm ON soh.ShipMethodID = sm.ShipMethodID
            WHERE cust.CustomerID = @CustomerId
            ORDER BY soh.OrderDate DESC";

        var orders = await connection.QueryAsync(sql, new { CustomerId = customerId });

        if (!orders.Any())
        {
            return $"No orders found for customer ID: {customerId}";
        }

        var result = new StringBuilder();
        result.AppendLine($"Orders for Customer ID: {customerId}");
        result.AppendLine();

        foreach (var order in orders)
        {
            result.AppendLine($"Order #{order.SalesOrderID}");
            result.AppendLine($"  Order Date: {order.OrderDate:yyyy-MM-dd}");
            result.AppendLine($"  Status: {order.StatusText}");
            result.AppendLine($"  Total: ${order.TotalDue:N2}");
            if (order.ShipDate != null)
            {
                result.AppendLine($"  Ship Date: {order.ShipDate:yyyy-MM-dd}");
                result.AppendLine($"  Ship Method: {order.ShipMethod}");
            }
            else
            {
                result.AppendLine($"  Not yet shipped");
            }
            result.AppendLine();
        }

        return result.ToString();
    }

    /// <summary>
    /// Get detailed information about a specific order
    /// Optionally validates that the order belongs to the specified customer ID
    /// </summary>
    public async Task<string> GetOrderDetailsAsync(int orderId, int? customerId = null)
    {
        using var connection = await GetConnectionAsync();

        // Get order header (with optional customer validation)
        var headerSql = @"
            SELECT 
                soh.SalesOrderID,
                soh.OrderDate,
                soh.Status,
                soh.SubTotal,
                soh.TaxAmt,
                soh.Freight,
                soh.TotalDue,
                soh.ShipDate,
                sm.Name AS ShipMethod,
                CASE 
                    WHEN soh.Status = 1 THEN 'In Process'
                    WHEN soh.Status = 2 THEN 'Approved'
                    WHEN soh.Status = 3 THEN 'Backordered'
                    WHEN soh.Status = 4 THEN 'Rejected'
                    WHEN soh.Status = 5 THEN 'Shipped'
                    WHEN soh.Status = 6 THEN 'Cancelled'
                    WHEN soh.Status = 7 THEN 'Delivered'
                    ELSE 'Unknown'
                END AS StatusText,
                c.FirstName + ' ' + c.LastName AS CustomerName,
                ea.EmailAddress
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Sales.Customer cust ON soh.CustomerID = cust.CustomerID
            INNER JOIN Person.Person c ON cust.PersonID = c.BusinessEntityID
            LEFT JOIN Person.EmailAddress ea ON c.BusinessEntityID = ea.BusinessEntityID
            LEFT JOIN Purchasing.ShipMethod sm ON soh.ShipMethodID = sm.ShipMethodID
            WHERE soh.SalesOrderID = @OrderId
                AND (@CustomerId IS NULL OR cust.CustomerID = @CustomerId)";

        var header = await connection.QuerySingleOrDefaultAsync(headerSql, new { OrderId = orderId, CustomerId = customerId });

        if (header == null)
        {
            return $"Order #{orderId} not found.";
        }

        // Get order details
        var detailsSql = @"
            SELECT 
                sod.SalesOrderDetailID,
                sod.OrderQty,
                sod.UnitPrice,
                sod.LineTotal,
                p.Name AS ProductName,
                p.ProductNumber
            FROM Sales.SalesOrderDetail sod
            INNER JOIN Production.Product p ON sod.ProductID = p.ProductID
            WHERE sod.SalesOrderID = @OrderId
            ORDER BY sod.SalesOrderDetailID";

        var details = await connection.QueryAsync(detailsSql, new { OrderId = orderId });

        var result = new StringBuilder();
        result.AppendLine($"Order #{header.SalesOrderID} - {header.StatusText}");
        result.AppendLine($"Customer: {header.CustomerName} ({header.EmailAddress})");
        result.AppendLine($"Order Date: {header.OrderDate:yyyy-MM-dd}");
        if (header.ShipDate != null)
        {
            result.AppendLine($"Ship Date: {header.ShipDate:yyyy-MM-dd}");
            result.AppendLine($"Ship Method: {header.ShipMethod}");
        }
        result.AppendLine();
        result.AppendLine("Order Items:");

        foreach (var item in details)
        {
            result.AppendLine($"  - {item.ProductName} ({item.ProductNumber})");
            result.AppendLine($"    Quantity: {item.OrderQty}, Unit Price: ${item.UnitPrice:N2}, Total: ${item.LineTotal:N2}");
        }

        result.AppendLine();
        result.AppendLine($"Subtotal: ${header.SubTotal:N2}");
        result.AppendLine($"Tax: ${header.TaxAmt:N2}");
        result.AppendLine($"Freight: ${header.Freight:N2}");
        result.AppendLine($"Total: ${header.TotalDue:N2}");

        return result.ToString();
    }

    /// <summary>
    /// Find complementary products based on what other customers bought together
    /// </summary>
    public async Task<string> FindComplementaryProductsAsync(int productId, int limit = 5)
    {
        using var connection = await GetConnectionAsync();

        var sql = @"
            WITH ProductOrders AS (
                -- Get all orders that include the specified product
                SELECT DISTINCT sod.SalesOrderID
                FROM Sales.SalesOrderDetail sod
                WHERE sod.ProductID = @ProductId
            ),
            ComplementaryProducts AS (
                -- Find other products in those same orders
                SELECT 
                    p.ProductID,
                    p.Name AS ProductName,
                    p.ProductNumber,
                    p.ListPrice,
                    COUNT(DISTINCT sod.SalesOrderID) AS TimesOrderedTogether
                FROM Sales.SalesOrderDetail sod
                INNER JOIN Production.Product p ON sod.ProductID = p.ProductID
                INNER JOIN ProductOrders po ON sod.SalesOrderID = po.SalesOrderID
                WHERE sod.ProductID != @ProductId  -- Exclude the original product
                    AND p.FinishedGoodsFlag = 1     -- Only finished goods
                GROUP BY p.ProductID, p.Name, p.ProductNumber, p.ListPrice
            )
            SELECT TOP (@Limit)
                cp.ProductID,
                cp.ProductName,
                cp.ProductNumber,
                cp.ListPrice,
                cp.TimesOrderedTogether,
                CAST(ROUND((CAST(cp.TimesOrderedTogether AS FLOAT) / 
                    (SELECT COUNT(DISTINCT SalesOrderID) FROM ProductOrders)) * 100, 1) AS DECIMAL(5,1)) AS PercentageOfOrders
            FROM ComplementaryProducts cp
            ORDER BY cp.TimesOrderedTogether DESC";

        var products = await connection.QueryAsync(sql, new { ProductId = productId, Limit = limit });

        if (!products.Any())
        {
            return $"No complementary products found for product ID {productId}. This product may not have sufficient order history.";
        }

        // Get the original product name
        var originalProductSql = "SELECT Name FROM Production.Product WHERE ProductID = @ProductId";
        var originalProduct = await connection.QuerySingleOrDefaultAsync<string>(originalProductSql, new { ProductId = productId });

        var result = new StringBuilder();
        result.AppendLine($"Customers who bought '{originalProduct}' also frequently purchased:");
        result.AppendLine();

        foreach (var product in products)
        {
            result.AppendLine($"  {product.ProductName}");
            result.AppendLine($"    Product #: {product.ProductNumber}");
            result.AppendLine($"    Price: ${product.ListPrice:N2}");
            result.AppendLine($"    Ordered together {product.TimesOrderedTogether} times ({product.PercentageOfOrders}% of orders)");
            result.AppendLine();
        }

        return result.ToString();
    }

    /// <summary>
    /// Search for orders within a date range
    /// </summary>
    public async Task<string> SearchOrdersByDateAsync(DateTime startDate, DateTime endDate, int limit = 20)
    {
        using var connection = await GetConnectionAsync();

        var sql = @"
            SELECT TOP (@Limit)
                soh.SalesOrderID,
                soh.OrderDate,
                soh.Status,
                soh.TotalDue,
                CASE 
                    WHEN soh.Status = 1 THEN 'In Process'
                    WHEN soh.Status = 2 THEN 'Approved'
                    WHEN soh.Status = 3 THEN 'Backordered'
                    WHEN soh.Status = 4 THEN 'Rejected'
                    WHEN soh.Status = 5 THEN 'Shipped'
                    WHEN soh.Status = 6 THEN 'Cancelled'
                    WHEN soh.Status = 7 THEN 'Delivered'
                    ELSE 'Unknown'
                END AS StatusText,
                c.FirstName + ' ' + c.LastName AS CustomerName
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Sales.Customer cust ON soh.CustomerID = cust.CustomerID
            INNER JOIN Person.Person c ON cust.PersonID = c.BusinessEntityID
            WHERE soh.OrderDate BETWEEN @StartDate AND @EndDate
            ORDER BY soh.OrderDate DESC";

        var orders = await connection.QueryAsync(sql, new { StartDate = startDate, EndDate = endDate, Limit = limit });

        if (!orders.Any())
        {
            return $"No orders found between {startDate:yyyy-MM-dd} and {endDate:yyyy-MM-dd}.";
        }

        var result = new StringBuilder();
        result.AppendLine($"Orders from {startDate:yyyy-MM-dd} to {endDate:yyyy-MM-dd}:");
        result.AppendLine();

        foreach (var order in orders)
        {
            result.AppendLine($"Order #{order.SalesOrderID} - {order.CustomerName}");
            result.AppendLine($"  Date: {order.OrderDate:yyyy-MM-dd}, Status: {order.StatusText}, Total: ${order.TotalDue:N2}");
        }

        return result.ToString();
    }

    public async Task<string> GetPersonalizedRecommendationsAsync(int customerId, int limit = 5)
    {
        using var connection = await GetConnectionAsync();

        // Find product categories the customer has purchased from
        var purchasedCategories = await connection.QueryAsync<dynamic>(@"
            SELECT DISTINCT TOP 5 pc.ProductCategoryID, pc.Name as CategoryName, COUNT(*) as PurchaseCount
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Sales.SalesOrderDetail sod ON soh.SalesOrderID = sod.SalesOrderID
            INNER JOIN Production.Product p ON sod.ProductID = p.ProductID
            LEFT JOIN Production.ProductSubcategory psc ON p.ProductSubcategoryID = psc.ProductSubcategoryID AND RTRIM(psc.CultureID) = 'en'
            LEFT JOIN Production.ProductCategory pc ON psc.ProductCategoryID = pc.ProductCategoryID AND RTRIM(pc.CultureID) = 'en'
            WHERE soh.CustomerID = @CustomerId
            AND pc.ProductCategoryID IS NOT NULL
            GROUP BY pc.ProductCategoryID, pc.Name
            ORDER BY COUNT(*) DESC",
            new { CustomerId = customerId });

        if (!purchasedCategories.Any())
        {
            return "No purchase history found. Unable to generate personalized recommendations.";
        }

        // Get products from same categories that customer hasn't purchased yet
        var recommendations = await connection.QueryAsync<dynamic>($@"
            SELECT TOP {limit} p.ProductID, p.Name, p.ListPrice, pc.Name as CategoryName,
                   COALESCE(p.Color, 'N/A') as Color
            FROM Production.Product p
            LEFT JOIN Production.ProductSubcategory psc ON p.ProductSubcategoryID = psc.ProductSubcategoryID AND RTRIM(psc.CultureID) = 'en'
            LEFT JOIN Production.ProductCategory pc ON psc.ProductCategoryID = pc.ProductCategoryID AND RTRIM(pc.CultureID) = 'en'
            WHERE pc.ProductCategoryID IN @CategoryIds
            AND p.ProductID NOT IN (
                SELECT DISTINCT sod.ProductID
                FROM Sales.SalesOrderHeader soh
                INNER JOIN Sales.SalesOrderDetail sod ON soh.SalesOrderID = sod.SalesOrderID
                WHERE soh.CustomerID = @CustomerId
            )
            AND p.SellEndDate IS NULL
            AND p.ListPrice > 0
            ORDER BY NEWID()",
            new
            {
                CategoryIds = purchasedCategories.Select(c => (int)c.ProductCategoryID).ToList(),
                CustomerId = customerId
            });

        var result = new StringBuilder();
        result.AppendLine($"🎯 Personalized Recommendations for Customer #{customerId}");
        result.AppendLine();
        result.AppendLine("Based on your purchase history in:");
        foreach (var category in purchasedCategories)
        {
            result.AppendLine($"  • {category.CategoryName} ({category.PurchaseCount} purchases)");
        }
        result.AppendLine();
        result.AppendLine("We recommend:");

        if (!recommendations.Any())
        {
            result.AppendLine("  (No new products available in your preferred categories)");
        }
        else
        {
            foreach (var product in recommendations)
            {
                result.AppendLine($"  • {product.Name}");
                result.AppendLine($"    Category: {product.CategoryName}, Price: ${product.ListPrice:N2}, Color: {product.Color}");
                result.AppendLine($"    ProductID: {product.ProductID}");
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Gets the TotalDue for a sales order.
    /// Returns null if the order does not exist.
    /// </summary>
    public async Task<decimal?> GetOrderTotalDueAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();
        const string sql = "SELECT TotalDue FROM Sales.SalesOrderHeader WHERE SalesOrderID = @SalesOrderId";
        var result = await connection.QueryFirstOrDefaultAsync<decimal?>(sql, new { SalesOrderId = salesOrderId });
        return result;
    }

    /// <summary>
    /// Resolves the display currency and converted sale amount for a sales order using the
    /// ship-to address country, mirroring the eshop frontend's currency detection logic:
    ///   ShipToAddressID → StateProvinceID → CountryRegionCode
    ///   → Sales.CountryRegionCurrency (CurrencyCode)
    ///   → Sales.CurrencyRate latest (AverageRate = foreign units per 1 USD)
    ///   → convertedAmount = TotalDue × AverageRate
    ///
    /// Falls back to USD with the original TotalDue when no currency mapping or exchange rate is found.
    /// Returns null when the order does not exist.
    /// </summary>
    public async Task<(string CurrencyCode, decimal Amount)?> GetOrderSaleCurrencyAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();

        // Single query: join address → state/province → country → currency → latest exchange rate
        const string sql = @"
            SELECT TOP 1
                soh.TotalDue,
                RTRIM(crc.CurrencyCode) AS CurrencyCode,
                cr.AverageRate
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Person.Address addr        ON addr.AddressID        = soh.ShipToAddressID
            INNER JOIN Person.StateProvince sp    ON sp.StateProvinceID    = addr.StateProvinceID
            LEFT  JOIN Sales.CountryRegionCurrency crc
                                                  ON crc.CountryRegionCode = sp.CountryRegionCode
            LEFT  JOIN (
                SELECT RTRIM(ToCurrencyCode) AS ToCurrencyCode, MAX(CurrencyRateDate) AS LatestDate
                FROM   Sales.CurrencyRate
                WHERE  RTRIM(FromCurrencyCode) = 'USD'
                GROUP  BY ToCurrencyCode
            ) latest ON latest.ToCurrencyCode = RTRIM(crc.CurrencyCode)
            LEFT  JOIN Sales.CurrencyRate cr
                                                  ON RTRIM(cr.ToCurrencyCode)   = latest.ToCurrencyCode
                                                 AND cr.CurrencyRateDate          = latest.LatestDate
                                                 AND RTRIM(cr.FromCurrencyCode)  = 'USD'
            WHERE soh.SalesOrderID = @SalesOrderId
            ORDER BY crc.ModifiedDate DESC";

        var row = await connection.QueryFirstOrDefaultAsync(sql, new { SalesOrderId = salesOrderId });
        if (row == null) return null;

        decimal totalDue    = (decimal)row.TotalDue;
        string? currencyCode = row.CurrencyCode as string;
        double? averageRate  = row.AverageRate as double?;

        if (string.IsNullOrWhiteSpace(currencyCode) || currencyCode == "USD" || averageRate == null || averageRate <= 0)
            return ("USD", totalDue);

        var convertedAmount = Math.Round(totalDue * (decimal)averageRate.Value, 2);
        return (currencyCode, convertedAmount);
    }

    /// <summary>
    /// Updates the status of a sales order in Sales.SalesOrderHeader.
    /// </summary>
    /// <returns>Number of rows affected (0 or 1).</returns>
    /// <param name="expectedCurrentStatuses">
    /// When supplied, the update only applies if the order is currently in one of these
    /// statuses, so stale or duplicate queue messages cannot regress or repeat a transition.
    /// </param>
    public virtual async Task<int> UpdateOrderStatusAsync(
        int salesOrderId, byte status, IReadOnlyCollection<byte>? expectedCurrentStatuses = null)
    {
        using var connection = await GetConnectionAsync();
        if (expectedCurrentStatuses is { Count: > 0 })
        {
            const string guardedSql = @"
            UPDATE Sales.SalesOrderHeader
            SET    Status       = @Status,
                   ShipDate     = CASE WHEN @Status = 5 AND ShipDate IS NULL THEN GETDATE() ELSE ShipDate END,
                   ModifiedDate = GETDATE()
            WHERE  SalesOrderID = @SalesOrderId
              AND  Status NOT IN (4, 6, 7)
              AND  Status IN @Expected";
            return await connection.ExecuteAsync(guardedSql, new
            {
                SalesOrderId = salesOrderId,
                Status = status,
                Expected = expectedCurrentStatuses.Select(s => (int)s).ToArray(),
            });
        }
        // Guard: do not overwrite a terminal status (Rejected=4, Cancelled=6, Delivered=7).
        // Shipped (5) is no longer guarded here — the delivery timer must be able to
        // transition 5→7.  Rejected, Cancelled, and Delivered are true terminals.
        // Also sets ShipDate when transitioning to Shipped (5) so the delivery timer
        // has a reliable timestamp to base the delivery window on.
        const string sql = @"
            UPDATE Sales.SalesOrderHeader
            SET    Status       = @Status,
                   ShipDate     = CASE WHEN @Status = 5 AND ShipDate IS NULL THEN GETDATE() ELSE ShipDate END,
                   ModifiedDate = GETDATE()
            WHERE  SalesOrderID = @SalesOrderId
              AND  Status NOT IN (4, 6, 7)";
        return await connection.ExecuteAsync(sql, new { SalesOrderId = salesOrderId, Status = status });
    }

    /// <summary>
    /// Returns the current Status of a sales order, or null when the order does not exist.
    /// </summary>
    public virtual async Task<byte?> GetOrderStatusAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();
        return await connection.QuerySingleOrDefaultAsync<byte?>(
            "SELECT Status FROM Sales.SalesOrderHeader WHERE SalesOrderID = @SalesOrderId",
            new { SalesOrderId = salesOrderId });
    }

    /// <summary>
    /// Gets (CustomerId, EmailAddressId) for the customer of the given order, using the first email address for that customer.
    /// Used when sending shipped notification so only SalesOrderID is needed in the queue message.
    /// </summary>
    public async Task<(int CustomerId, int EmailAddressId)?> GetCustomerEmailInfoBySalesOrderIdAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();
        const string sql = @"
            SELECT TOP 1 c.CustomerID AS CustomerId, ea.EmailAddressID AS EmailAddressId
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Sales.Customer c ON soh.CustomerID = c.CustomerID
            INNER JOIN Person.EmailAddress ea ON c.PersonID = ea.BusinessEntityID
            WHERE soh.SalesOrderID = @SalesOrderId
            ORDER BY ea.EmailAddressID";
        var row = await connection.QueryFirstOrDefaultAsync<(int CustomerId, int EmailAddressId)>(sql, new { SalesOrderId = salesOrderId });
        return row.CustomerId != 0 ? row : null;
    }

    /// <summary>
    /// Reads the order fields post-checkout processing needs when a Change Event Streaming event
    /// did not carry them (for example a split or truncated message). Returns null when the order is gone.
    /// </summary>
    public async Task<(int CustomerId, bool OnlineOrderFlag)?> GetOrderPlacementInfoAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();
        const string sql = @"
            SELECT CustomerID AS CustomerId, OnlineOrderFlag
            FROM Sales.SalesOrderHeader
            WHERE SalesOrderID = @SalesOrderId";
        var row = await connection.QueryFirstOrDefaultAsync<(int CustomerId, bool OnlineOrderFlag)>(sql, new { SalesOrderId = salesOrderId });
        return row.CustomerId != 0 ? row : null;
    }

    /// <summary>
    /// Returns financial breakdown and currency details for a shipped sales order to use when
    /// recording the bank credit.  The bank should only receive net profit, so:
    /// <list type="bullet">
    ///   <item>Tax (TaxAmt) is excluded — it is collected on behalf of the government, not revenue.</item>
    ///   <item>
    ///     Freight: if the customer paid freight (Freight &gt; 0) it is a straight pass-through to the
    ///     shipper and is excluded from the credit.  If freight was zero (free shipping was given),
    ///     an estimated shipping cost is deducted from the sale proceeds to reflect the real cost
    ///     borne by the business.  The estimate uses a flat rate of $7.50 USD per order, scaled by
    ///     the number of order lines as a proxy for package weight/volume.
    ///   </item>
    /// </list>
    /// The returned <c>NetAmount</c> is already converted to the order's display currency.
    /// Returns null when the order does not exist.
    /// </summary>
    public async Task<OrderSaleFinancials?> GetOrderSaleFinancialsAsync(int salesOrderId)
    {
        using var connection = await GetConnectionAsync();

        // Fetch SubTotal, TaxAmt, Freight, line count, and currency info in a single round-trip.
        const string sql = @"
            SELECT TOP 1
                soh.SubTotal,
                soh.TaxAmt,
                soh.Freight,
                (SELECT COUNT(*) FROM Sales.SalesOrderDetail WHERE SalesOrderID = soh.SalesOrderID) AS LineCount,
                RTRIM(crc.CurrencyCode) AS CurrencyCode,
                cr.AverageRate
            FROM Sales.SalesOrderHeader soh
            INNER JOIN Person.Address addr        ON addr.AddressID        = soh.ShipToAddressID
            INNER JOIN Person.StateProvince sp    ON sp.StateProvinceID    = addr.StateProvinceID
            LEFT  JOIN Sales.CountryRegionCurrency crc
                                                  ON crc.CountryRegionCode = sp.CountryRegionCode
            LEFT  JOIN (
                SELECT RTRIM(ToCurrencyCode) AS ToCurrencyCode, MAX(CurrencyRateDate) AS LatestDate
                FROM   Sales.CurrencyRate
                WHERE  RTRIM(FromCurrencyCode) = 'USD'
                GROUP  BY ToCurrencyCode
            ) latest ON latest.ToCurrencyCode = RTRIM(crc.CurrencyCode)
            LEFT  JOIN Sales.CurrencyRate cr
                                                  ON RTRIM(cr.ToCurrencyCode)   = latest.ToCurrencyCode
                                                 AND cr.CurrencyRateDate          = latest.LatestDate
                                                 AND RTRIM(cr.FromCurrencyCode)  = 'USD'
            WHERE soh.SalesOrderID = @SalesOrderId
            ORDER BY crc.ModifiedDate DESC";

        var row = await connection.QueryFirstOrDefaultAsync(sql, new { SalesOrderId = salesOrderId });
        if (row == null) return null;

        decimal subTotal  = (decimal)row.SubTotal;
        decimal taxAmt    = (decimal)row.TaxAmt;
        decimal freight   = (decimal)row.Freight;
        int     lineCount = (int)row.LineCount;
        string? currencyCode = row.CurrencyCode as string;
        double? averageRate  = row.AverageRate as double?;

        // Estimated shipping cost applied only when the customer received free shipping (Freight == 0).
        // $7.50 USD base rate + $1.00 per additional line item (proxy for package complexity).
        const decimal baseShippingEstimateUsd = 7.50m;
        const decimal perLineShippingEstimateUsd = 1.00m;
        decimal freeShippingDeductionUsd = freight == 0m
            ? baseShippingEstimateUsd + (perLineShippingEstimateUsd * Math.Max(0, lineCount - 1))
            : 0m;

        // Net amount in USD: SubTotal (excludes tax) minus free-shipping cost estimate.
        decimal netUsd = subTotal - freeShippingDeductionUsd;

        // Convert to display currency
        bool isUsd = string.IsNullOrWhiteSpace(currencyCode) || currencyCode == "USD" || averageRate == null || averageRate <= 0;
        if (isUsd)
        {
            return new OrderSaleFinancials(
                CurrencyCode:          "USD",
                NetAmount:             Math.Round(netUsd, 2),
                SubTotalUsd:           subTotal,
                TaxAmtUsd:             taxAmt,
                FreightUsd:            freight,
                FreeShippingDeductionUsd: freeShippingDeductionUsd,
                LineCount:             lineCount);
        }

        var rate = (decimal)averageRate!.Value;
        return new OrderSaleFinancials(
            CurrencyCode:          currencyCode!,
            NetAmount:             Math.Round(netUsd * rate, 2),
            SubTotalUsd:           subTotal,
            TaxAmtUsd:             taxAmt,
            FreightUsd:            freight,
            FreeShippingDeductionUsd: freeShippingDeductionUsd,
            LineCount:             lineCount);
    }

    /// <summary>
    /// Normalizes a configured delivery window so min is at least 0 and max is at least min.
    /// </summary>
    public static (int Min, int Max) NormalizeDeliveryWindow(int minDays, int maxDays)
    {
        var min = Math.Max(0, minDays);
        return (min, Math.Max(min, maxDays));
    }

    /// <summary>
    /// Deterministic per-order delivery threshold within the inclusive [min, max] window.
    /// Mirrors the SQL used by <see cref="MarkOrdersAsDeliveredAsync"/>, so every order is
    /// delivered no earlier than min days and no later than max days after shipping.
    /// </summary>
    public static int DeliveryThresholdDays(int salesOrderId, int minDays, int maxDays)
    {
        var (min, max) = NormalizeDeliveryWindow(minDays, maxDays);
        return min + (int)((uint)salesOrderId % (uint)(max - min + 1));
    }

    /// <summary>
    /// Promotes all Shipped (Status=5) orders whose ship date has elapsed their delivery
    /// threshold to Delivered (Status=7). Each order's threshold is a deterministic value
    /// in its order type's [min, max] window (see <see cref="DeliveryThresholdDays"/>), so
    /// deliveries spread across the window and none exceed the max. Falls back to
    /// ModifiedDate when ShipDate is NULL so that orders shipped before the
    /// ShipDate-on-ship fix are also handled correctly.
    /// </summary>
    /// <returns>SalesOrderIDs that were promoted to Delivered.</returns>
    public async Task<IReadOnlyList<int>> MarkOrdersAsDeliveredAsync(
        int minDaysB2C, int maxDaysB2C, int minDaysB2B, int maxDaysB2B)
    {
        var (minB2C, maxB2C) = NormalizeDeliveryWindow(minDaysB2C, maxDaysB2C);
        var (minB2B, maxB2B) = NormalizeDeliveryWindow(minDaysB2B, maxDaysB2B);
        using var connection = await GetConnectionAsync();
        const string sql = @"
            UPDATE Sales.SalesOrderHeader
            SET    Status       = 7,
                   ModifiedDate = GETDATE()
            OUTPUT INSERTED.SalesOrderID
            WHERE  Status = 5
              AND (
                    (OnlineOrderFlag = 1
                     AND ISNULL(ShipDate, ModifiedDate) <= DATEADD(day,
                         -(@MinDaysB2C + SalesOrderID % (@MaxDaysB2C - @MinDaysB2C + 1)), GETDATE()))
                 OR (OnlineOrderFlag = 0
                     AND ISNULL(ShipDate, ModifiedDate) <= DATEADD(day,
                         -(@MinDaysB2B + SalesOrderID % (@MaxDaysB2B - @MinDaysB2B + 1)), GETDATE()))
              )";
        var ids = await connection.QueryAsync<int>(sql, new
        {
            MinDaysB2C = minB2C, MaxDaysB2C = maxB2C,
            MinDaysB2B = minB2B, MaxDaysB2B = maxB2B,
        });
        return ids.ToList();
    }
}

/// <summary>
/// Financial breakdown for a sales order, used when recording bank sale credits.
/// </summary>
public record OrderSaleFinancials(
    string  CurrencyCode,
    decimal NetAmount,
    decimal SubTotalUsd,
    decimal TaxAmtUsd,
    decimal FreightUsd,
    decimal FreeShippingDeductionUsd,
    int     LineCount);
