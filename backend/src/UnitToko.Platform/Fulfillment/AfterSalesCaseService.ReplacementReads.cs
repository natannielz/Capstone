using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Fulfillment;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Ordering;
using R = UnitToko.Platform.Fulfillment.AfterSalesCaseRecords;

namespace UnitToko.Platform.Fulfillment;

/// <summary>State is awaiting (no approval yet), approved (waits for the buyer) or confirmed. ResolutionHash is set only for a person who may approve now.</summary>
public sealed record AfterSalesReplacementView(LongId CaseId, LongId ReturnId, string State, LongId SkuId, long BaseUnitsPerPackage, long MaxPackages, long? Packages,
    bool CanApprove, bool NeedsOtherApprover, string? ResolutionHash, DateTimeOffset? ApprovedAt, DateTimeOffset? ConfirmedAt);
/// <summary>One approved replacement as the buyer and the case readers see it. Id is the return receipt id. RecordHash is what the buyer's confirmation binds to.</summary>
public sealed record OrderReplacementItem(LongId Id, LongId CaseId, string State, LongId SkuId, string ProductName, string PackageLabel, string BaseUnitCode,
    long Packages, long BaseUnitsPerPackage, DateTimeOffset ApprovedAt, DateTimeOffset? ConfirmedAt, string RecordHash);

public sealed partial class AfterSalesCaseService
{
    private static DateTimeOffset? ConfirmedAt(BsonDocument row) =>
        row["confirmation"] is BsonDocument confirmation && confirmation.TryGetValue("confirmedAt", out var at) && at.IsValidDateTime ? new DateTimeOffset(at.ToUniversalTime(), TimeSpan.Zero) : null;
    // Reads only what case.read already allows; the approval hash is added for a person who could approve right now.
    public async Task<AfterSalesReplacementView> ReadReplacementAsync(ActorContext actor, long caseId, long returnId, CancellationToken ct = default) {
        if (caseId <= 0 || returnId <= 0) throw ReturnResolutionPolicy.Invalid();
        await StorageAsync(ct); await OrderReplacementSchemas.RequireStorageAsync(database, ct);
        return await authorization.ReadAsync(actor, async (authority, tx, token) => {
            var context = await ReplacementContextAsync(actor, authority, tx, caseId, returnId, token);
            var saved = await new OrderReplacementRecords(database, clock).ReadAsync(tx, returnId, token);
            var perPackage = context.Line["definition"]["baseUnitsPerPackage"].ToInt64();
            var others = new[] { context.Resolution["actorId"].AsInt64, context.Resolution["source"]["requestedBy"].AsInt64, context.Order["createdBy"].AsInt64 };
            var proposer = others.Contains(actor.UserId); var allowed = false;
            try { ScopePolicy.Authorize(actor, authority, Permissions.OrderAccept, context.Resource, clock.UtcNow, new ApprovalRequest(1, 1, RequestedBy: context.Order["createdBy"].AsInt64)); allowed = true; }
            catch (AuthorizationDeniedException) { }
            var canApprove = saved is null && allowed && !proposer;
            await AuditReadAsync(actor, tx, "replacement.read", returnId, token); await FenceAsync(actor, authority, tx, context.Root, Permissions.CaseRead, token);
            return new AfterSalesReplacementView(new(caseId), new(returnId), saved?["state"].AsString ?? "awaiting", new(context.SkuId), perPackage,
                Math.Min(context.InspectedBaseUnits / perPackage, context.Line["packages"].ToInt64()), saved?["packages"].ToInt64(), canApprove, saved is null && proposer,
                canApprove ? context.Resolution["snapshotHash"].AsString : null, saved is null ? null : new DateTimeOffset(saved["approvedAt"].ToUniversalTime(), TimeSpan.Zero),
                saved is null ? null : ConfirmedAt(saved));
        }, ct);
    }
    // Rows come from the case owner's own read check, so a reader never sees a replacement for a case they cannot read.
    public async Task<IReadOnlyList<OrderReplacementItem>> ListReplacementsForOrderAsync(ActorContext actor, long orderId, CancellationToken ct = default) {
        if (orderId <= 0) throw AfterSalesCasePolicy.Invalid();
        await StorageAsync(ct); await OrderReplacementSchemas.RequireStorageAsync(database, ct);
        return await authorization.ReadAsync(actor, async (authority, tx, token) => {
            var rows = await records.Rows(OrderReplacementSchemas.Collection).Find(tx, new BsonDocument("orderId", orderId)).Sort(new BsonDocument("_id", -1)).Limit(25).ToListAsync(token);
            var query = Query(actor, authority, Permissions.CaseRead); var items = new List<OrderReplacementItem>(); var store = new OrderReplacementRecords(database, clock);
            foreach (var found in rows) {
                var candidate = await records.Rows(R.Collection).Find(tx, new BsonDocument("_id", found["source"]["caseId"])).SingleOrDefaultAsync(token);
                if (candidate is null) throw R.Broken();
                var scopes = PaymentDraftBson.Scopes(candidate["scopes"].AsBsonArray);
                if (scopes.Length == 0 || scopes.Any(scope => !query.Matches(scope))) continue;
                var row = await store.ReadAsync(tx, found["_id"].AsInt64, token) ?? throw R.Broken();
                var root = await AuthorizedAsync(actor, authority, tx, row["source"]["caseId"].AsInt64, Permissions.CaseRead, token);
                await FenceAsync(actor, authority, tx, root, Permissions.CaseRead, token);
                var receipts = row["source"]["receiptIds"].AsBsonArray;
                var line = root["source"]["lines"].AsBsonArray.First(item => item["skuId"] == row["skuId"] && receipts.Contains(item["receiptId"]));
                items.Add(new(new(row["_id"].AsInt64), new(row["source"]["caseId"].AsInt64), row["state"].AsString, new(row["skuId"].AsInt64), line["productName"].AsString,
                    line["packageLabel"].AsString, line["baseUnitCode"].AsString, row["packages"].ToInt64(), row["baseUnitsPerPackage"].ToInt64(),
                    new DateTimeOffset(row["approvedAt"].ToUniversalTime(), TimeSpan.Zero), ConfirmedAt(row), row["recordHash"].AsString));
            }
            await AuditReadAsync(actor, tx, "replacement.list", orderId, token); return (IReadOnlyList<OrderReplacementItem>)items;
        }, ct);
    }
}
