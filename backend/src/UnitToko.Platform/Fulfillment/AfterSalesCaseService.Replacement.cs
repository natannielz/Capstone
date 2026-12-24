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
using P = UnitToko.Platform.Fulfillment.ReturnResolutionRecords;
using R = UnitToko.Platform.Fulfillment.AfterSalesCaseRecords;
using X = UnitToko.Platform.Ordering.OrderReplacementBson;

namespace UnitToko.Platform.Fulfillment;
public sealed partial class AfterSalesCaseService
{
    private readonly OrderSubmissionService orders;
    private sealed record ReplacementContext(BsonDocument Root, BsonDocument Resolution, BsonDocument Order, BsonDocument Suborder, ResourceScope Resource,
        BsonDocument Line, long SkuId, long InspectedBaseUnits, BsonArray ReceiptIds);
    // The case is read with case.read; the order facts come from the order owner. Nothing here reserves or moves stock.
    private async Task<ReplacementContext> ReplacementContextAsync(ActorContext actor, AuthorizationSnapshot authority, IClientSessionHandle tx, long caseId, long returnId, CancellationToken ct) {
        var root = await AuthorizedAsync(actor, authority, tx, caseId, Permissions.CaseRead, ct);
        var inspection = await ResolutionInspectionAsync(actor, authority, tx, root, returnId, Permissions.CaseRead, ct);
        var resolution = await new P(database, clock).ReadAsync(tx, inspection, ct) ?? throw X.Unavailable();
        // Goods the inspection found to be another product are never replaced, as they are never credited or refunded.
        if (inspection["input"]["lines"].AsBsonArray.Any(line => line["identity"] == "different")) throw X.Unavailable();
        var lines = resolution["source"]["lines"].AsBsonArray; var skuIds = lines.Select(line => line["skuId"].AsInt64).Distinct().ToArray();
        // shortcut: one returned SKU per replacement (one decision per return); a mixed return is refused. Upgrade when a case must replace several SKUs.
        if (resolution["input"]["action"] != "replacement" || skuIds.Length != 1) throw X.Unavailable();
        var sources = lines.Select(line => root["source"]["lines"].AsBsonArray.SingleOrDefault(source => source["receiptId"] == line["receiptId"] && source["skuId"] == line["skuId"])
            ?? throw X.Unavailable()).ToArray();
        var orderIds = sources.Select(source => source["orderId"].AsInt64).Distinct().ToArray(); var shipmentIds = sources.Select(source => source["shipmentId"]).Distinct().ToArray();
        var shipments = await database.GetCollection<BsonDocument>(ShipmentDispatchBson.Collection).Find(tx, new BsonDocument("_id", new BsonDocument("$in", new BsonArray(shipmentIds)))).ToListAsync(ct);
        var suborderIds = shipments.Select(row => row["suborderId"].AsInt64).Distinct().ToArray();
        if (orderIds.Length != 1 || shipments.Count != shipmentIds.Length || shipments.Any(row => row["orderId"] != orderIds[0]) || suborderIds.Length != 1) throw X.Unavailable();
        var (order, sub, resource, line) = await orders.ReplacementLineAsync(tx, orderIds[0], suborderIds[0], skuIds[0], ct);
        // Same product and package as the returned line only.
        if (sources.Any(source => source["baseUnitsPerPackage"].ToInt64() != line["definition"]["baseUnitsPerPackage"].ToInt64())) throw X.Unavailable();
        return new(root, resolution, order, sub, resource, line, skuIds[0], lines.Sum(item => item["inspectedBaseUnits"].AsInt64),
            new BsonArray(lines.Select(item => item["receiptId"]).Distinct().OrderBy(id => id.AsInt64)));
    }
    private async Task<PersonAuthorityProof> ReplacementPeopleAsync(ActorContext actor, IClientSessionHandle tx, long[] others, CancellationToken ct) {
        if (others.Contains(actor.UserId)) throw new AuthorizationDeniedException("independent_actor_required");
        var proof = await new PersonRegistryService(database, clock).ResolveProofsAsync(tx, [.. others.Append(actor.UserId).Order()], ct);
        var people = proof.Evidence; var self = people.SingleOrDefault(person => person.UserId == actor.UserId);
        if (others.Any(other => !PersonIndependencePolicy.AreIndependent(self, people.SingleOrDefault(person => person.UserId == other))))
            throw new AuthorizationDeniedException("independent_actor_required");
        await new PersonAuthorizationFence(database, clock).TouchAsync(tx, proof, ct); return proof;
    }
    /// <summary>An independent order.accept holder approves a `replacement` resolution as whole packages of the returned line.
    /// The approval reserves no stock and creates no invoice, credit or payment; the buyer confirms it separately.</summary>
    public async Task<BsonDocument> ApproveReplacementAsync(ActorContext actor, long caseId, long returnId, string resolutionHash, long packages,
        AuthorizationCommandMetadata metadata, CancellationToken ct = default) {
        if (caseId <= 0 || returnId <= 0 || packages is < 1 or > 1000000 || resolutionHash is null || resolutionHash.Length != 64 ||
            resolutionHash.Any(ch => !char.IsAsciiHexDigitLower(ch))) throw ReturnResolutionPolicy.Invalid();
        AuthorizationStore.ValidateMetadata(metadata);
        if (!ReceivingAccountPolicy.Text(metadata.Reason, 1000) || !ReceivingAccountPolicy.Text(metadata.IdempotencyKey, 128)) throw ReturnResolutionPolicy.Invalid();
        await StorageAsync(ct); await OrderReplacementSchemas.RequireStorageAsync(database, ct);
        var body = X.Body(caseId, returnId, resolutionHash, packages); var hash = AuthorizationStore.CommandHash(body, metadata.Reason);
        var auditId = (await ids.NextAsync("auditEvents", ct)).Value; var store = new OrderReplacementRecords(database, clock);
        ReplacementContext? context = null; AuthorizationSnapshot? current = null; IClientSessionHandle? session = null; PersonAuthorityProof? proof = null;
        return await authorization.ExecuteCommandAsync(actor, X.Operation, metadata, body, async (authority, tx, token) => {
            current = authority; session = tx; proof = null;
            context = await ReplacementContextAsync(actor, authority, tx, caseId, returnId, token);
            var approval = new ApprovalRequest(1, 1, RequestedBy: context.Order["createdBy"].AsInt64);
            return new(ScopePolicy.Authorize(actor, authority, Permissions.OrderAccept, context.Resource, clock.UtcNow, approval),
                ScopePolicy.RequiredNodes(context.Resource, authority.Directory), Permissions.OrderAccept, new(context.Resource, approval));
        }, async (tx, token) => {
            var found = context ?? throw R.Broken();
            if (found.Resolution["snapshotHash"] != resolutionHash || await store.ReadAsync(tx, returnId, token) is not null) throw AfterSalesDecisionRecords.Changed("order_replacement_changed");
            if (!X.Fits(packages, found.InspectedBaseUnits, found.Line["definition"]["baseUnitsPerPackage"].ToInt64(), found.Line["packages"].ToInt64())) throw ReturnResolutionPolicy.Invalid();
            await invoices.CaseReturnFenceAsync(tx, found.Root["source"].AsBsonDocument, token);
            var source = found.Root["source"]; var order = found.Order; var sub = found.Suborder; var at = Now;
            var others = new[] { found.Resolution["actorId"].AsInt64, found.Resolution["source"]["requestedBy"].AsInt64, order["createdBy"].AsInt64 }.Distinct().Order().ToArray();
            proof = await ReplacementPeopleAsync(actor, tx, others, token);
            if (at.UtcDateTime < found.Resolution["requestedAt"].ToUniversalTime() || at.UtcDateTime < order["orderedAt"].ToUniversalTime()) throw R.Broken();
            var row = new BsonDocument { { "_id", returnId }, { "schemaVersion", 1 }, { "kind", X.Kind }, { "state", "approved" },
                { "source", new BsonDocument { { "caseId", caseId }, { "returnId", returnId }, { "invoiceId", source["invoiceId"] }, { "invoiceHash", source["invoiceHash"] },
                    { "resolutionHash", resolutionHash }, { "makerId", found.Resolution["actorId"] }, { "requestedBy", found.Resolution["source"]["requestedBy"] },
                    { "receiptIds", found.ReceiptIds }, { "inspectedBaseUnits", found.InspectedBaseUnits } } },
                { "orderId", order["_id"] }, { "suborderId", sub["_id"] }, { "orderSnapshot", order["snapshotHash"] }, { "createdBy", order["createdBy"] },
                { "buyingOrganizationId", order["buyingOrganizationId"] }, { "branchId", order["branchId"] }, { "divisionId", order["divisionId"] },
                { "fulfillmentOrganizationId", sub["fulfillmentOrganizationId"] }, { "shopId", sub["shopId"] }, { "warehouseId", sub["warehouseId"] }, { "channelId", sub["channelId"] },
                { "skuId", found.SkuId }, { "lineRevision", OrderLineBson.Revision(found.Line) }, { "definitionId", found.Line["definition"]["_id"].ToInt64() },
                { "baseUnitsPerPackage", found.Line["definition"]["baseUnitsPerPackage"].ToInt64() }, { "packages", packages },
                { "people", new BsonArray(proof.Evidence.OrderBy(person => person.UserId).Select(ReceivingAccountBson.Person)) },
                { "actorId", actor.UserId }, { "actorGrantVersion", actor.GrantVersion }, { "approvedAt", at.UtcDateTime }, { "requestKey", metadata.IdempotencyKey },
                { "bodyHash", hash }, { "reason", metadata.Reason }, { "correlationId", metadata.CorrelationId }, { "auditId", auditId }, { "confirmation", BsonNull.Value } };
            row.Add("recordHash", X.Hash(row));
            await store.RecordAsync(tx, row, token); return X.Result(row);
        }, ct, async (authority, tx, token) => {
            var found = context ?? throw R.Broken(); var saved = await store.ReadAsync(tx, returnId, token) ?? throw R.Broken();
            if (saved["actorId"] != actor.UserId || saved["requestKey"] != metadata.IdempotencyKey || saved["bodyHash"] != hash) throw R.Broken();
            await FenceAsync(actor, authority, tx, found.Root, Permissions.CaseRead, token);
        }, validateCurrent: () => { Require(actor, current ?? throw R.Broken(), context?.Root ?? throw R.Broken(), Permissions.CaseRead); proof?.RequireCurrent(session!, clock.UtcNow); });
    }
}
