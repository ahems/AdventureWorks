using api_functions.Functions;
using api_functions.Models;
using api_functions.Services;
using Xunit;

namespace ApiFunctions.Tests;

public class ManufacturingAgentOutcomeTests
{
    [Theory]
    // A vendor's max order quantity is per purchase order, so a larger need becomes several orders.
    [InlineData(386, 1, 100, 418, new[] { 100, 100, 100, 86 }, 0)]
    // Not enough vendor stock: buy everything available and report the rest as unfilled.
    [InlineData(386, 1, 100, 250, new[] { 100, 100, 50 }, 136)]
    [InlineData(50, 1, 100, 0, new int[0], 50)]
    // A remainder below the vendor minimum is rounded up to the minimum when stock allows.
    [InlineData(105, 20, 100, 500, new[] { 100, 20 }, 0)]
    [InlineData(105, 20, 100, 110, new[] { 100 }, 5)]
    public void SplitSupplyOrder_respects_per_order_limits_and_vendor_stock(
        int qty, int min, int max, int stock, int[] expected, int unfilled)
    {
        var (quantities, remaining) = ManufacturingProposalFunctions.SplitSupplyOrder(qty, min, max, stock);
        Assert.Equal(expected, quantities);
        Assert.Equal(unfilled, remaining);
    }

    [Fact]
    public void SplitSupplyOrder_caps_the_number_of_orders()
    {
        var (quantities, remaining) = ManufacturingProposalFunctions.SplitSupplyOrder(1000, 1, 10, 1000, maxOrders: 3);
        Assert.Equal([10, 10, 10], quantities);
        Assert.Equal(970, remaining);
    }

    [Theory]
    [InlineData("pending", null, 0, "awaiting-approval")]
    [InlineData("executed", "planner", 1, "executed")]
    [InlineData("rejected", "planner", 1, "rejected")]
    [InlineData("rejected", "decision", 0, "skipped")]
    [InlineData("rejected", "expired", 1, "expired")]
    // Legacy rows without DecidedBy: only the expiry timer rejects at or after the TTL.
    [InlineData("rejected", null, 6, "expired")]
    [InlineData("rejected", null, 1, "rejected")]
    public void Outcome_distinguishes_human_triage_and_expiry(string status, string? decidedBy, int minutesToAction, string expected)
    {
        var created = DateTimeOffset.UtcNow.AddHours(-1);
        var proposal = new ManufacturingProposalEntity
        {
            Status = status,
            DecidedBy = decidedBy,
            CreatedAt = created,
            ActionedAt = status == "pending" ? null : created.AddMinutes(minutesToAction),
        };
        Assert.Equal(expected, ManufacturingProposalService.Outcome(proposal));
    }

    [Fact]
    public async Task ResolveAsync_returns_names_for_referenced_products_and_vendors_only()
    {
        var service = new CatalogNameService(
            new Dictionary<int, string> { [2] = "Bearing Ball", [848] = "Road-750 Black, 44", [984] = "Mountain-500" },
            new Dictionary<int, string> { [1688] = "Bike Satellite Inc.", [1500] = "Other Vendor" });

        var names = await service.ResolveAsync(
            ["Order #75260 for Customer #30224: Product #848 and #2 are short; Vendor #1688 has stock."],
            productIds: [984], vendorIds: []);

        Assert.Equal(["Bearing Ball", "Mountain-500", "Road-750 Black, 44"], names.Products.Values.Order());
        Assert.Equal("Bike Satellite Inc.", Assert.Single(names.Vendors).Value);
    }
}
