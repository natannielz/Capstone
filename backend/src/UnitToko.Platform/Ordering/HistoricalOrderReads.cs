using System.Collections.Immutable;
using MongoDB.Bson;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using B = UnitToko.Platform.Ordering.OrderSubmissionBson;

namespace UnitToko.Platform.Ordering;

public sealed record HistoricalOrderLine(string ItemName, int Packages, string PackageLabel);
public sealed record HistoricalOrder(long Id, DateTimeOffset OrderedAt, string Currency, Money Total, ImmutableArray<HistoricalOrderLine> Lines);
public sealed record HistoricalOrderPage(long Total, ImmutableArray<HistoricalOrder> Items);

/// <summary>Orders of one branch or division the reader holds an approved history.read grant for. Read-only evidence: it authorizes nothing else.</summary>
public static class HistoricalOrderReads
{
    // shortcut: orders exactly as submitted, without invoices, shipments or later substitutions; extend when R04 asks for those records.
    public static async Task<HistoricalOrderPage> QueryOrdersAsync(this HistoricalReadStore store, ActorContext actor, GrantScope target,
        string correlationId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        var page = await store.QueryRowsAsync(actor, HistoricalReadSource.Orders,
            new(Permissions.HistoryRead, target, HistoricalReadPolicy.HistoricalReviewPurpose), correlationId, offset, limit, Read, cancellationToken);
        return new(page.Total, page.Items);
    }

    private static HistoricalOrder Read(BsonDocument row)
    {
        if (B.SnapshotHash(row) != row["snapshotHash"].AsString) throw new AuthorizationDeniedException("order_unavailable");
        var quote = B.Quote(row["quote"].AsBsonDocument);
        return new(row["_id"].AsInt64, DateTimeOffset.FromUnixTimeMilliseconds(row["orderedAt"].AsBsonDateTime.MillisecondsSinceEpoch), quote.Currency,
            new(Decimal128.ToDecimal(row["terms"]["total"].AsDecimal128)),
            [.. quote.Lines.Select(line => new HistoricalOrderLine(line.FamilyName, line.Packages, line.Definition.PackageLabel))]);
    }
}
