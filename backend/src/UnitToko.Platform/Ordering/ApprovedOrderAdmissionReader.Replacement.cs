using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Inventory;
using UnitToko.Modules.Ordering;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Inventory;
using UnitToko.Platform.Mongo.Migrations;
using B = UnitToko.Platform.Ordering.OrderSubmissionBson;
using X = UnitToko.Platform.Ordering.OrderReplacementBson;

namespace UnitToko.Platform.Ordering;

/// <summary>Stock-only admission of a confirmed after-sales replacement. The buyer's own session supplies buyer and finite-stock
/// authority through the real source capture; no commercial, spending or postal terms are read or stored, because a replacement
/// is settled by goods and never charged.</summary>
internal sealed partial class ApprovedOrderAdmissionReader
{
    private sealed class ReplacementFrame(ActorContext actor, AuthorizationSnapshot authority, IClientSessionHandle tx, DateTimeOffset at,
        OrderDraftInput input, ImmutableArray<Lot> lots, ImmutableArray<CandidateSet> candidates) {
        internal ActorContext Actor { get; } = actor; internal AuthorizationSnapshot Authority { get; } = authority;
        internal IClientSessionHandle Tx { get; } = tx; internal DateTimeOffset At { get; } = at;
        internal long Number { get; } = tx.WrappedCoreSession.CurrentTransaction.TransactionNumber;
        internal OrderDraftInput Input { get; } = input; internal ImmutableArray<Lot> Lots { get; } = lots;
        internal ImmutableArray<CandidateSet> Candidates { get; } = candidates;
        internal BsonArray Allocations => new(Lots.Select(lot => B.Allocation(lot.Allocation)));
        internal long? ReturnId;
    }
    private readonly ConditionalWeakTable<IClientSessionHandle, ReplacementFrame> replacementFrames = new();

    internal async Task<ImmutableArray<OrderStockAllocation>> ReadForReplacementAsync(IClientSessionHandle tx, ActorContext actor, OrderDraftInput input,
        OrderCatalogQuote quote, CancellationToken ct) {
        new InventoryRepository(database).RequireSession(tx); input = OrderDraftPolicy.Copy(input);
        if (actor.Session is null || quote is null || quote.Lines.IsDefaultOrEmpty || quote.Lines.Length != 1 || input.Selections.Length != 1) throw Unavailable();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(clock.UtcNow.ToUnixTimeMilliseconds());
        var authority = await authorization.LoadAsync(actor, tx, ct); buyers.Require(actor, authority, input.Context);
        var (lots, candidates) = await SelectLotsAsync(actor, authority, tx, input, quote, ct, amendment: true);
        replacementFrames.AddOrUpdate(tx, new(actor, authority, tx, at, input, lots, candidates));
        return [.. lots.Select(lot => lot.Allocation)];
    }
    internal void BindReplacement(IClientSessionHandle tx, ActorContext actor, BsonArray allocations, long returnId) {
        var frame = RequireReplacement(tx, actor, allocations);
        if (returnId <= 0 || frame.ReturnId is not null) throw Unavailable(); frame.ReturnId = returnId;
    }
    internal void RequireReplacementCurrent(IClientSessionHandle tx, ActorContext actor, BsonArray allocations) => _ = RequireReplacement(tx, actor, allocations);
    private ReplacementFrame RequireReplacement(IClientSessionHandle tx, ActorContext actor, BsonArray allocations) {
        new InventoryRepository(database).RequireSession(tx);
        if (!replacementFrames.TryGetValue(tx, out var frame) || frame.Actor != actor || !ReferenceEquals(frame.Tx, tx) ||
            tx.WrappedCoreSession.CurrentTransaction.TransactionNumber != frame.Number || clock.UtcNow < frame.At || allocations != frame.Allocations) throw Unavailable();
        buyers.Require(actor, frame.Authority, frame.Input.Context);
        foreach (var lot in frame.Lots) {
            lot.Source.RequireContext(sources, actor, frame.Authority, tx, frame.Input.Context, lot.Line);
            lot.Physical.Require(database, tx);
        }
        return frame;
    }
    // After the confirmation wrote: sources still current, candidate lots unchanged apart from this reserve, the exact reserved
    // balance and lot value, and the confirmation's own reservations and movements.
    internal async Task CompleteReplacementAsync(IClientSessionHandle tx, ActorContext actor, BsonArray allocations, CancellationToken ct) {
        var frame = RequireReplacement(tx, actor, allocations);
        if (frame.ReturnId is not { } returnId) throw Unavailable("order_replacement_owner_unavailable");
        foreach (var source in frame.Lots.Select(lot => lot.Source).Distinct()) await source.FenceAsync(ct);
        await RecheckCandidatesAsync(tx, frame.Candidates, frame.Lots, null, ct);
        foreach (var lot in frame.Lots)
            await RequireOwnReservedValueAsync(tx, lot, lot.Physical.Before with { Balance = StockBalancePolicy.Reserve(lot.Physical.Before.Balance,
                lot.Allocation.Change.ExpectedRevision, lot.Allocation.Change.Packages) }, ct);
        await RequireReplacementReserveAsync(frame, returnId, ct);
        await buyers.FenceAsync(actor, frame.Authority, tx, [frame.Input.Context], ct);
        _ = RequireReplacement(tx, actor, allocations);
    }
    private async Task RequireReplacementReserveAsync(ReplacementFrame frame, long returnId, CancellationToken ct) {
        var row = await Rows(OrderReplacementSchemas.Collection).Find(frame.Tx, F.Eq("_id", returnId) & OrderReplacementSchemas.Validator()).SingleOrDefaultAsync(ct)
            ?? throw Unavailable("order_replacement_owner_unavailable");
        var c = row["confirmation"];
        if (row["state"] != "confirmed" || row["recordHash"] != X.Hash(row) || c["confirmationHash"] != X.ConfirmationHash(row) ||
            c["actorId"] != frame.Actor.UserId || c["actorGrantVersion"] != frame.Actor.GrantVersion || c["allocations"] != frame.Allocations ||
            c["confirmedAt"].ToUniversalTime() < frame.At.UtcDateTime) throw Unavailable("order_replacement_owner_unavailable");
        var ids = c["reservationIds"].AsBsonArray;
        var reservations = await Rows(B.Reservations).Find(frame.Tx, F.In("_id", ids)).Limit(101).ToListAsync(ct);
        if (reservations.Count != frame.Lots.Length || reservations.Count != ids.Count || reservations.Any(value => value["orderId"] != row["orderId"] ||
            value["suborderId"] != row["suborderId"] || value["revision"] != 1L || value["remaining"] != value["allocation"]["packages"] || value["released"] != 0L ||
            value["dispatched"] != 0L || value["allocation"] != c["allocations"][ids.IndexOf(value["_id"])])) throw Unavailable("order_replacement_owner_unavailable");
        foreach (var pool in frame.Lots.GroupBy(lot => lot.Allocation.Pool.Id)) {
            var source = new InventorySource(X.Namespace, returnId, "reserve", pool.Key);
            var movement = await Rows("movements").Find(frame.Tx, F.Eq("sourceEvent", source.EventKey) & InventoryMovementSchemas.Validator()).SingleOrDefaultAsync(ct)
                ?? throw Unavailable("order_replacement_owner_unavailable");
            OrderSubmissionService.RequireReplacementMovement(row, movement);
            // The legs start from exactly the balances this capture authenticated.
            if (pool.Any(lot => movement["legs"].AsBsonArray.Single(leg => leg["balanceId"] == lot.Allocation.Change.Id)["before"] != InventoryBson.Balance(lot.Physical.Before)))
                throw Unavailable("order_replacement_owner_unavailable");
        }
    }
}
