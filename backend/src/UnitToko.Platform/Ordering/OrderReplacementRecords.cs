using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Identity;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Catalog;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Mongo;

namespace UnitToko.Platform.Ordering;

internal static class OrderReplacementBson
{
    internal const string Kind = "ordering.replacement.decision", Operation = "ordering.replacement.approve";
    internal const string ConfirmOperation = "ordering.replacement.confirm", Namespace = "ordering.replacement";
    internal static AuthorizationDeniedException Unavailable() => new("order_replacement_unavailable");
    internal static PersistenceConflictException Changed() => new("order_replacement_changed", "The approved replacement changed; reload it before confirming");
    internal static object Body(long caseId, long returnId, string resolutionHash, long packages) => new { caseId, returnId, resolutionHash, packages };
    internal static object ConfirmBody(long returnId, string recordHash) => new { returnId, recordHash };
    // The buyer's later confirmation (and the state it sets, which the validator ties to it) is outside the approval hash,
    // so it never rewrites what was approved.
    internal static string Hash(BsonDocument row) => CatalogRepository.Digest(new BsonDocument(row.Where(field => field.Name is not ("recordHash" or "confirmation" or "state"))));
    internal static string ConfirmationHash(BsonDocument row) => CatalogRepository.Digest(new BsonDocument { { "recordHash", row["recordHash"] },
        { "confirmation", new BsonDocument(row["confirmation"].AsBsonDocument.Where(field => field.Name != "confirmationHash")) } });
    internal static BsonDocument ConfirmResult(BsonDocument row) => new() { { "returnId", row["_id"] }, { "caseId", row["source"]["caseId"] },
        { "orderId", row["orderId"] }, { "suborderId", row["suborderId"] }, { "skuId", row["skuId"] }, { "packages", row["packages"] },
        { "state", "confirmed" }, { "stockReserved", true }, { "confirmedAt", row["confirmation"]["confirmedAt"] }, { "operation", ConfirmOperation } };
    internal static BsonDocument ConfirmAudit(BsonDocument row) { var c = row["confirmation"]; return new() { { "_id", c["auditId"] }, { "schemaVersion", 1 },
        { "kind", ConfirmOperation }, { "operation", ConfirmOperation }, { "actorId", c["actorId"] }, { "actorGrantVersion", c["actorGrantVersion"] },
        { "bodyHash", c["bodyHash"] }, { "snapshotHash", c["confirmationHash"] }, { "reason", c["reason"] }, { "requestKey", c["requestKey"] },
        { "correlationId", c["correlationId"] }, { "createdAt", c["confirmedAt"] }, { "result", ConfirmResult(row) } }; }
    internal static BsonDocument ConfirmOutbox(BsonDocument row) { var c = row["confirmation"]; return new() { { "_id", ObjectId.GenerateNewId() },
        { "schemaVersion", 1 }, { "kind", ConfirmOperation }, { "sourceKey", ConfirmOperation + ":" + row["_id"] }, { "actorId", c["actorId"] },
        { "requestKey", c["requestKey"] }, { "payload", ConfirmResult(row) }, { "createdAt", c["confirmedAt"] }, { "dueAt", c["confirmedAt"] },
        { "status", "pending" }, { "attempts", 0 } }; }
    // Whole packages only: never more than the inspected base units of this return, nor than the order line's packages.
    internal static bool Fits(long packages, long inspectedBaseUnits, long baseUnitsPerPackage, long orderedPackages) =>
        packages is >= 1 and <= 1000000 && baseUnitsPerPackage > 0 && packages <= orderedPackages &&
        packages <= inspectedBaseUnits / baseUnitsPerPackage;
    // Accounts the approver must be independent of: the resolution maker, the case requester and the order buyer.
    internal static long[] Others(BsonDocument row) =>
        [.. new[] { row["source"]["makerId"].AsInt64, row["source"]["requestedBy"].AsInt64, row["createdBy"].AsInt64 }.Distinct().Order()];
    internal static BsonDocument Result(BsonDocument row) => new() { { "returnId", row["_id"] }, { "caseId", row["source"]["caseId"] },
        { "orderId", row["orderId"] }, { "suborderId", row["suborderId"] }, { "skuId", row["skuId"] }, { "packages", row["packages"] },
        { "state", "approved" }, { "stockReserved", false }, { "approvedAt", row["approvedAt"] }, { "operation", Operation } };
    internal static BsonDocument Audit(BsonDocument row) => new() { { "_id", row["auditId"] }, { "schemaVersion", 1 }, { "kind", Operation },
        { "operation", Operation }, { "actorId", row["actorId"] }, { "actorGrantVersion", row["actorGrantVersion"] }, { "bodyHash", row["bodyHash"] },
        { "snapshotHash", row["recordHash"] }, { "reason", row["reason"] }, { "requestKey", row["requestKey"] }, { "correlationId", row["correlationId"] },
        { "createdAt", row["approvedAt"] }, { "result", Result(row) } };
    internal static BsonDocument Outbox(BsonDocument row) => new() { { "_id", ObjectId.GenerateNewId() }, { "schemaVersion", 1 }, { "kind", Operation },
        { "sourceKey", Operation + ":" + row["_id"] }, { "actorId", row["actorId"] }, { "requestKey", row["requestKey"] }, { "payload", Result(row) },
        { "createdAt", row["approvedAt"] }, { "dueAt", row["approvedAt"] }, { "status", "pending" }, { "attempts", 0 } };
}

/// <summary>Approved after-sales replacements. Every read re-proves the row against its resolution, order, people and command
/// history; a row whose history is missing or altered is refused, never repaired.</summary>
internal sealed class OrderReplacementRecords(IMongoDatabase database, IClock clock)
{
    private IMongoCollection<BsonDocument> Rows(string name) => database.GetCollection<BsonDocument>(name);
    // requireReceipt false only inside the confirming transaction itself, whose receipt result is filled after the write.
    internal async Task<BsonDocument?> ReadAsync(IClientSessionHandle tx, long returnId, CancellationToken ct, bool requireReceipt = true) {
        if (!tx.IsInTransaction || !ReferenceEquals(tx.Client, database.Client)) throw OrderReplacementBson.Unavailable();
        var row = await Rows(OrderReplacementSchemas.Collection).Find(tx, new BsonDocument("_id", returnId)).SingleOrDefaultAsync(ct);
        foreach (var (table, field) in new[] { ("idempotencyRecords", "result.returnId"), ("auditEvents", "result.returnId"), ("outboxEvents", "payload.returnId") })
            if (await Rows(table).CountDocumentsAsync(tx, new BsonDocument { { table == "idempotencyRecords" ? "operation" : "kind", OrderReplacementBson.Operation }, { field, returnId } },
                cancellationToken: ct) != (row is null ? 0 : 1)) throw OrderReplacementBson.Unavailable();
        if (row is null) return null;
        if (!await Rows(OrderReplacementSchemas.Collection).Find(tx, Builders<BsonDocument>.Filter.Eq("_id", returnId) & OrderReplacementSchemas.Validator()).AnyAsync(ct) ||
            row["recordHash"] != OrderReplacementBson.Hash(row) || row["approvedAt"].ToUniversalTime() > clock.UtcNow.UtcDateTime ||
            row["bodyHash"] != AuthorizationStore.CommandHash(OrderReplacementBson.Body(row["source"]["caseId"].AsInt64, returnId,
                row["source"]["resolutionHash"].AsString, row["packages"].AsInt64), row["reason"].AsString) ||
            !OrderReplacementBson.Fits(row["packages"].AsInt64, row["source"]["inspectedBaseUnits"].AsInt64, row["baseUnitsPerPackage"].AsInt64, row["packages"].AsInt64))
            throw OrderReplacementBson.Unavailable();
        foreach (var field in new[] { "requestKey", "reason", "correlationId" })
            if (!ReceivingAccountPolicy.Text(row[field].AsString, field == "reason" ? 1000 : 128)) throw OrderReplacementBson.Unavailable();
        if (!Independent(row)) throw OrderReplacementBson.Unavailable();
        // The resolution request is immutable; its exact hash binds this approval to that inspected return.
        var resolution = await Rows(ReturnResolutionRecords.Collection).Find(tx, new BsonDocument("_id", returnId)).SingleOrDefaultAsync(ct) ?? throw OrderReplacementBson.Unavailable();
        var inspected = resolution["source"]["lines"].AsBsonArray.Where(line => line["skuId"] == row["skuId"]).ToArray();
        if (resolution["snapshotHash"] != row["source"]["resolutionHash"] || resolution["snapshotHash"] != AfterSalesCaseRecords.Hash(resolution) ||
            resolution["input"]["action"] != "replacement" || resolution["source"]["caseId"] != row["source"]["caseId"] ||
            resolution["source"]["invoiceId"] != row["source"]["invoiceId"] || resolution["actorId"] != row["source"]["makerId"] ||
            resolution["source"]["requestedBy"] != row["source"]["requestedBy"] || inspected.Length != resolution["source"]["lines"].AsBsonArray.Count ||
            inspected.Sum(line => line["inspectedBaseUnits"].AsInt64) != row["source"]["inspectedBaseUnits"].AsInt64 ||
            row["source"]["receiptIds"] != new BsonArray(inspected.Select(line => line["receiptId"]).Distinct().OrderBy(id => id.AsInt64)) ||
            resolution["requestedAt"].ToUniversalTime() > row["approvedAt"].ToUniversalTime()) throw OrderReplacementBson.Unavailable();
        var order = await Rows(OrderSubmissionBson.Orders).Find(tx, new BsonDocument("_id", row["orderId"])).SingleOrDefaultAsync(ct) ?? throw OrderReplacementBson.Unavailable();
        var sub = await Rows(OrderSubmissionBson.Suborders).Find(tx, new BsonDocument { { "_id", row["suborderId"] }, { "orderId", row["orderId"] } }).SingleOrDefaultAsync(ct)
            ?? throw OrderReplacementBson.Unavailable();
        if (order["snapshotHash"] != row["orderSnapshot"] || order["orderedAt"].ToUniversalTime() > row["approvedAt"].ToUniversalTime() ||
            new[] { "createdBy", "buyingOrganizationId", "branchId", "divisionId" }.Any(field => order[field] != row[field]) ||
            new[] { "fulfillmentOrganizationId", "shopId", "warehouseId", "channelId" }.Any(field => sub[field] != row[field])) throw OrderReplacementBson.Unavailable();
        var audit = await Rows("auditEvents").Find(tx, new BsonDocument("_id", row["auditId"])).SingleOrDefaultAsync(ct);
        var effect = await Rows("outboxEvents").Find(tx, new BsonDocument("sourceKey", OrderReplacementBson.Operation + ":" + returnId)).SingleOrDefaultAsync(ct);
        var receipt = await Rows("idempotencyRecords").Find(tx, new BsonDocument { { "actorId", row["actorId"] }, { "operation", OrderReplacementBson.Operation },
            { "key", row["requestKey"] } }).SingleOrDefaultAsync(ct);
        if (audit is null || !InvoiceRecords.Equal(audit, OrderReplacementBson.Audit(row)) || effect is null || effect["kind"] != OrderReplacementBson.Operation ||
            effect["actorId"] != row["actorId"] || effect["requestKey"] != row["requestKey"] || effect["createdAt"] != row["approvedAt"] ||
            !InvoiceRecords.Equal(effect["payload"], OrderReplacementBson.Result(row)) ||
            receipt is null || receipt.GetValue("bodyHash", BsonNull.Value) != row["bodyHash"] || receipt.Contains(PersonApprovalReceipt.Field) ||
            !InvoiceRecords.Equal(receipt.GetValue("result", BsonNull.Value), OrderReplacementBson.Result(row)) ||
            !receipt["createdAt"].IsBsonDateTime || receipt["createdAt"].ToUniversalTime() > row["approvedAt"].ToUniversalTime()) throw OrderReplacementBson.Unavailable();
        await RequireConfirmationAsync(tx, row, requireReceipt, ct);
        return row;
    }
    // The buyer's confirmation: its own hash over the approval, command body, audit, effect and receipt; a missing or extra one is refused.
    private async Task RequireConfirmationAsync(IClientSessionHandle tx, BsonDocument row, bool requireReceipt, CancellationToken ct) {
        var returnId = row["_id"].AsInt64; var confirmed = row["confirmation"].IsBsonDocument;
        var counted = new List<(string, string)> { ("auditEvents", "result.returnId"), ("outboxEvents", "payload.returnId") };
        if (requireReceipt) counted.Add(("idempotencyRecords", "result.returnId"));
        foreach (var (table, field) in counted)
            if (await Rows(table).CountDocumentsAsync(tx, new BsonDocument { { table == "idempotencyRecords" ? "operation" : "kind", OrderReplacementBson.ConfirmOperation },
                { field, returnId } }, cancellationToken: ct) != (confirmed ? 1 : 0)) throw OrderReplacementBson.Unavailable();
        if (!confirmed) { if (row["state"] != "approved") throw OrderReplacementBson.Unavailable(); return; }
        var c = row["confirmation"].AsBsonDocument; var allocations = c["allocations"].AsBsonArray; var at = c["confirmedAt"].ToUniversalTime();
        if (row["state"] != "confirmed" || c["confirmationHash"] != OrderReplacementBson.ConfirmationHash(row) || c["actorId"] != row["createdBy"] ||
            at < row["approvedAt"].ToUniversalTime() || at > clock.UtcNow.UtcDateTime || c["revision"].AsInt64 != c["expectedRevision"].AsInt64 + 1 ||
            c["bodyHash"] != AuthorizationStore.CommandHash(OrderReplacementBson.ConfirmBody(returnId, row["recordHash"].AsString), c["reason"].AsString) ||
            allocations.Count != c["reservationIds"].AsBsonArray.Count || allocations.Sum(value => value["packages"].AsInt64) != row["packages"].AsInt64 ||
            allocations.Any(value => value["skuId"] != row["skuId"] || value["definitionId"] != row["definitionId"] || OrderLineBson.Revision(value) != row["lineRevision"].AsInt64))
            throw OrderReplacementBson.Unavailable();
        foreach (var field in new[] { "requestKey", "reason", "correlationId" })
            if (!ReceivingAccountPolicy.Text(c[field].AsString, field == "reason" ? 1000 : 128)) throw OrderReplacementBson.Unavailable();
        var audit = await Rows("auditEvents").Find(tx, new BsonDocument("_id", c["auditId"])).SingleOrDefaultAsync(ct);
        var effect = await Rows("outboxEvents").Find(tx, new BsonDocument("sourceKey", OrderReplacementBson.ConfirmOperation + ":" + returnId)).SingleOrDefaultAsync(ct);
        var receipt = await Rows("idempotencyRecords").Find(tx, new BsonDocument { { "actorId", c["actorId"] }, { "operation", OrderReplacementBson.ConfirmOperation },
            { "key", c["requestKey"] } }).SingleOrDefaultAsync(ct);
        var result = receipt?.GetValue("result", BsonNull.Value);
        if (audit is null || !InvoiceRecords.Equal(audit, OrderReplacementBson.ConfirmAudit(row)) || effect is null || effect["kind"] != OrderReplacementBson.ConfirmOperation ||
            effect["actorId"] != c["actorId"] || effect["requestKey"] != c["requestKey"] || effect["createdAt"] != c["confirmedAt"] ||
            !InvoiceRecords.Equal(effect["payload"], OrderReplacementBson.ConfirmResult(row)) ||
            receipt is null || receipt.GetValue("bodyHash", BsonNull.Value) != c["bodyHash"] || receipt.Contains(PersonApprovalReceipt.Field) ||
            !(InvoiceRecords.Equal(result!, OrderReplacementBson.ConfirmResult(row)) || !requireReceipt && result == new BsonDocument()) ||
            !receipt["createdAt"].IsBsonDateTime || receipt["createdAt"].ToUniversalTime() > at) throw OrderReplacementBson.Unavailable();
    }
    // The buyer's confirmation replaces exactly the approved row it was reviewed against; anything else is a stale confirmation.
    internal async Task ConfirmAsync(IClientSessionHandle tx, BsonDocument approved, BsonDocument confirmed, CancellationToken ct) {
        if (!tx.IsInTransaction || !ReferenceEquals(tx.Client, database.Client) || confirmed["recordHash"] != approved["recordHash"] ||
            confirmed["recordHash"] != OrderReplacementBson.Hash(confirmed) || confirmed["confirmation"]["confirmationHash"] != OrderReplacementBson.ConfirmationHash(confirmed))
            throw OrderReplacementBson.Unavailable();
        if ((await Rows(OrderReplacementSchemas.Collection).ReplaceOneAsync(tx, approved, confirmed, cancellationToken: ct)).ModifiedCount != 1) throw OrderReplacementBson.Changed();
        await Rows("auditEvents").InsertOneAsync(tx, OrderReplacementBson.ConfirmAudit(confirmed), cancellationToken: ct);
        await Rows("outboxEvents").InsertOneAsync(tx, OrderReplacementBson.ConfirmOutbox(confirmed), cancellationToken: ct);
    }
    internal async Task RecordAsync(IClientSessionHandle tx, BsonDocument row, CancellationToken ct) {
        if (!tx.IsInTransaction || !ReferenceEquals(tx.Client, database.Client) || row["recordHash"] != OrderReplacementBson.Hash(row)) throw OrderReplacementBson.Unavailable();
        if (!Independent(row)) throw new AuthorizationDeniedException("independent_actor_required");
        await Rows(OrderReplacementSchemas.Collection).InsertOneAsync(tx, row, cancellationToken: ct);
        await Rows("auditEvents").InsertOneAsync(tx, OrderReplacementBson.Audit(row), cancellationToken: ct);
        await Rows("outboxEvents").InsertOneAsync(tx, OrderReplacementBson.Outbox(row), cancellationToken: ct);
    }
    // Account and person evidence: the approver is none of, and not the same person as, the maker, the requester or the buyer.
    internal static bool Independent(BsonDocument row) {
        var people = row["people"].AsBsonArray.Select(ReceivingAccountBson.Person).ToArray(); var others = OrderReplacementBson.Others(row); var actorId = row["actorId"].AsInt64;
        var actor = people.SingleOrDefault(person => person.UserId == actorId);
        return !others.Contains(actorId) && people.Select(person => person.UserId).Distinct().Count() == people.Length && people.Length == others.Length + 1 &&
            others.All(other => PersonIndependencePolicy.AreIndependent(actor, people.SingleOrDefault(person => person.UserId == other)));
    }
}
