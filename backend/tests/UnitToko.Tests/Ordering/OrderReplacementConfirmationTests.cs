using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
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
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Mongo.Migrations;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Documents;
using X = UnitToko.Platform.Ordering.OrderReplacementBson;

namespace UnitToko.Tests.Ordering;

/// <summary>J07 slice 2: the order's own buyer confirms an approved replacement. Only this command reserves finite stock, through
/// the real source capture; it never charges, credits or invoices, and its shipment is never an invoice source.</summary>
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class OrderReplacementConfirmationTests(MongoFixture fixture)
{
    private static readonly GrantScope Shop = OrderReplacementTestData.Shop;
    private static readonly string[] MoneyTables = [InvoiceBson.Invoices, InvoiceBson.Allocations, "journalEntries", "paymentDrafts", "payments"];

    private static async Task<(OrderReplacementTestData.Flow Flow, string RecordHash)> ApprovedAsync(MongoFixture fixture, bool stock) {
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "replacement"); var data = flow.Data;
        try {
            var approver = await data.Base.AddActorAsync(790431, Shop, Permissions.CaseRead, Permissions.OrderAccept);
            await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId);
            await flow.Service.ApproveReplacementAsync(approver, flow.CaseId, flow.ReturnId, flow.ResolutionHash, 1, GenuineFiniteDispatchTestData.Meta("j07c-approval"));
            if (stock) await OrderReplacementTestData.ConvertSecondCartonAsync(data);
            var row = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync();
            return (flow, row["recordHash"].AsString);
        } catch { await data.DisposeAsync(); throw; }
    }
    private static BsonDocument Only(BsonDocument snapshot, IEnumerable<string> names) => new(names.Select(name => new BsonElement(name, snapshot[name])));

    [WindowsStorageFact]
    public async Task Buyer_confirms_once_reserving_finite_stock_without_money_and_everyone_else_is_refused() {
        using var seals = new OrderReplacementTestData.Seals();
        var (flow, hash) = await ApprovedAsync(fixture, stock: true); await using var data = flow.Data;
        var orders = data.Orders;
        Task<BsonDocument> Confirm(ActorContext actor, string key, string? recordHash = null) =>
            orders.ConfirmReplacementAsync(actor, flow.ReturnId, recordHash ?? hash, GenuineFiniteDispatchTestData.Meta(key));
        var stranger = await data.Base.AddActorAsync(790432, CatalogAuthoringTestData.Audience, Permissions.InvoiceRead);
        var staff = await data.Base.AddActorAsync(790433, Shop, Permissions.CaseRead, Permissions.OrderAccept, Permissions.OrderSubmit);
        await OrderReplacementTestData.SeedPeopleAsync(data, stranger.UserId, staff.UserId);
        var before = await OrderReplacementTestData.SnapshotAsync(data); var view = await orders.ReadOwnAsync(data.Buyer, data.OrderId);

        // Staff facts are never authority to reserve stock; neither is another account without the order.
        foreach (var (actor, who) in new[] { (data.Dispatcher, "dispatcher"), (flow.Maker, "maker"), (staff, "staff"), (stranger, "stranger") })
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => Confirm(actor, "j07c-refused-" + who));
        Assert.Equal("order_replacement_changed",
            (await Assert.ThrowsAsync<PersistenceConflictException>(() => Confirm(data.Buyer, "j07c-stale", new string('0', 64)))).Code);
        Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data));

        // The replacement stock and the sold stock were converted from one source lot: tampering with either conversion refuses the confirmation.
        var conversions = data.Rows("packConversions"); var bypass = new ReplaceOptions { BypassDocumentValidation = true };
        var siblings = await conversions.Find(new BsonDocument()).ToListAsync(); Assert.Equal(2, siblings.Count);
        foreach (var sibling in siblings) {
            var tampered = sibling.DeepClone().AsBsonDocument; tampered["bodyHash"] = new string('0', 64); var only = new BsonDocument("_id", sibling["_id"]);
            await conversions.ReplaceOneAsync(only, tampered, bypass);
            Assert.NotNull(await Record.ExceptionAsync(() => Confirm(data.Buyer, "j07c-tampered-" + sibling["_id"])));
            await conversions.ReplaceOneAsync(only, sibling, bypass);
        }
        Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data));

        // Two concurrent confirmations: exactly one effect.
        var attempts = await Task.WhenAll(Record.ExceptionAsync(() => Confirm(data.Buyer, "j07c-race-a")), Record.ExceptionAsync(() => Confirm(data.Buyer, "j07c-race-b")));
        Assert.Single(attempts, error => error is null);
        var key = attempts[0] is null ? "j07c-race-a" : "j07c-race-b";
        var row = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync();
        Assert.Equal("confirmed", row["state"].AsString); Assert.Equal(data.Buyer.UserId, row["confirmation"]["actorId"].AsInt64);
        var reservationIds = row["confirmation"]["reservationIds"].AsBsonArray;
        var reservations = await data.Rows("reservations").Find(Builders<BsonDocument>.Filter.In("_id", reservationIds)).ToListAsync();
        Assert.Equal(reservationIds.Count, reservations.Count);
        Assert.Equal(1L, reservations.Sum(value => value["remaining"].AsInt64));
        Assert.All(reservations, value => Assert.Equal(data.SuborderId, value["suborderId"].AsInt64));
        var after = await OrderReplacementTestData.SnapshotAsync(data);
        Assert.Equal(before["reservations"].AsBsonArray.Count + reservationIds.Count, after["reservations"].AsBsonArray.Count);
        var reserved = after["stockBalances"].AsBsonArray.Sum(value => value["reserved"].AsInt64) - before["stockBalances"].AsBsonArray.Sum(value => value["reserved"].AsInt64);
        Assert.True(reserved > 0);
        Assert.Equal(Only(before, MoneyTables), Only(after, MoneyTables));
        Assert.Equal(1, await data.Rows("movements").CountDocumentsAsync(new BsonDocument("source.namespace", X.Namespace)));

        // Replay returns the same result; the same key with another payload conflicts; a second confirmation is refused.
        var replay = await Confirm(data.Buyer, key);
        Assert.Equal(new BsonDocument { { "returnId", flow.ReturnId }, { "caseId", flow.CaseId }, { "orderId", data.OrderId }, { "suborderId", data.SuborderId },
            { "skuId", data.SkuId }, { "packages", 1L }, { "state", "confirmed" }, { "stockReserved", true }, { "confirmedAt", row["confirmation"]["confirmedAt"] },
            { "operation", "ordering.replacement.confirm" } }, replay);
        Assert.Equal(replay, await Confirm(data.Buyer, key));
        await Assert.ThrowsAsync<PersistenceConflictException>(() => Confirm(data.Buyer, key, new string('1', 64)));
        await Assert.ThrowsAsync<PersistenceConflictException>(() => Confirm(data.Buyer, "j07c-again"));
        Assert.Equal(after, await OrderReplacementTestData.SnapshotAsync(data));

        // Order history and progress accept the confirmed replacement: one revision step, unchanged money.
        var progressed = await orders.ReadOwnAsync(data.Buyer, data.OrderId);
        Assert.Equal(view.Progress.Revision + 1, progressed.Progress.Revision);
        Assert.Equal(view.Total, progressed.Total); Assert.Equal(view.Tax, progressed.Tax); 
        // Compared as text: the quote holds immutable arrays, which compare by reference.
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(view.Catalog), System.Text.Json.JsonSerializer.Serialize(progressed.Catalog));
        _ = await orders.ReadFulfillmentOrderAsync(data.Dispatcher, data.SuborderId);
        _ = await data.Unit.ExecuteAsync((tx, ct) => orders.ReadStockSourceGraphAsync(tx, data.OrderId, ct));
    }

    [WindowsStorageFact]
    public async Task Insufficient_finite_stock_refuses_cleanly_and_changes_nothing() {
        using var seals = new OrderReplacementTestData.Seals();
        var (flow, hash) = await ApprovedAsync(fixture, stock: false); await using var data = flow.Data;
        var before = await OrderReplacementTestData.SnapshotAsync(data);
        var approved = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync();
        var error = await Assert.ThrowsAsync<DomainValidationException>(() =>
            data.Orders.ConfirmReplacementAsync(data.Buyer, flow.ReturnId, hash, GenuineFiniteDispatchTestData.Meta("j07c-no-stock")));
        Assert.Equal("order_stock_unavailable", error.Code);
        Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data));
        Assert.Equal(approved, await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync());
        Assert.Equal(0, await data.Rows("idempotencyRecords").CountDocumentsAsync(new BsonDocument("operation", "ordering.replacement.confirm")));
    }

    [WindowsStorageFact]
    public async Task Replacement_shipment_is_never_invoiced_and_a_tampered_confirmation_is_refused() {
        using var seals = new OrderReplacementTestData.Seals();
        var (flow, hash) = await ApprovedAsync(fixture, stock: true); await using var data = flow.Data;
        await data.Orders.ConfirmReplacementAsync(data.Buyer, flow.ReturnId, hash, GenuineFiniteDispatchTestData.Meta("j07c-confirm"));
        var row = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync();
        var replacementReservation = row["confirmation"]["reservationIds"].AsBsonArray.Single().AsInt64;
        var before = await OrderReplacementTestData.SnapshotAsync(data);

        // The replacement ships through the ordinary preparation, dispatch, courier and receipt owners.
        var source = await data.Orders.ReadFulfillmentOrderAsync(data.Dispatcher, data.SuborderId);
        var previous = (await data.Preparations.ReadAsync(data.Dispatcher, data.SuborderId))!;
        await data.Preparations.SaveAsync(data.Dispatcher, data.SuborderId, previous.Revision, source.Review, [new(new(data.SkuId), 1)],
            GenuineFiniteDispatchTestData.Meta("j07c-preparation"));
        var ready = await data.Dispatch.ReadPreparationAsync(data.Dispatcher, data.SuborderId);
        var lot = Assert.Single(ready.Lots, value => value.Reservation.ReservationId.Value == replacementReservation);
        var review = await data.Dispatch.PreviewAsync(data.Dispatcher, data.SuborderId, ready.PreparationId.Value, ready.PreparationRevision,
            data.Courier.UserId, [new(lot.Reservation.ReservationId, 1)]);
        var shipmentId = (await data.DispatchAsync(review, "j07c-dispatch"))["shipmentId"].AsInt64;
        var document = await flow.Documents.IssueAsync(data.Dispatcher, shipmentId, 1, GenuineFiniteDispatchTestData.Meta("j07c-document"));
        var challenge = await flow.Receipts.IssueChallengeAsync(data.Courier, shipmentId, document.Id.Value, data.Buyer.UserId, GenuineFiniteDispatchTestData.Meta("j07c-challenge"));
        var lines = await flow.Receipts.ReviewAsync(data.Buyer, challenge.Id.Value, challenge.Token!);
        var declarations = lines.Lines.Select(line => new ReceiptLineDeclaration(line.SkuId, new(line.Packages, 0), new(0, 0), new(0, 0), null,
            long.Parse(line.LineRevision, CultureInfo.InvariantCulture))).ToImmutableArray();
        var receipt = await flow.Receipts.ConfirmAsync(data.Buyer, challenge.Id.Value, challenge.Token!, DeliveryReceiptPolicy.ConsentVersion, true, declarations,
            GenuineFiniteDispatchTestData.Meta("j07c-receipt"));

        // Never an invoice source: not a candidate, refused when selected, and the original invoice budget is unchanged.
        Assert.DoesNotContain((await flow.Invoices.CandidatesAsync(flow.Finance)).Items, item => item.ShipmentId.Value == shipmentId);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => flow.Invoices.PreviewAsync(flow.Finance, [new InvoiceReceiptSelection(receipt.ShipmentId, receipt.Id)]));
        var after = await OrderReplacementTestData.SnapshotAsync(data); var untouched = MoneyTables.Where(name => name != "journalEntries").ToArray();
        Assert.Equal(Only(before, untouched), Only(after, untouched));
        // The goods left the shelf, so their cost is booked once; no revenue, receivable or tax entry exists for the replacement.
        var journals = before["journalEntries"].AsBsonArray.Count;
        Assert.Equal(before["journalEntries"].AsBsonArray, after["journalEntries"].AsBsonArray.Take(journals));
        var cost = Assert.Single(after["journalEntries"].AsBsonArray.Skip(journals))["source"].AsBsonDocument;
        Assert.Equal("dispatchCogs", cost["eventKind"].AsString); Assert.Equal(shipmentId, cost["documentId"].AsInt64);
        _ = await data.Orders.ReadOwnAsync(data.Buyer, data.OrderId);

        // A tampered confirmation is refused by order history, never repaired.
        await data.Rows(OrderReplacementSchemas.Collection).UpdateOneAsync(new BsonDocument("_id", flow.ReturnId),
            Builders<BsonDocument>.Update.Set("confirmation.allocations.0.packages", 2L));
        await Assert.ThrowsAnyAsync<Exception>(() => data.Orders.ReadOwnAsync(data.Buyer, data.OrderId));
    }
}
