using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>Product and vendor display names referenced by an activity entry, keyed by ID.</summary>
public sealed record CatalogNames(IReadOnlyDictionary<int, string> Products, IReadOnlyDictionary<int, string> Vendors);

/// <summary>
/// Cached product and vendor names so activity text that references "Product #N" or
/// "Vendor #N" can be shown with names. The catalog is small and static, so it is loaded
/// once per instance; a failed load is retried after a short back-off and never fails a read.
/// </summary>
public class CatalogNameService
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    private static readonly Regex VendorReference = new(@"\bVendors?\s*#\s*(\d{1,7})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnyReference = new(@"#\s*(\d{1,7})", RegexOptions.CultureInvariant);

    private readonly string? _connectionString;
    private readonly ILogger<CatalogNameService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Dictionary<int, string> Products, Dictionary<int, string> Vendors)? _cache;
    private DateTimeOffset _nextLoad = DateTimeOffset.MinValue;

    public CatalogNameService(string? connectionString, ILogger<CatalogNameService> logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    /// <summary>For tests: a fixed catalog that never touches SQL.</summary>
    public CatalogNameService(Dictionary<int, string> products, Dictionary<int, string> vendors)
        : this(null, Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogNameService>.Instance)
    {
        _cache = (products, vendors);
        _nextLoad = DateTimeOffset.MaxValue;
    }

    /// <summary>
    /// Returns names for the IDs referenced in <paramref name="texts"/> ("#N" for products,
    /// "Vendor #N" for vendors) plus the given structured IDs. Unknown IDs are omitted.
    /// </summary>
    public async Task<CatalogNames> ResolveAsync(
        IEnumerable<string?> texts, IEnumerable<int> productIds, IEnumerable<int> vendorIds,
        CancellationToken cancellationToken = default)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        var products = new Dictionary<int, string>();
        var vendors = new Dictionary<int, string>();
        if (catalog is null) return new(products, vendors);

        void AddProduct(int id) { if (catalog.Value.Products.TryGetValue(id, out var n)) products[id] = n; }
        void AddVendor(int id) { if (catalog.Value.Vendors.TryGetValue(id, out var n)) vendors[id] = n; }

        foreach (var id in productIds) AddProduct(id);
        foreach (var id in vendorIds) AddVendor(id);
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Match m in VendorReference.Matches(text)) AddVendor(int.Parse(m.Groups[1].Value));
            // Product IDs and vendor IDs do not overlap in AdventureWorks; other numbered
            // references (orders, customers, work orders) are not catalog IDs and are skipped.
            foreach (Match m in AnyReference.Matches(text)) AddProduct(int.Parse(m.Groups[1].Value));
        }
        return new(products, vendors);
    }

    private async Task<(Dictionary<int, string> Products, Dictionary<int, string> Vendors)?> GetCatalogAsync(
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextLoad || string.IsNullOrEmpty(_connectionString)) return _cache;
        if (!await _gate.WaitAsync(0, cancellationToken)) return _cache;
        try
        {
            if (DateTimeOffset.UtcNow < _nextLoad) return _cache;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var products = new Dictionary<int, string>();
            var vendors = new Dictionary<int, string>();
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(timeout.Token);
            await using (var command = new SqlCommand(
                "SELECT ProductID, Name FROM Production.Product; SELECT BusinessEntityID, Name FROM Purchasing.Vendor;",
                connection))
            await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
            {
                while (await reader.ReadAsync(timeout.Token)) products[reader.GetInt32(0)] = reader.GetString(1);
                await reader.NextResultAsync(timeout.Token);
                while (await reader.ReadAsync(timeout.Token)) vendors[reader.GetInt32(0)] = reader.GetString(1);
            }
            _cache = (products, vendors);
            _nextLoad = DateTimeOffset.UtcNow.Add(RefreshAfter);
        }
        catch (Exception ex) when (ex is SqlException or OperationCanceledException or InvalidOperationException)
        {
            _logger.LogWarning("[CatalogNames] Name lookup unavailable ({ErrorType}); showing IDs.", ex.GetType().Name);
            _nextLoad = DateTimeOffset.UtcNow.Add(RetryAfter);
        }
        finally
        {
            _gate.Release();
        }
        return _cache;
    }
}
