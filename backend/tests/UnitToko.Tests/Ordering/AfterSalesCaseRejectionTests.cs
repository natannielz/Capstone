using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Fulfillment;
using UnitToko.Modules.Identity;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using D = UnitToko.Platform.Fulfillment.AfterSalesDecisionRecords;

namespace UnitToko.Tests.Ordering;
[Collection("Mongo")]
public sealed class AfterSalesCaseRejectionTests(MongoFixture fixture)
{
    [Fact]
    public async Task Independent_rejection_shows_the_buyer_only_the_public_explanation_and_closes_return_without_stock_or_money() {
        await using var data = await PaymentDraftData.CreateAsync(fixture);
        var catalog = data.Invoice.Order.Prices.Catalog; var buyer = data.Invoice.Order.Buyer; var reviewer = data.Invoice.Finance;
        await catalog.Base.AddGrantAsync(buyer, 99810, CatalogAuthoringTestData.Audience, [Permissions.CaseRead, Permissions.CaseRequest]);
        await catalog.Base.AddGrantAsync(reviewer, 99830, CatalogAuthoringTestData.Shop, [Permissions.CaseRead, Permissions.CaseManage]);
        foreach (var person in new[] { buyer.UserId, reviewer.UserId }) if (!await data.Invoice.Rows("personRecords").Find(new BsonDocument("_id", PersonTestData.PersonId(person))).AnyAsync())
            await PersonTestData.SeedDistinctPeopleAsync(data.Invoice.Order.Database, catalog.Clock, person);
        var service = new AfterSalesCaseService(data.Invoice.Order.Database, new(catalog.Client), new(data.Invoice.Order.Database), catalog.Clock, data.Invoice.Service);
        var source = await service.SourceAsync(buyer, data.Issued.Id.Value); var line = source.Lines[0];
        var requested = await service.RequestAsync(buyer, new(source.InvoiceId.Value, source.Binding, "damaged", [new(line.ReceiptId.Value, line.SkuId.Value, 2)]), CatalogPriceTestData.Meta("rejection-case"));
        var id = requested["caseId"].AsInt64;
        // The requesting buyer is never the checker of its own case.
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => service.ReadDecisionAsync(buyer, id));
        var review = await service.ReadDecisionAsync(reviewer, id); Assert.Equal("requested", review.State);
        var tables = new[] { UnitToko.Platform.Billing.InvoiceBson.Invoices, UnitToko.Platform.Billing.InvoiceBson.Allocations, "journalEntries", "movements", "reservations", "stockBalances", "lots",
            "returnQuarantineReceipts", "returnInspections", "returnResolutionRequests" };
        async Task<List<BsonDocument>> Business(string name) { var rows = await data.Invoice.Rows(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync(); foreach (var row in rows) { row.Remove("fence"); row.Remove("postingFence"); } return rows; }
        var before = new Dictionary<string, List<BsonDocument>>(); foreach (var table in tables) before[table] = await Business(table);

        const string explanation = "Foto menunjukkan segel utuh dan barang sesuai pesanan, jadi pengajuan ini ditolak";
        var input = new AfterSalesDecisionInput("reject", explanation, []);
        var metadata = CatalogPriceTestData.Meta("rejection-decision") with { Reason = "Catatan internal pemeriksa: kemasan tidak rusak" };
        await Assert.ThrowsAsync<UnitToko.Modules.Contracts.DomainValidationException>(() =>
            service.DecideAsync(reviewer, id, 1, review.Binding, input with { Lines = [new(line.ReceiptId.Value, line.SkuId.Value, 1)] }, metadata));
        var result = await service.DecideAsync(reviewer, id, 1, review.Binding, input, metadata);
        Assert.Equal("rejected", result["state"].AsString);
        Assert.Equal(result, await service.DecideAsync(reviewer, id, 1, review.Binding, input, metadata));
        Assert.Equal(result, await service.RecoverDecisionAsync(reviewer, id, metadata.IdempotencyKey));
        Assert.Equal(1, await data.Invoice.Count(D.Collection)); Assert.Equal(1, await data.Invoice.Rows("outboxEvents").CountDocumentsAsync(new BsonDocument("kind", D.Operation)));

        // What the buyer sees: the rejected state and the public explanation, never the private reviewer note.
        var shown = await service.ReadAsync(buyer, id);
        Assert.Equal(2, shown.Revision); Assert.Equal("rejected", shown.State);
        Assert.Equal(explanation, shown.Decision!.PublicExplanation); Assert.Empty(shown.Decision.Lines);
        Assert.DoesNotContain(metadata.Reason, JsonSerializer.Serialize(shown));
        var listed = Assert.Single((await service.ListAsync(buyer)).Items, item => item.Id.Value == id); Assert.Equal("rejected", listed.State);
        var outcome = await service.ReadTimelineOutcomeAsync(buyer, line.OrderId.Value, id);
        Assert.Equal("rejected", outcome.CaseState); Assert.Equal(explanation, outcome.PublicExplanation); Assert.Empty(outcome.Returns);
        Assert.DoesNotContain(metadata.Reason, JsonSerializer.Serialize(outcome));

        // A rejected case accepts no return and cannot be decided a second time.
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => service.ReadReturnsAsync(buyer, id));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => service.ReadReturnsAsync(reviewer, id, true));
        var reversal = new AfterSalesDecisionInput("authorize_return", "Pengembalian diizinkan", [new(line.ReceiptId.Value, line.SkuId.Value, 1)]);
        await Assert.ThrowsAsync<PersistenceConflictException>(() => service.DecideAsync(reviewer, id, 1, review.Binding, reversal, CatalogPriceTestData.Meta("rejection-reversal")));
        Assert.Equal("rejected", (await service.ReadAsync(buyer, id)).State);
        foreach (var table in tables) Assert.Equal(before[table], await Business(table));
    }
}
