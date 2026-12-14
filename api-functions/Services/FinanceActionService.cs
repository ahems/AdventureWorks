using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public record FinanceActionResult(
    string Action,
    string Target,
    bool Changed,
    string Summary,
    object? Before,
    object? After);

public sealed class FinanceActionException(string message, bool notFound = false) : InvalidOperationException(message)
{
    public bool NotFound { get; } = notFound;
}

public sealed record ListPriceChangeRequest(int ProductId, decimal NewListPrice, string? Reason);
public sealed record DiscontinueProductRequest(int ProductId, string? Reason);
public sealed record PromotionAdjustRequest(int SpecialOfferId, decimal? NewDiscountPct, bool EndNow, string? Reason);
public sealed record StoreCreditHoldRequest(int StoreId, bool CreditHold, string? Reason);

/// <summary>
/// The only code path that executes Finance Manager actions, whether a person approves a
/// proposal or the AI Finance Manager acts autonomously. Every action is bounded, idempotent
/// (repeating it reports <c>Changed = false</c>) and committed in a single transaction.
/// </summary>
public class FinanceActionService
{
    public const decimal MinPriceFactor = 0.5m;
    public const decimal MaxPriceFactor = 2.0m;
    public const decimal MaxDiscountPct = 0.5m;
    public const int MaxReasonLength = 400;

    private readonly string _connectionString;
    private readonly WebPubSubService? _webPubSub;
    private readonly ILogger<FinanceActionService> _logger;

    public FinanceActionService(string connectionString, WebPubSubService? webPubSub, ILogger<FinanceActionService> logger)
    {
        _connectionString = connectionString;
        _webPubSub = webPubSub;
        _logger = logger;
    }

    public static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
            throw new FinanceActionException($"reason is required (max {MaxReasonLength} characters).");
        return trimmed;
    }

    /// <summary>Price moves are limited to 0.5x–2x of the current list price per action.</summary>
    public static void ValidateListPrice(decimal current, decimal proposed)
    {
        if (proposed <= 0m)
            throw new FinanceActionException("newListPrice must be greater than zero.");
        if (decimal.Round(proposed, 2) != proposed)
            throw new FinanceActionException("newListPrice must have at most two decimal places.");
        if (current > 0m && (proposed < current * MinPriceFactor || proposed > current * MaxPriceFactor))
            throw new FinanceActionException(
                $"newListPrice must be between {MinPriceFactor:0.#}x and {MaxPriceFactor:0.#}x the current list price ({current:0.00}).");
    }

    public static void ValidateDiscount(decimal? discountPct, bool endNow)
    {
        if (endNow == discountPct.HasValue)
            throw new FinanceActionException("Specify exactly one of newDiscountPct or endNow.");
        if (discountPct is { } pct && (pct <= 0m || pct > MaxDiscountPct))
            throw new FinanceActionException($"newDiscountPct must be greater than 0 and at most {MaxDiscountPct:0.##} (a fraction, e.g. 0.15).");
    }

    public async Task<FinanceActionResult> ChangeListPriceAsync(ListPriceChangeRequest request, string actor, Guid? proposalId = null)
    {
        var reason = RequireReason(request.Reason);
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

        var product = await conn.QuerySingleOrDefaultAsync<(string Name, decimal ListPrice, decimal StandardCost, bool FinishedGoodsFlag, DateTime? DiscontinuedDate)>(
            """
            SELECT Name, ListPrice, StandardCost, FinishedGoodsFlag, DiscontinuedDate
            FROM Production.Product WITH (UPDLOCK, ROWLOCK)
            WHERE ProductID = @ProductId
            """, new { request.ProductId }, tx);
        if (product.Name == null)
            throw new FinanceActionException($"Product {request.ProductId} was not found.", notFound: true);
        if (!product.FinishedGoodsFlag || product.DiscontinuedDate != null)
            throw new FinanceActionException($"Product {request.ProductId} is not a sellable finished good.");

        var before = new { listPrice = product.ListPrice, standardCost = product.StandardCost };
        if (product.ListPrice == request.NewListPrice)
        {
            await tx.RollbackAsync();
            return new FinanceActionResult("change_product_list_price", $"product:{request.ProductId}", false,
                $"{product.Name} is already priced at {request.NewListPrice:0.00}.", before, before);
        }

        ValidateListPrice(product.ListPrice, request.NewListPrice);

        // Close the open price-history row and open a new one; the history keeps the audit trail.
        await conn.ExecuteAsync("""
            DECLARE @Now datetime = GETUTCDATE();
            UPDATE Production.Product
            SET ListPrice = @NewListPrice, ModifiedDate = @Now
            WHERE ProductID = @ProductId;

            UPDATE Production.ProductListPriceHistory
            SET EndDate = CASE WHEN StartDate > @Now THEN StartDate ELSE @Now END, ModifiedDate = @Now
            WHERE ProductID = @ProductId AND EndDate IS NULL;

            INSERT INTO Production.ProductListPriceHistory (ProductID, StartDate, EndDate, ListPrice, ModifiedDate)
            SELECT @ProductId,
                   CASE WHEN ISNULL(MAX(StartDate), @Now) >= @Now THEN DATEADD(second, 1, ISNULL(MAX(StartDate), @Now)) ELSE @Now END,
                   NULL, @NewListPrice, @Now
            FROM Production.ProductListPriceHistory
            WHERE ProductID = @ProductId;
            """, new { request.ProductId, request.NewListPrice }, tx);
        await tx.CommitAsync();

        var after = new { listPrice = request.NewListPrice, standardCost = product.StandardCost };
        return await CompleteAsync(new FinanceActionResult("change_product_list_price", $"product:{request.ProductId}", true,
            $"{product.Name} list price changed from {product.ListPrice:0.00} to {request.NewListPrice:0.00}.", before, after),
            actor, proposalId, reason);
    }

    public async Task<FinanceActionResult> DiscontinueProductAsync(DiscontinueProductRequest request, string actor, Guid? proposalId = null)
    {
        var reason = RequireReason(request.Reason);
        await using var conn = new SqlConnection(_connectionString);
        var product = await conn.QuerySingleOrDefaultAsync<(string Name, bool FinishedGoodsFlag, DateTime? DiscontinuedDate)>(
            "SELECT Name, FinishedGoodsFlag, DiscontinuedDate FROM Production.Product WHERE ProductID = @ProductId",
            new { request.ProductId });
        if (product.Name == null)
            throw new FinanceActionException($"Product {request.ProductId} was not found.", notFound: true);
        if (!product.FinishedGoodsFlag)
            throw new FinanceActionException($"Product {request.ProductId} is not a finished good.");

        var updated = await conn.ExecuteAsync("""
            UPDATE Production.Product
            SET DiscontinuedDate = GETUTCDATE(), ModifiedDate = GETUTCDATE()
            WHERE ProductID = @ProductId AND DiscontinuedDate IS NULL
            """, new { request.ProductId });
        var result = new FinanceActionResult("discontinue_product", $"product:{request.ProductId}", updated > 0,
            updated > 0 ? $"{product.Name} is discontinued and no longer sold." : $"{product.Name} was already discontinued.",
            new { discontinued = product.DiscontinuedDate != null }, new { discontinued = true });
        return updated > 0 ? await CompleteAsync(result, actor, proposalId, reason) : result;
    }

    public async Task<FinanceActionResult> AdjustPromotionAsync(PromotionAdjustRequest request, string actor, Guid? proposalId = null)
    {
        var reason = RequireReason(request.Reason);
        ValidateDiscount(request.NewDiscountPct, request.EndNow);
        if (request.SpecialOfferId == 1)
            throw new FinanceActionException("SpecialOfferID 1 is the 'No Discount' baseline and cannot be changed.");

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        // Sales.SpecialOffer holds one row per culture; every culture row is kept in step.
        var offer = await conn.QueryFirstOrDefaultAsync<(string Description, decimal DiscountPct, DateTime StartDate, DateTime EndDate)>(
            """
            SELECT TOP (1) Description, DiscountPct, StartDate, EndDate
            FROM Sales.SpecialOffer WITH (UPDLOCK, HOLDLOCK)
            WHERE SpecialOfferID = @SpecialOfferId
            ORDER BY CASE WHEN RTRIM(CultureID) = 'en' THEN 0 ELSE 1 END, CultureID
            """, new { request.SpecialOfferId }, tx);
        if (offer.Description == null)
            throw new FinanceActionException($"Special offer {request.SpecialOfferId} was not found.", notFound: true);

        var now = DateTime.UtcNow;
        var before = new { discountPct = offer.DiscountPct, endDate = offer.EndDate };
        int updated;
        object after;
        string summary;
        if (request.EndNow)
        {
            updated = offer.EndDate <= now ? 0 : await conn.ExecuteAsync("""
                UPDATE Sales.SpecialOffer
                SET EndDate = CASE WHEN StartDate > @Now THEN StartDate ELSE @Now END, ModifiedDate = @Now
                WHERE SpecialOfferID = @SpecialOfferId AND EndDate > @Now
                """, new { request.SpecialOfferId, Now = now }, tx);
            after = new { discountPct = offer.DiscountPct, endDate = updated > 0 ? now : offer.EndDate };
            summary = updated > 0 ? $"Promotion '{offer.Description}' ended." : $"Promotion '{offer.Description}' had already ended.";
        }
        else
        {
            var pct = request.NewDiscountPct!.Value;
            updated = await conn.ExecuteAsync("""
                UPDATE Sales.SpecialOffer
                SET DiscountPct = @Pct, ModifiedDate = @Now
                WHERE SpecialOfferID = @SpecialOfferId AND DiscountPct <> @Pct
                """, new { request.SpecialOfferId, Pct = pct, Now = now }, tx);
            after = new { discountPct = pct, endDate = offer.EndDate };
            summary = updated > 0
                ? $"Promotion '{offer.Description}' discount changed from {Percent(offer.DiscountPct)} to {Percent(pct)}."
                : $"Promotion '{offer.Description}' discount is already {Percent(pct)}.";
        }
        await tx.CommitAsync();

        var result = new FinanceActionResult("adjust_promotion", $"offer:{request.SpecialOfferId}", updated > 0, summary, before, after);
        return updated > 0 ? await CompleteAsync(result, actor, proposalId, reason) : result;
    }

    public async Task<FinanceActionResult> SetStoreCreditHoldAsync(StoreCreditHoldRequest request, string actor, Guid? proposalId = null)
    {
        var reason = RequireReason(request.Reason);
        await using var conn = new SqlConnection(_connectionString);
        var store = await conn.QuerySingleOrDefaultAsync<(string Name, bool? CreditHold)>("""
            SELECT s.Name, sas.CreditHold
            FROM Sales.Store s
            LEFT JOIN Finance.StoreAccountStatus sas ON sas.StoreID = s.BusinessEntityID
            WHERE s.BusinessEntityID = @StoreId
            """, new { request.StoreId });
        if (store.Name == null)
            throw new FinanceActionException($"Store {request.StoreId} was not found.", notFound: true);

        var updated = await conn.ExecuteAsync("""
            MERGE Finance.StoreAccountStatus WITH (HOLDLOCK) AS target
            USING (SELECT @StoreId AS StoreID) AS source ON target.StoreID = source.StoreID
            WHEN MATCHED AND target.CreditHold <> @CreditHold THEN
                UPDATE SET CreditHold = @CreditHold, Reason = @Reason, ProposalID = @ProposalId,
                           ModifiedBy = @Actor, ModifiedDate = SYSUTCDATETIME()
            WHEN NOT MATCHED AND @CreditHold = 1 THEN
                INSERT (StoreID, CreditHold, Reason, ProposalID, ModifiedBy)
                VALUES (@StoreId, 1, @Reason, @ProposalId, @Actor);
            """, new { request.StoreId, request.CreditHold, Reason = reason, ProposalId = proposalId, Actor = Truncate(actor, 100) });

        var verb = request.CreditHold ? "placed on" : "released from";
        var result = new FinanceActionResult("set_store_credit_hold", $"store:{request.StoreId}", updated > 0,
            updated > 0 ? $"{store.Name} {verb} credit hold." : $"{store.Name} is already {(request.CreditHold ? "on" : "off")} credit hold.",
            new { creditHold = store.CreditHold ?? false }, new { creditHold = request.CreditHold });
        return updated > 0 ? await CompleteAsync(result, actor, proposalId, reason) : result;
    }

    private async Task<FinanceActionResult> CompleteAsync(FinanceActionResult result, string actor, Guid? proposalId, string reason)
    {
        _logger.LogInformation("[FinanceAction] {Action} {Target} by {Actor} (proposal {ProposalId}): {Summary} Reason: {Reason}",
            result.Action, result.Target, actor, proposalId, result.Summary, reason);
        if (_webPubSub != null)
        {
            try
            {
                // Generic invalidation signal only; the finance group never carries business values.
                await _webPubSub.SendToGroupAsync("finance", new { @event = "finance-action" });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[FinanceAction] Real-time notification failed after {Action}.", result.Action);
            }
        }
        return result;
    }

    private static string Percent(decimal fraction) =>
        (fraction * 100m).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
