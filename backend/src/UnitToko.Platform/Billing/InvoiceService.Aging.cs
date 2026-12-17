using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Modules.Reporting;
using UnitToko.Platform.Authorization;

namespace UnitToko.Platform.Billing;

public sealed partial class InvoiceService
{
    // Every constituent scope must match before any pagination or existence disclosure.
    private async Task<List<BsonDocument>> ScopedIdsAsync(ActorContext actor, AuthorizationSnapshot authority, IClientSessionHandle tx,
        long? beforeId, long? orderId, (DateOnly From, DateOnly To)? issued, int limit, CancellationToken ct) {
        var query = ScopePolicy.Compile(actor, authority, Permissions.InvoiceRead, clock.UtcNow); AuthorizationStore.Require(query);
        var scoped = ScopeQuery.Create(query).Render(new RenderArgs<BsonDocument>(BsonSerializer.SerializerRegistry.GetSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry));
        var pipeline = new List<BsonDocument>();
        if (beforeId.HasValue) pipeline.Add(new("$match", new BsonDocument("_id", new BsonDocument("$lt", beforeId.Value))));
        if (orderId.HasValue) pipeline.Add(new("$match", new BsonDocument("orderIds", orderId.Value)));
        if (issued is { } period) pipeline.Add(new("$match", new BsonDocument("issueDate", new BsonDocument {
            { "$gte", InvoiceBson.Date(period.From) }, { "$lte", InvoiceBson.Date(period.To) } })));
        pipeline.Add(new("$set", new BsonDocument("scopeCount", new BsonDocument("$size", "$scopes"))));
        pipeline.Add(new("$unwind", "$scopes"));
        pipeline.Add(new("$replaceRoot", new BsonDocument("newRoot", new BsonDocument("$mergeObjects", new BsonArray {
            "$scopes", new BsonDocument { { "invoiceId", "$_id" }, { "scopeCount", "$scopeCount" } } }))));
        pipeline.Add(new("$match", scoped));
        pipeline.Add(new("$group", new BsonDocument { { "_id", "$invoiceId" }, { "matches", new BsonDocument("$sum", 1) }, { "expected", new BsonDocument("$first", "$scopeCount") } }));
        pipeline.Add(new("$match", new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray { "$matches", "$expected" }))));
        pipeline.Add(new("$sort", new BsonDocument("_id", -1))); pipeline.Add(new("$limit", limit));
        return await records.Rows(InvoiceBson.Invoices).Aggregate<BsonDocument>(tx, pipeline).ToListAsync(ct);
    }

    /// <summary>Open receivables issued in the period, aged by the stored balance (ReceivablesPolicy) at today's business date.</summary>
    public async Task<ReceivablesAgingReport> AgingAsync(ActorContext actor, string from, string to, CancellationToken ct = default) {
        var period = AgingReportRules.Period(from, to); await StorageAsync(ct);
        return await authorization.ReadAsync(actor, async (authority, tx, token) => {
            var ids = await ScopedIdsAsync(actor, authority, tx, null, null, period, AgingReportRules.MaximumRows + 1, token);
            if (ids.Count > AgingReportRules.MaximumRows) throw AgingReportRules.TooLarge();
            var rows = new List<ReceivableAgingRow>(); var allScopes = new List<ResourceScope>();
            foreach (var value in ids) {
                var row = await AuthorizedInvoiceAsync(actor, authority, tx, value["_id"].AsInt64, Permissions.InvoiceRead, token);
                allScopes.AddRange(InvoiceBson.Sources(row["sources"].AsBsonArray).Select(source => source.Resource));
                var view = await BalancedAsync(tx, row, token); var balance = view.Balance!;
                if (balance.Outstanding.Value == 0) continue;
                rows.Add(new(view.Id, $"{view.NumberEntity.Value}/{view.NumberChannel.Value}/{view.NumberYear}/{view.Number}", view.Detail.BuyerName,
                    AgingReportRules.Date(view.Detail.IssueDate), AgingReportRules.Date(view.Detail.DueDate), balance.Total, balance.AllocatedPayment,
                    balance.ApprovedCredit, balance.Outstanding, balance.PaymentState, balance.DaysOverdue, AgingReportRules.Bucket(balance.DaysOverdue)));
            }
            await receipts.InvoiceFenceAsync(actor, authority, tx, allScopes, Permissions.InvoiceRead, token);
            var (buckets, outstanding) = AgingReportRules.Totals(rows.Select(row => (row.Bucket, row.Outstanding)));
            return new ReceivablesAgingReport(AgingReportRules.Date(AccountingCalendar.BusinessDate(Now)), AgingReportRules.Date(period.From),
                AgingReportRules.Date(period.To), [.. rows.OrderByDescending(row => row.DaysOverdue).ThenBy(row => row.InvoiceId.Value)], buckets, outstanding);
        }, ct);
    }
}
