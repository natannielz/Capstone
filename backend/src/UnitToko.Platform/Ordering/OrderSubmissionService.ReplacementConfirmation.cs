using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Inventory;
using UnitToko.Modules.Ordering;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Catalog;
using UnitToko.Platform.Inventory;
using UnitToko.Platform.Mongo.Migrations;
using B = UnitToko.Platform.Ordering.OrderSubmissionBson;
using X = UnitToko.Platform.Ordering.OrderReplacementBson;

namespace UnitToko.Platform.Ordering;

public sealed partial class OrderSubmissionService
{
    /// <summary>The order's own buyer confirms an approved after-sales replacement. This command alone takes finite stock, through
    /// the real source capture with the buyer's session, as new reservations of the delivering suborder that the existing
    /// preparation, dispatch, courier and receipt flow ships. It advances the order revision and never creates a charge, credit,
    /// payment, invoice line or new terms: a replacement is settled by goods.</summary>
    public async Task<BsonDocument> ConfirmReplacementAsync(ActorContext actor, long returnId, string recordHash, AuthorizationCommandMetadata metadata,
        CancellationToken ct = default) {
        if (returnId <= 0 || recordHash is null || recordHash.Length != 64 || recordHash.Any(ch => !char.IsAsciiHexDigitLower(ch)))
            throw OrderAdmissionPolicy.Invalid("invalid_order_replacement");
        Metadata(metadata); await StorageAsync(ct); await OrderReplacementSchemas.RequireStorageAsync(database, ct);
        var reader = admissionReader as ApprovedOrderAdmissionReader ?? throw OrderAdmissionPolicy.Invalid();
        var body = X.ConfirmBody(returnId, recordHash); var hash = AuthorizationStore.CommandHash(body, metadata.Reason);
        var auditId = (await ids.NextAsync("auditEvents", ct)).Value; var store = new OrderReplacementRecords(database, clock);
        AuthorizationSnapshot current = null!; OrderBuyingContext? context = null; BsonArray? reserved = null; IClientSessionHandle? session = null;
        return await authorization.ExecuteCommandAsync(actor, X.ConfirmOperation, metadata, body, async (snapshot, tx, token) => {
            current = snapshot; reserved = null; session = tx;
            // Staff facts are never stock authority: only the order's own buyer, holding order.submit for its buying context.
            var row = await Rows(OrderReplacementSchemas.Collection).Find(tx, F.Eq("_id", returnId)).SingleOrDefaultAsync(token) ?? throw X.Unavailable();
            if (row["createdBy"] != actor.UserId) throw new AuthorizationDeniedException("scope_denied");
            var order = await Rows(B.Orders).Find(tx, F.Eq("_id", row["orderId"]) & F.Eq("createdBy", actor.UserId)).SingleOrDefaultAsync(token) ?? throw X.Unavailable();
            context = OrderDraftBson.Context(order["input"]["context"].AsBsonDocument); authority.Require(actor, snapshot, context);
            var resource = context.Resource(actor.UserId);
            return new(ScopePolicy.Authorize(actor, snapshot, Permissions.OrderSubmit, resource, clock.UtcNow),
                ScopePolicy.RequiredNodes(resource, snapshot.Directory), Permissions.OrderSubmit, new(resource));
        }, async (tx, token) => {
            var row = await store.ReadAsync(tx, returnId, token) ?? throw X.Unavailable();
            if (row["recordHash"] != recordHash || row["state"] != "approved") throw X.Changed();
            var (order, progress) = await GraphWithProgressAsync(tx, actor, row["orderId"].AsInt64, token);
            var input = OrderDraftBson.Input(order["input"].AsBsonDocument); var subId = new LongId(row["suborderId"].AsInt64);
            if (input.Context != context || progress.Cancelled || progress.Revision > 102 || !OrderSpendingPolicy.CanAcceptAtStore(progress.SpendingState) ||
                !progress.AcceptedSuborders.Contains(subId) || progress.RejectedSuborders.Contains(subId)) throw X.Unavailable();
            var sub = await Rows(B.Suborders).Find(tx, F.Eq("_id", subId.Value) & F.Eq("orderId", order["_id"])).SingleOrDefaultAsync(token) ?? throw X.Unavailable();
            var lines = B.Quote((await CurrentSubstitutionCommercialAsync(tx, order, progress.Revision, token)).Catalog).Lines;
            var line = lines.SingleOrDefault(value => value.Definition.SkuId.Value == row["skuId"].AsInt64 && value.LineRevision == row["lineRevision"].AsInt64) ?? throw X.Changed();
            // The buyer's current catalog facts are the capture's authority only; no amount, price or terms of them is stored.
            authority.Require(actor, current, input.Context);
            var facts = await catalog.ReadSelectedAsync(actor, current, tx, input.Context.Scope, [row["skuId"].AsInt64],
                fence => authority.FenceAsync(actor, current, tx, [input.Context], fence), token);
            var fact = facts.Single();
            if (fact.CurrentPrice is null || fact.Definition.Id.Value != row["definitionId"].AsInt64 || fact.Definition.BaseUnitsPerPackage != row["baseUnitsPerPackage"].AsInt64)
                throw X.Unavailable();
            var selection = new OrderPackageSelection(fact.Sku.Id, fact.Definition.Id, fact.Definition.Version, fact.CurrentPrice.Id, fact.CurrentPrice.Version,
                checked((int)row["packages"].AsInt64));
            var quoted = OrderQuotePolicy.Create([selection], [new OrderCatalogFact(fact.Family, fact.Sku, fact.Definition, fact.CurrentPrice)]);
            var quotedLine = quoted.Lines.Single() with { LineRevision = line.LineRevision };
            if (quotedLine.FulfillmentOwner != line.FulfillmentOwner || line.FulfillmentOwner != CatalogRepository.Owner(sub["owner"].AsBsonDocument)) throw X.Unavailable();
            var allocations = new BsonArray((await reader.ReadForReplacementAsync(tx, actor, input with { Selections = [selection] },
                new([quotedLine], quoted.Currency, quoted.CatalogSubtotal), token)).Select(B.Allocation));
            var at = DateTimeOffset.FromUnixTimeMilliseconds(clock.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
            if (at < row["approvedAt"].ToUniversalTime()) throw X.Unavailable();
            var reservationIds = new BsonArray();
            foreach (var _ in allocations) reservationIds.Add((await ids.NextAsync(B.Reservations, token)).Value);
            var confirmation = new BsonDocument { { "actorId", actor.UserId }, { "actorGrantVersion", actor.GrantVersion }, { "confirmedAt", at },
                { "requestKey", metadata.IdempotencyKey }, { "bodyHash", hash }, { "expectedRevision", progress.Revision }, { "revision", progress.Revision + 1 },
                { "dispatchSequence", progress.DispatchSequence }, { "reservationIds", reservationIds }, { "allocations", allocations },
                { "reason", metadata.Reason }, { "correlationId", metadata.CorrelationId }, { "auditId", auditId } };
            var next = row.DeepClone().AsBsonDocument; next["state"] = "confirmed"; next["confirmation"] = confirmation;
            confirmation.Add("confirmationHash", X.ConfirmationHash(next));
            // The order row serializes this revision step with a concurrent decision, cancellation or other confirmation.
            if ((await Rows(B.Orders).UpdateOneAsync(tx, order, Builders<BsonDocument>.Update.Inc("fence", 1L), cancellationToken: token)).ModifiedCount != 1) throw X.Changed();
            await store.ConfirmAsync(tx, row, next, token);
            reader.BindReplacement(tx, actor, allocations, returnId); reserved = allocations;
            for (var index = 0; index < allocations.Count; index++)
                await Rows(B.Reservations).InsertOneAsync(tx, new BsonDocument { { "_id", reservationIds[index] }, { "schemaVersion", 1 },
                    { "kind", "ordering.reservation" }, { "orderId", order["_id"] }, { "suborderId", subId.Value }, { "allocation", allocations[index].DeepClone() },
                    { "remaining", allocations[index]["packages"] }, { "dispatched", 0L }, { "released", 0L }, { "revision", 1L }, { "fence", 0L } }, cancellationToken: token);
            var ledger = new InventoryLedger(database, clock, [new OrderReplacementSourceReader(database, clock, order,
                fence => authority.FenceAsync(actor, current, tx, [input.Context], fence))]);
            foreach (var poolId in allocations.Select(value => value["poolId"].AsInt64).Distinct().Order())
                await ledger.ApplyAsync(tx, actor, new(X.Namespace, returnId, "reserve", poolId), progress.Revision + 1, new(metadata.Reason, metadata.CorrelationId), token);
            await RecordStockSourceTransitionAsync(tx, "replacement", returnId, token);
            return X.ConfirmResult(next);
        }, ct, async (snapshot, tx, token) => {
            if (reserved is { } written) { await reader.CompleteReplacementAsync(tx, actor, written, token); return; }
            // Replay of this key: its original confirmation, still intact.
            var saved = await store.ReadAsync(tx, returnId, token) ?? throw X.Unavailable(); var c = saved["confirmation"];
            if (c.IsBsonNull || c["actorId"] != actor.UserId || c["requestKey"] != metadata.IdempotencyKey || c["bodyHash"] != hash) throw X.Unavailable();
            await authority.FenceAsync(actor, snapshot, tx, [context ?? throw X.Unavailable()], token);
        }, validateCurrent: () => { if (reserved is { } written) reader.RequireReplacementCurrent(session!, actor, written); });
    }

    internal static void RequireReplacementMovement(BsonDocument row, BsonDocument movement) {
        var c = row["confirmation"].AsBsonDocument; var pool = movement["physicalPoolId"].AsInt64;
        var source = new InventorySource(X.Namespace, row["_id"].AsInt64, "reserve", pool);
        var facts = c["allocations"].AsBsonArray.Where(value => value["poolId"].AsInt64 == pool).Select(value => B.Allocation(value.AsBsonDocument)).ToArray();
        if (row["state"] != "confirmed" || movement["sourceEvent"] != source.EventKey || movement["sourceRevision"] != c["revision"] ||
            movement["actorId"] != c["actorId"] || movement["actorGrantVersion"] != c["actorGrantVersion"] || movement["recordedAt"].CompareTo(c["confirmedAt"]) < 0 ||
            movement["reason"] != c["reason"] || movement["correlationId"] != c["correlationId"] ||
            movement["source"] != new BsonDocument { { "namespace", source.Namespace }, { "documentId", source.DocumentId }, { "eventKind", "reserve" }, { "occurrence", source.Occurrence } } ||
            facts.Length is < 1 or > 100 || facts.Length != movement["legs"].AsBsonArray.Count || facts.Select(fact => fact.Change.Id).Distinct().Count() != facts.Length)
            throw X.Unavailable();
        foreach (var fact in facts) {
            var leg = movement["legs"].AsBsonArray.SingleOrDefault(value => value["balanceId"] == fact.Change.Id) ?? throw X.Unavailable();
            var before = InventoryBson.ReadBalance(leg["before"].AsBsonDocument);
            if (fact.Pool.Id != pool || movement["poolRevision"] != fact.Pool.Revision || before.Id != fact.Change.Id || before.PhysicalPoolId != fact.Pool.Id ||
                before.Balance.Key != fact.Change.Key || before.Balance.Revision != fact.Change.ExpectedRevision || leg["packages"] != fact.Change.Packages ||
                leg["action"] != "Reserve" ||
                leg["after"] != InventoryBson.Balance(before with { Balance = StockBalancePolicy.Reserve(before.Balance, fact.Change.ExpectedRevision, fact.Change.Packages) }))
                throw X.Unavailable();
        }
    }

    // Confirmed replacements of an order up to a revision, each bound to its approval and confirmation hashes (the full proof
    // runs in the order graph replay); callers take only their allocations.
    private static async Task<BsonDocument[]> ReplacementOriginsAsync(IMongoDatabase database, IClientSessionHandle tx, BsonDocument order,
        long maximumRevision, CancellationToken ct) {
        var rows = await database.GetCollection<BsonDocument>(OrderReplacementSchemas.Collection).Find(tx, F.Eq("orderId", order["_id"]) & F.Eq("state", "confirmed") &
            F.Lte("confirmation.revision", maximumRevision)).Sort(new BsonDocument("confirmation.revision", 1)).Limit(103).ToListAsync(ct);
        if (rows.Count > 102 || rows.Any(row => row["recordHash"] != X.Hash(row) || row["confirmation"]["confirmationHash"] != X.ConfirmationHash(row))) throw X.Unavailable();
        return [.. rows];
    }
    private static IEnumerable<BsonValue> ReplacementAllocations(IEnumerable<BsonDocument> rows) =>
        rows.SelectMany(row => row["confirmation"]["allocations"].AsBsonArray);

    private static async Task<OrderStockSourceEvent> ReadReplacementStockSourceAsync(IMongoDatabase database, IClientSessionHandle tx,
        long id, bool requireReceipt, IClock clock, CancellationToken ct) {
        var found = await database.GetCollection<BsonDocument>(OrderReplacementSchemas.Collection).Find(tx, F.Eq("_id", id) & OrderReplacementSchemas.Validator())
            .SingleOrDefaultAsync(ct) ?? throw X.Unavailable();
        var order = await database.GetCollection<BsonDocument>(B.Orders).Find(tx, F.Eq("_id", found["orderId"]) & OrderLineageSchemas.OrderValidator(B.Orders))
            .SingleOrDefaultAsync(ct) ?? throw X.Unavailable();
        if (B.SnapshotHash(order) != order["snapshotHash"].AsString) throw X.Unavailable();
        var row = await new OrderReplacementRecords(database, clock).ReadAsync(tx, id, ct, requireReceipt) ?? throw X.Unavailable();
        if (row["confirmation"].IsBsonNull) throw X.Unavailable();
        var c = row["confirmation"].AsBsonDocument; var revision = c["revision"].AsInt64;
        var substitutions = await SubstitutionOriginsAsync(database, tx, order, clock, ct, revision);
        var replacements = await ReplacementOriginsAsync(database, tx, order, revision, ct);
        var pools = order["allocations"].AsBsonArray.Concat(substitutions.SelectMany(value => value["allocations"].AsBsonArray)).Concat(ReplacementAllocations(replacements))
            .Select(value => value["poolId"].AsInt64).Distinct().Order().ToArray();
        var ids = c["reservationIds"].AsBsonArray; var introduced = c["allocations"].AsBsonArray; var effects = new BsonArray();
        for (var index = 0; index < ids.Count; index++) {
            var actual = await database.GetCollection<BsonDocument>(B.Reservations).Find(tx, F.Eq("_id", ids[index]) & OrderLineageSchemas.OrderValidator(B.Reservations))
                .SingleOrDefaultAsync(ct) ?? throw X.Unavailable();
            var after = new BsonDocument { { "revision", 1L }, { "remaining", introduced[index]["packages"] }, { "released", 0L }, { "dispatched", 0L } };
            if (actual["orderId"] != order["_id"] || actual["suborderId"] != row["suborderId"] || actual["allocation"] != introduced[index] ||
                !requireReceipt && OrderStockSourceRecords.State(actual) != after) throw X.Unavailable();
            effects.Add(new BsonDocument { { "reservationId", ids[index] }, { "orderId", order["_id"] }, { "suborderId", row["suborderId"] },
                { "allocation", introduced[index].DeepClone() }, { "before", BsonNull.Value }, { "after", after } });
        }
        return new("replacement", id, row, pools, X.ConfirmAudit(row), c["confirmedAt"], effects);
    }

    // Order graph replay of one confirmed replacement: one revision step that adds only its own new reservations.
    private async Task VerifyReplacementHistoryAsync(IClientSessionHandle tx, BsonDocument order, BsonDocument supplied, ReplayState s,
        IReadOnlyCollection<BsonDocument> actual, CancellationToken ct) {
        var row = await new OrderReplacementRecords(database, clock).ReadAsync(tx, supplied["_id"].AsInt64, ct) ?? throw Invalid();
        if (row != supplied || row["confirmation"].IsBsonNull || row["orderId"] != order["_id"]) throw Invalid();
        var c = row["confirmation"].AsBsonDocument; var subId = new LongId(row["suborderId"].AsInt64);
        if (s.Cancelled || !OrderSpendingPolicy.CanAcceptAtStore(s.State) || !s.Accepted.Contains(subId) || s.Rejected.Contains(subId) ||
            c["expectedRevision"] != s.Revision || c["revision"] != s.Revision + 1 || c["dispatchSequence"] != s.DispatchSequence ||
            OrderDraftBson.Time(c["confirmedAt"]) < s.LastAt || row["orderSnapshot"] != order["snapshotHash"]) throw Invalid();
        var sub = await Rows(B.Suborders).Find(tx, F.Eq("_id", subId.Value) & F.Eq("orderId", order["_id"])).SingleOrDefaultAsync(ct) ?? throw Invalid();
        var line = s.Catalog.Lines.SingleOrDefault(value => value.Definition.SkuId.Value == row["skuId"].AsInt64 && value.LineRevision == row["lineRevision"].AsInt64)
            ?? throw Invalid();
        var owner = line.FulfillmentOwner; var ids = c["reservationIds"].AsBsonArray; var allocations = c["allocations"].AsBsonArray;
        if (owner != CatalogRepository.Owner(sub["owner"].AsBsonDocument) || ids.Distinct().Count() != ids.Count) throw Invalid();
        for (var index = 0; index < allocations.Count; index++) {
            var allocation = B.Allocation(allocations[index].AsBsonDocument);
            if (allocation.SkuId != line.Definition.SkuId.Value || allocation.Change.Key.DefinitionId != line.Definition.Id ||
                allocation.Pool.Location.OrganizationId.Value != owner.OrganizationId || allocation.Pool.Location.ShopId.Value != owner.ShopId ||
                allocation.Pool.Location.ChannelId.Value != owner.ChannelId || owner.WarehouseId is { } warehouse && allocation.Pool.Location.WarehouseId.Value != warehouse ||
                s.Reservations.ContainsKey(ids[index].AsInt64)) throw Invalid();
            var live = actual.SingleOrDefault(value => value["_id"] == ids[index]) ?? throw Invalid();
            if (live["orderId"] != order["_id"] || live["suborderId"] != subId.Value || live["allocation"] != allocations[index]) throw Invalid();
            var initial = live.DeepClone().AsBsonDocument; initial["revision"] = 1L; initial["remaining"] = allocations[index]["packages"];
            initial["released"] = 0L; initial["dispatched"] = 0L; s.Reservations.Add(ids[index].AsInt64, initial);
        }
        OrderReservationHistoryLimits.Require(s.Reservations.Values);
        foreach (var pool in allocations.Select(value => value["poolId"].AsInt64).Distinct()) {
            var source = new InventorySource(X.Namespace, row["_id"].AsInt64, "reserve", pool);
            var movement = await Rows("movements").Find(tx, F.Eq("sourceEvent", source.EventKey) & InventoryMovementSchemas.Validator()).SingleOrDefaultAsync(ct) ?? throw Invalid();
            RequireReplacementMovement(row, movement);
        }
    }
}

/// <summary>Inventory source of a replacement confirmation's reserve movements: only the confirming buyer's own pending command,
/// whose new reservations exist exactly as confirmed.</summary>
internal sealed class OrderReplacementSourceReader(IMongoDatabase database, IClock clock, BsonDocument order, Func<CancellationToken, Task> finalAuthority) : IInventorySourceReader
{
    public string Namespace => X.Namespace;
    public IMongoDatabase Database => database;
    public async Task<InventorySourceSnapshot> ReadAndFenceAsync(IClientSessionHandle tx, ActorContext actor, InventorySource source, long expectedRevision, CancellationToken ct) {
        if (source.Namespace != Namespace || source.EventKind != "reserve") throw X.Unavailable();
        var f = Builders<BsonDocument>.Filter;
        var row = await new OrderReplacementRecords(database, clock).ReadAsync(tx, source.DocumentId, ct, requireReceipt: false) ?? throw X.Unavailable();
        var c = row["confirmation"];
        if (c.IsBsonNull || c["actorId"] != actor.UserId || c["actorGrantVersion"] != actor.GrantVersion || c["revision"] != expectedRevision || row["orderId"] != order["_id"])
            throw X.Unavailable();
        var receipt = await database.GetCollection<BsonDocument>("idempotencyRecords").Find(tx, new BsonDocument {
            { "actorId", actor.UserId }, { "operation", X.ConfirmOperation }, { "key", c["requestKey"] } }).SingleOrDefaultAsync(ct);
        if (receipt is null || receipt["bodyHash"] != c["bodyHash"] || receipt["result"] != new BsonDocument()) throw X.Unavailable();
        var allocations = c["allocations"].AsBsonArray; var ids = c["reservationIds"].AsBsonArray;
        var facts = allocations.Where(value => value["poolId"].AsInt64 == source.Occurrence).Select(value => B.Allocation(value.AsBsonDocument)).ToArray();
        if (facts.Length is < 1 or > 100 || facts.Select(value => value.Pool).Distinct().Count() != 1) throw X.Unavailable();
        foreach (var fact in facts) {
            var reservationId = ids[allocations.IndexOf(B.Allocation(fact))];
            var reservations = database.GetCollection<BsonDocument>(B.Reservations);
            var actual = await reservations.Find(tx, f.Eq("_id", reservationId) & f.Eq("orderId", row["orderId"]) & OrderLineageSchemas.OrderValidator(B.Reservations))
                .SingleOrDefaultAsync(ct) ?? throw X.Unavailable();
            if (actual["suborderId"] != row["suborderId"] || actual["allocation"] != B.Allocation(fact) || actual["revision"] != 1L ||
                actual["remaining"] != fact.Change.Packages || actual["released"] != 0L || actual["dispatched"] != 0L || actual["fence"].AsInt64 >= long.MaxValue - 1)
                throw X.Unavailable();
            if ((await reservations.UpdateOneAsync(tx, actual, Builders<BsonDocument>.Update.Inc("fence", 1L), cancellationToken: ct)).ModifiedCount != 1) throw X.Unavailable();
        }
        await finalAuthority(ct);
        return new(source, expectedRevision, facts[0].Pool, [.. facts.Select(value => value.Change with { Action = InventoryBalanceAction.Reserve })]);
    }
}
