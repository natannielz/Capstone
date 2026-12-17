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
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Mongo.Migrations;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Documents;
using X = UnitToko.Platform.Ordering.OrderReplacementBson;

namespace UnitToko.Tests.Ordering;

/// <summary>J07 slice 1: an independent order.accept holder approves an inspected `replacement` resolution. Real order, finite
/// dispatch, receipt, invoice and after-sales owners; invoice policy admission is synthetic as in OrderSubstitutionInvoiceTests.</summary>
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class OrderReplacementApprovalTests(MongoFixture fixture)
{
    private static readonly GrantScope Shop = OrderReplacementTestData.Shop;
    [Fact]
    public void Approved_packages_are_whole_and_bounded_by_inspection_and_by_the_order_line() {
        Assert.True(X.Fits(1, 12, 12, 8));
        Assert.False(X.Fits(1, 11, 12, 8)); // less than one inspected package
        Assert.False(X.Fits(2, 23, 12, 8)); // whole packages only
        Assert.True(X.Fits(2, 24, 12, 8));
        Assert.False(X.Fits(3, 36, 12, 2)); // never more than the ordered line
        Assert.False(X.Fits(0, 12, 12, 8));
    }

    // Regression: the stock-source proof memo reused a child capture across history owners with different clocks, so a
    // buyer could not report a problem on an order dispatched from genuinely finite stock.
    [WindowsStorageFact]
    public async Task Buyer_reports_a_problem_on_an_order_dispatched_from_finite_stock() {
        using var seals = new OrderReplacementTestData.Seals();
        var flow = await OrderReplacementTestData.SetupAsync(fixture, null); await using var data = flow.Data;
        var view = await flow.Service.ReadAsync(data.Buyer, flow.CaseId);
        Assert.Equal(flow.CaseId, view.Id.Value); Assert.Equal("requested", view.State);
    }

    [WindowsStorageFact]
    public async Task Independent_order_accept_holder_approves_once_without_stock_or_money_and_everyone_else_is_refused() {
        using var seals = new OrderReplacementTestData.Seals();
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "replacement"); await using var data = flow.Data; var service = flow.Service;
        var approver = await data.Base.AddActorAsync(790411, Shop, Permissions.CaseRead, Permissions.OrderAccept);
        var rival = await data.Base.AddActorAsync(790412, Shop, Permissions.CaseRead, Permissions.OrderAccept);
        var twin = await data.Base.AddActorAsync(790413, Shop, Permissions.CaseRead, Permissions.OrderAccept);
        var reader = await data.Base.AddActorAsync(790414, Shop, Permissions.CaseRead);
        var elsewhere = await data.Base.AddActorAsync(790415, Shop, Permissions.CaseRead);
        await data.Base.AddGrantAsync(elsewhere, 790416, CatalogAuthoringTestData.OtherOwner, [Permissions.OrderAccept]);
        await data.Base.AddGrantAsync(flow.Maker, 790417, Shop, [Permissions.OrderAccept]);
        await data.Base.AddGrantAsync(data.Buyer, 790418, Shop, [Permissions.CaseRead, Permissions.OrderAccept]);
        await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId, rival.UserId, twin.UserId, reader.UserId, elsewhere.UserId);
        // The twin is another account of the resolution maker.
        await PersonTestData.SetEquivalenceAsync(data.Unit, data.Database, flow.Maker.UserId, twin.UserId, shared: true);
        Task<BsonDocument> Approve(ActorContext actor, string key, long packages = 1) =>
            service.ApproveReplacementAsync(actor, flow.CaseId, flow.ReturnId, flow.ResolutionHash, packages, GenuineFiniteDispatchTestData.Meta(key));
        var before = await OrderReplacementTestData.SnapshotAsync(data);

        foreach (var (actor, who) in new[] { (flow.Maker, "maker"), (data.Buyer, "buyer"), (twin, "twin"), (reader, "no-accept"), (elsewhere, "other-shop") })
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => Approve(actor, "j07-refused-" + who));
        await Assert.ThrowsAsync<DomainValidationException>(() => Approve(approver, "j07-two-packages", 2));
        await Assert.ThrowsAsync<PersistenceConflictException>(() => service.ApproveReplacementAsync(approver, flow.CaseId, flow.ReturnId, new string('0', 64), 1,
            GenuineFiniteDispatchTestData.Meta("j07-stale-resolution")));
        Assert.Equal(0, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));

        var attempts = await Task.WhenAll(Record.ExceptionAsync(() => Approve(approver, "j07-race-a")), Record.ExceptionAsync(() => Approve(rival, "j07-race-b")));
        Assert.Single(attempts, error => error is null);
        var row = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument()).SingleAsync();
        var (winner, key, loser) = row["actorId"] == approver.UserId ? (approver, "j07-race-a", rival) : (rival, "j07-race-b", approver);
        Assert.Equal("approved", row["state"].AsString); Assert.Equal(BsonNull.Value, row["confirmation"]); Assert.Equal(1L, row["packages"].AsInt64);
        Assert.Equal(data.OrderId, row["orderId"].AsInt64); Assert.Equal(data.SuborderId, row["suborderId"].AsInt64); Assert.Equal(data.SkuId, row["skuId"].AsInt64);

        var replay = await Approve(winner, key);
        Assert.False(replay["stockReserved"].AsBoolean); Assert.Equal("approved", replay["state"].AsString); Assert.Equal(flow.ReturnId, replay["returnId"].AsInt64);
        Assert.Equal(replay, await Approve(winner, key));
        await Assert.ThrowsAsync<PersistenceConflictException>(() => Approve(winner, key, 2));
        await Assert.ThrowsAsync<PersistenceConflictException>(() => Approve(loser, "j07-after-approval"));
        Assert.Equal(1, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data));

        // An altered approval is refused when read, never repaired.
        await data.Rows(OrderReplacementSchemas.Collection).UpdateOneAsync(new BsonDocument("_id", flow.ReturnId), Builders<BsonDocument>.Update.Inc("lineRevision", 1L));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => Approve(winner, key));
    }

    [WindowsStorageFact]
    public async Task Return_inspected_as_another_product_is_never_replaced() {
        using var seals = new OrderReplacementTestData.Seals();
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "replacement", "different"); await using var data = flow.Data;
        var approver = await data.Base.AddActorAsync(790422, Shop, Permissions.CaseRead, Permissions.OrderAccept); await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId);
        var denied = await Assert.ThrowsAsync<AuthorizationDeniedException>(() => flow.Service.ApproveReplacementAsync(approver, flow.CaseId, flow.ReturnId, flow.ResolutionHash, 1,
            GenuineFiniteDispatchTestData.Meta("j07-different")));
        Assert.Equal("order_replacement_unavailable", denied.Code);
        Assert.Equal(0, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));
    }

    [WindowsStorageFact]
    public async Task Non_replacement_resolution_is_refused_and_upgrade_from_the_previous_version_is_empty_and_keeps_existing_rows() {
        using var seals = new OrderReplacementTestData.Seals();
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "credit"); await using var data = flow.Data;
        var approver = await data.Base.AddActorAsync(790421, Shop, Permissions.CaseRead, Permissions.OrderAccept); await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => flow.Service.ApproveReplacementAsync(approver, flow.CaseId, flow.ReturnId, flow.ResolutionHash, 1,
            GenuineFiniteDispatchTestData.Meta("j07-credit")));
        Assert.Equal(0, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));

        // Back to the previous version: no history row, no storage, the version-114 transition contract.
        var version = new OrderReplacementMigration(data.Database).Version; var transitions = OrderStockSourceRecords.Transitions;
        Assert.NotEmpty(await data.Rows(transitions).Find(new BsonDocument()).ToListAsync());
        Assert.Equal(1, (await data.Rows("schemaMigrations").DeleteOneAsync(new BsonDocument("_id", version))).DeletedCount);
        await data.Database.DropCollectionAsync(OrderReplacementSchemas.Collection);
        await data.Database.RunCommandAsync<BsonDocument>(new BsonDocument { { "collMod", transitions }, { "validator", OrderSubstitutionSchemas.StockSourceValidator(transitions) },
            { "validationLevel", "strict" }, { "validationAction", "error" } });
        var before = await OrderReplacementTestData.SnapshotAsync(data); var resolutions = await data.Rows(ReturnResolutionRecords.Collection).Find(new BsonDocument()).ToListAsync();
        var migrations = new CollectionMigrations(data.Database, data.Clock);
        Assert.False(await migrations.IsCurrentAsync());
        await migrations.ApplyAsync();
        Assert.True(await migrations.IsCurrentAsync()); Assert.Equal(CollectionMigrations.CurrentVersion, version);
        Assert.Equal(0, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data)); Assert.Equal(resolutions, await data.Rows(ReturnResolutionRecords.Collection).Find(new BsonDocument()).ToListAsync());
        var definition = await AccountContactStorage.DefinitionAsync(data.Database, transitions, default);
        Assert.True(AccountContactStorage.SafeDefinition(definition!, OrderReplacementSchemas.StockSourceValidator(transitions)));
        await OrderReplacementSchemas.RequireStorageAsync(data.Database, default);
        // Running again changes nothing.
        await migrations.ApplyAsync(); Assert.Equal(before, await OrderReplacementTestData.SnapshotAsync(data));
    }
}
