using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Catalog;
using B = UnitToko.Platform.Ordering.OrderSubmissionBson;

namespace UnitToko.Platform.Ordering;

public sealed partial class OrderSubmissionService
{
    // Read-only owner facts for an after-sales replacement approval: the verified order graph, the delivering suborder, its
    // order.accept resource and the current (after any substitution) catalog line of the returned SKU. Takes no stock.
    internal async Task<(BsonDocument Order, BsonDocument Suborder, ResourceScope Resource, BsonDocument Line)> ReplacementLineAsync(
        IClientSessionHandle tx, long orderId, long suborderId, long skuId, CancellationToken ct) {
        var (order, progress) = await GraphWithProgressAsync(tx, null, orderId, ct, requireOwner: false);
        var sub = await Rows(B.Suborders).Find(tx, F.Eq("_id", suborderId) & F.Eq("orderId", orderId)).SingleOrDefaultAsync(ct) ?? throw OrderReplacementBson.Unavailable();
        var catalog = (await CurrentSubstitutionCommercialAsync(tx, order, progress.Revision, ct)).Catalog;
        var lines = catalog["lines"].AsBsonArray.Select(line => line.AsBsonDocument).Where(line => line["definition"]["skuId"] == skuId).ToArray();
        if (progress.Cancelled || progress.RejectedSuborders.Contains(new LongId(suborderId)) || lines.Length != 1 ||
            CatalogRepository.Owner(lines[0]["owner"].AsBsonDocument) != CatalogRepository.Owner(sub["owner"].AsBsonDocument)) throw OrderReplacementBson.Unavailable();
        return (order, sub, ReviewResource(order, sub), lines[0]);
    }
}
