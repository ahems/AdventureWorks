using System.Collections.Specialized;
using api_functions.Functions;
using api_functions.Services;
using Xunit;

namespace api_functions.Tests;

public class FinanceLedgerTests
{
    [Fact]
    public void BuildWhere_ExcludesOpeningBalanceByDefault()
    {
        var (where, _) = FinanceReportingService.BuildWhere(new LedgerFilter());

        Assert.Equal("WHERE Category <> 'Opening'", where);
    }

    [Fact]
    public void BuildWhere_IncludesOpeningWhenRequestedOrFilteredByCategory()
    {
        Assert.Equal("", FinanceReportingService.BuildWhere(new LedgerFilter { IncludeOpening = true }).Where);
        Assert.DoesNotContain("<> 'Opening'",
            FinanceReportingService.BuildWhere(new LedgerFilter { Category = CashCategories.Opening }).Where);
    }

    [Fact]
    public void BuildWhere_ParameterizesValuesAndAppliesDirection()
    {
        var hostile = "Revenue'; DROP TABLE Finance.CashLedger;--";
        var (where, args) = FinanceReportingService.BuildWhere(new LedgerFilter
        {
            Category = hostile,
            Direction = "out",
            VendorId = 1492,
            Channel = "b2b",
        });

        Assert.DoesNotContain("DROP", where);
        Assert.Contains("Category = @Category", where);
        Assert.Contains("AmountUsd < 0", where);
        Assert.Equal(hostile, args.Get<string>("Category"));
        Assert.Equal(1492, args.Get<int?>("VendorId"));
        Assert.Equal("B2B", args.Get<string>("Channel"));
    }

    [Theory]
    [InlineData("product", false, true)]
    [InlineData("productCategory", false, true)]
    [InlineData("vendor", false, false)]
    [InlineData("vendor", true, true)]
    public void NeedsLineAllocation_ForProductDimensionsOrFilters(string dimension, bool productFilter, bool expected)
    {
        var filter = productFilter ? new LedgerFilter { ProductCategoryId = 1 } : new LedgerFilter();

        Assert.Equal(expected, FinanceReportingService.NeedsLineAllocation(dimension, filter));
    }

    [Fact]
    public void BuildWhere_ProductFiltersMatchOrderLinesUnlessAllocated()
    {
        var filter = new LedgerFilter { ProductSubcategoryId = 12 };

        var (ledgerWhere, ledgerArgs) = FinanceReportingService.BuildWhere(filter);
        Assert.Contains("Purchasing.PurchaseOrderDetail", ledgerWhere);
        Assert.Contains("Sales.SalesOrderDetail", ledgerWhere);
        Assert.Equal(12, ledgerArgs.Get<int?>("ProductSubcategoryId"));

        var (allocatedWhere, _) = FinanceReportingService.BuildWhere(filter, allocated: true);
        Assert.Equal("WHERE Category <> 'Opening' AND ProductSubcategoryID = @ProductSubcategoryId", allocatedWhere);
    }

    [Fact]
    public void BuildWhere_EscapesLikeWildcardsAfterTruncating()
    {
        var (_, args) = FinanceReportingService.BuildWhere(new LedgerFilter { Search = " 50%_off[x] " });
        Assert.Equal(@"%50\%\_off\[x]%", args.Get<string>("Search"));

        var longTerm = new string('a', 99) + "%" + new string('b', 20);
        var (_, longArgs) = FinanceReportingService.BuildWhere(new LedgerFilter { Search = longTerm });
        Assert.Equal("%" + new string('a', 99) + @"\%%", longArgs.Get<string>("Search"));
    }

    [Theory]
    [InlineData(null, 24, "hour")]
    [InlineData(null, 24 * 10, "day")]
    [InlineData(null, 24 * 90, "week")]
    [InlineData("week", 1, "week")]
    [InlineData("minute", 1, "hour")]
    public void ResolveBucket_PicksSupportedGranularity(string? requested, int hours, string expected)
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(expected, FinanceReportingService.ResolveBucket(requested, from, from.AddHours(hours)));
    }

    [Theory]
    [InlineData(0, "Revenue", "USD")]
    [InlineData(10, "Opening", "USD")]
    [InlineData(10, "Bonus", "USD")]
    [InlineData(10, "Revenue", "US")]
    public void Validate_RejectsInvalidPostings(decimal amount, string category, string currency)
    {
        var request = new BankTransactionRequest(currency, amount, "test", "REF-1", category, "sale", "Test");

        Assert.Throws<ArgumentException>(() => BankService.Validate(request));
    }

    [Fact]
    public void Validate_AcceptsCategorizedPosting()
    {
        BankService.Validate(new BankTransactionRequest(
            "EUR", -12.5m, "test", "PO-1", CashCategories.Procurement, "purchase", "PurchaseOrder"));
    }

    [Fact]
    public void TryParseFilter_ParsesDimensionsAndDates()
    {
        var ok = FinanceFunctions.TryParseFilter(new NameValueCollection
        {
            ["category"] = "Procurement",
            ["direction"] = "out",
            ["vendorId"] = "1492",
            ["locationId"] = "60",
            ["from"] = "2026-01-01T00:00:00Z",
            ["search"] = "  ",
        }, out var filter, out var error);

        Assert.True(ok, error);
        Assert.Equal("Procurement", filter.Category);
        Assert.Equal(1492, filter.VendorId);
        Assert.Equal((short)60, filter.LocationId);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), filter.From);
        Assert.Null(filter.Search);
    }

    [Theory]
    [InlineData("category", "Bonus")]
    [InlineData("direction", "sideways")]
    [InlineData("channel", "B2X")]
    [InlineData("currency", "EURO")]
    public void TryParseFilter_RejectsUnsupportedValues(string key, string value)
    {
        Assert.False(FinanceFunctions.TryParseFilter(new NameValueCollection { [key] = value }, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(100, 49.99)]
    [InlineData(100, 200.01)]
    [InlineData(100, 0)]
    [InlineData(100, 120.555)]
    public void ValidateListPrice_RejectsOutOfBandOrMalformedPrices(decimal current, decimal proposed)
    {
        Assert.Throws<FinanceActionException>(() => FinanceActionService.ValidateListPrice(current, proposed));
    }

    [Theory]
    [InlineData(100, 50)]
    [InlineData(100, 200)]
    [InlineData(100, 119.99)]
    public void ValidateListPrice_AcceptsBoundedPrices(decimal current, decimal proposed)
    {
        FinanceActionService.ValidateListPrice(current, proposed);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0.1, true)]
    [InlineData(0.0, false)]
    [InlineData(0.51, false)]
    public void ValidateDiscount_RequiresExactlyOneBoundedChange(double? pct, bool endNow)
    {
        Assert.Throws<FinanceActionException>(() =>
            FinanceActionService.ValidateDiscount(pct is null ? null : (decimal)pct.Value, endNow));
    }

    [Fact]
    public void ValidateDiscount_AcceptsEndOrBoundedFraction()
    {
        FinanceActionService.ValidateDiscount(null, endNow: true);
        FinanceActionService.ValidateDiscount(0.5m, endNow: false);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void RequireReason_RejectsBlankReasons(string? reason)
    {
        Assert.Throws<FinanceActionException>(() => FinanceActionService.RequireReason(reason));
        Assert.Throws<FinanceActionException>(() => FinanceActionService.RequireReason(new string('x', 401)));
    }

    [Theory]
    [InlineData(null, 25)]
    [InlineData(0, 1)]
    [InlineData(500, 100)]
    public void Analytics_ClampsRowLimits(int? requested, int expected)
    {
        Assert.Equal(expected, FinanceAnalyticsService.ClampTop(requested));
    }
}
