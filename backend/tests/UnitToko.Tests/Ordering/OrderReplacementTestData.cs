using System.Security.Cryptography;
using UnitToko.Platform.Integrity;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Catalog;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Fulfillment;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Inventory;
using UnitToko.Modules.Ordering;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Catalog;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Inventory;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Procurement;

namespace UnitToko.Tests.Ordering;

/// <summary>J07: real order, finite dispatch, receipt, invoice and after-sales owners up to a resolution on one returned whole package.
/// Invoice policy admission is synthetic as in OrderSubstitutionInvoiceTests.</summary>
[SupportedOSPlatform("windows")]
internal static class OrderReplacementTestData
{
    internal sealed record Flow(GenuineFiniteDispatchTestData Data, AfterSalesCaseService Service, ActorContext Maker, long CaseId, long ReturnId, string ResolutionHash,
        InvoiceService Invoices, ActorContext Finance, ShipmentDocumentService Documents, ShipmentReceiptService Receipts);
    internal static readonly GrantScope Shop = CatalogAuthoringTestData.Shop;
    /// <summary>Production-like: a deployed API refuses to start without a provenance seal ring, so dispatches and receipts are sealed
    /// as they are written. Without it every read takes the full-proof fallback, which exceeds the 60 s transaction limit here.</summary>
    internal sealed class Seals : IDisposable {
        private readonly bool owns = ProvenanceSealRing.Current is null;
        internal Seals() { if (owns) ProvenanceSealRing.Configure(SealKeyRing.ForKeys("j07", new Dictionary<string, byte[]> { ["j07"] = RandomNumberGenerator.GetBytes(32) })); }
        public void Dispose() { if (owns) ProvenanceSealRing.Configure(null); }
    }
    private static readonly string[] Business = ["orders", "orderSuborders", "reservations", "shipments", "shipmentReceipts", "stockBalances", "lots", "movements",
        "journalEntries", InvoiceBson.Invoices, InvoiceBson.Allocations, "paymentDrafts", "payments", OrderStockSourceRecords.Heads, OrderStockSourceRecords.Transitions];

    internal static async Task SeedPeopleAsync(GenuineFiniteDispatchTestData data, params long[] users) {
        foreach (var user in users)
            if (!await data.Rows("personRecords").Find(new BsonDocument("_id", PersonTestData.PersonId(user))).AnyAsync())
                await PersonTestData.SeedDistinctPeopleAsync(data.Database, data.Clock, user);
    }
    internal static async Task<BsonDocument> SnapshotAsync(GenuineFiniteDispatchTestData data) {
        var snapshot = new BsonDocument();
        foreach (var name in Business) {
            var rows = await data.Rows(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync();
            foreach (var row in rows) { row.Remove("fence"); row.Remove("postingFence"); }
            snapshot.Add(name, new BsonArray(rows));
        }
        return snapshot;
    }
    // Order -> genuine dispatch of 8 packages -> receipt -> invoice -> case -> return of one whole package -> inspection -> resolution.
    // action null stops right after the buyer reports the problem (ReturnId 0, no resolution).
    internal static async Task<Flow> SetupAsync(MongoFixture fixture, string? action, string identity = "matched") {
        var prepared = await OrderSubstitutionTestData.CreateAsync(fixture, systemClock: false, includeCustomerMappings: true); var data = prepared.Data;
        try {
            await data.Base.AddGrantAsync(data.Dispatcher, 790401, Shop, [Permissions.ShipmentRead]);
            await data.Base.AddGrantAsync(data.Courier, 790402, new(GrantScopeKind.CourierAssignment, 100, ShopId: 101, ChannelId: 103), [Permissions.DeliveryEvidence]);
            await data.Base.AddGrantAsync(data.Buyer, 790403, CatalogAuthoringTestData.Audience, [Permissions.ReceiptAccept, Permissions.InvoiceRead, Permissions.CaseRead, Permissions.CaseRequest]);
            if (!await data.Rows("accountProfiles").Find(new BsonDocument("_id", data.Buyer.UserId)).AnyAsync())
                await data.Rows("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", data.Buyer.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                    { "displayName", "Synthetic J07 recipient" }, { "verifiedEmail", "j07-recipient@example.invalid" },
                    { "verifiedAt", data.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Clock.UtcNow.UtcDateTime } });
            var finance = await data.Base.AddActorAsync(790404, Shop, Permissions.InvoiceIssue, Permissions.InvoiceRead);
            var maker = await data.Base.AddActorAsync(790405, Shop, Permissions.CaseRead, Permissions.CaseManage, Permissions.StockReceive, Permissions.StockCount, Permissions.CreditRequest);
            await SeedPeopleAsync(data, data.Buyer.UserId, maker.UserId);
            var queries = new ShipmentQueryService(data.Database, data.Unit, data.Clock, data.Orders, data.Preparations);
            var documents = new ShipmentDocumentService(data.Database, data.Unit, new(data.Database), data.Clock, queries);
            var receipts = new ShipmentReceiptService(data.Database, data.Unit, new(data.Database), data.Clock, queries, documents);
            var admission = new ReplacementInvoicePolicy(data, finance); await admission.SeedAsync(new Money(24000m));
            var invoices = new InvoiceService(data.Database, data.Unit, new(data.Database), data.Clock, receipts, admission);
            var shipmentId = (await data.DispatchAsync(await data.PrepareDispatchAsync(8, "j07-preparation"), "j07-dispatch"))["shipmentId"].AsInt64;
            var document = await documents.IssueAsync(data.Dispatcher, shipmentId, 1, GenuineFiniteDispatchTestData.Meta("j07-document"));
            var challenge = await receipts.IssueChallengeAsync(data.Courier, shipmentId, document.Id.Value, data.Buyer.UserId, GenuineFiniteDispatchTestData.Meta("j07-challenge"));
            var review = await receipts.ReviewAsync(data.Buyer, challenge.Id.Value, challenge.Token!);
            var declarations = review.Lines.Select(line => new ReceiptLineDeclaration(line.SkuId, new(line.Packages, 0), new(0, 0), new(0, 0), null,
                long.Parse(line.LineRevision, CultureInfo.InvariantCulture))).ToImmutableArray();
            var receipt = await receipts.ConfirmAsync(data.Buyer, challenge.Id.Value, challenge.Token!, DeliveryReceiptPolicy.ConsentVersion, true, declarations,
                GenuineFiniteDispatchTestData.Meta("j07-receipt"));
            var selection = new[] { new InvoiceReceiptSelection(receipt.ShipmentId, receipt.Id) };
            var invoice = await invoices.IssueAsync(finance, selection, (await invoices.PreviewAsync(finance, selection)).Review, GenuineFiniteDispatchTestData.Meta("j07-invoice"));
            var service = new AfterSalesCaseService(data.Database, data.Unit, new(data.Database), data.Clock, invoices);
            var sale = await service.SourceAsync(data.Buyer, invoice.Id.Value); var line = sale.Lines.Single(item => item.SkuId.Value == data.SkuId);
            long units = line.BaseUnitsPerPackage;
            var caseId = (await service.RequestAsync(data.Buyer, new(sale.InvoiceId.Value, sale.Binding, "damaged", [new(line.ReceiptId.Value, line.SkuId.Value, units)]),
                GenuineFiniteDispatchTestData.Meta("j07-case")))["caseId"].AsInt64;
            if (action is null) return new(data, service, maker, caseId, 0, "", invoices, finance, documents, receipts);
            var decision = await service.ReadDecisionAsync(maker, caseId);
            await service.DecideAsync(maker, caseId, 1, decision.Binding, new("authorize_return", "Pengembalian untuk pemeriksaan kondisi", [new(line.ReceiptId.Value, line.SkuId.Value, units)]),
                GenuineFiniteDispatchTestData.Meta("j07-authorization"));
            var returns = await service.ReadReturnsAsync(maker, caseId, true);
            var returnId = (await service.ReceiveReturnAsync(maker, caseId, 0, returns.Binding, new("Diterima dalam karantina", [new(line.ReceiptId.Value, line.SkuId.Value, units, "opened")]),
                GenuineFiniteDispatchTestData.Meta("j07-intake")))["returnId"].AsInt64;
            var inspection = await service.ReadInspectionAsync(maker, caseId, returnId, true);
            await service.InspectReturnAsync(maker, caseId, returnId, 0, inspection.Binding, new("Barang telah diperiksa, kemasan terbuka",
                [new(line.ReceiptId.Value, line.SkuId.Value, units, identity, "opened", "Label produk sesuai SKU pada invoice", "LOT-TERLIHAT-PRIVAT")]), GenuineFiniteDispatchTestData.Meta("j07-inspection"));
            var resolution = await service.ReadResolutionAsync(maker, caseId, returnId, action);
            await service.RequestResolutionAsync(maker, caseId, returnId, 0, resolution.Binding, new(action, "Penyelesaian barang yang diperiksa"), GenuineFiniteDispatchTestData.Meta("j07-resolution"));
            var hash = (await data.Rows(ReturnResolutionRecords.Collection).Find(new BsonDocument("_id", returnId)).SingleAsync())["snapshotHash"].AsString;
            return new(data, service, maker, caseId, returnId, hash, invoices, finance, documents, receipts);
        } catch { await data.DisposeAsync(); throw; }
    }

    // The order holds every converted package; converting the released second carton through the real conversion owner gives
    // the replacement finite stock to reserve.
    internal static async Task ConvertSecondCartonAsync(GenuineFiniteDispatchTestData data) {
        var first = await data.Rows(PackConversionBson.Conversions).Find(new BsonDocument()).SingleAsync();
        var input = PackConversionBson.Input(first["input"]) with { Steps = 1 };
        // Publishing the source SKU advanced its revision, so the first rule is stale: review a current one the same way staff would.
        var reviewer = await data.Base.AddActorAsync(790452, ProcurementRequestTestData.Scope, Permissions.StockConvert); await SeedPeopleAsync(data, reviewer.UserId);
        var maker = await data.Base.AddActorAsync(790451, ProcurementRequestTestData.Scope, Permissions.StockConvert); await SeedPeopleAsync(data, maker.UserId);
        var old = PackConversionRuleBson.Input((await data.Rows(PackConversionRuleBson.Rules).Find(new BsonDocument("_id", input.RuleId)).SingleAsync())["input"].AsBsonDocument);
        async Task<BsonDocument> Sku(long id) => await data.Rows("skus").Find(new BsonDocument("_id", id)).SingleAsync();
        var source = await Sku(old.SourceSkuId); var destination = await Sku(old.DestinationSkuId);
        var terms = old with { SourceSkuRevision = source["revision"].AsInt64, SourceDefinitionId = source["currentDefinitionId"].AsInt64,
            DestinationSkuRevision = destination["revision"].AsInt64, DestinationDefinitionId = destination["currentDefinitionId"].AsInt64 };
        var rules = new PackConversionRuleService(data.Database, data.Unit, new(data.Database), data.Clock);
        var proposed = await rules.ProposeRuleAsync(maker, terms, (await rules.PreviewRuleAsync(maker, terms))["binding"].AsString, GenuineFiniteDispatchTestData.Meta("j07-second-rule"));
        var proposalId = proposed["proposalId"].AsInt64; var decision = await rules.PreviewDecisionAsync(reviewer, proposalId, PackConversionRuleDecision.Approve);
        var approved = await rules.DecideRuleAsync(reviewer, proposalId, 1, PackConversionRuleDecision.Approve, decision["binding"].AsString, GenuineFiniteDispatchTestData.Meta("j07-second-rule-approved"));
        input = input with { RuleId = approved["ruleId"].AsInt64, RuleVersion = 1 };
        var valuation = data.Stock.Valuation; var procurement = valuation.Inspection.Receiving.Procurement;
        var service = new PackConversionService(data.Database, data.Unit, new(data.Database), data.Clock, procurement.Catalog,
            valuation.Inspection.Receiving.Orders.Service, valuation.Sources, valuation.Service, data.Stock.NewService());
        var preview = await service.PreviewAsync(maker, input);
        await service.ExecuteAsync(maker, input, PackConversionBson.Expected(preview["expected"]), preview["binding"].AsString,
            GenuineFiniteDispatchTestData.Meta("j07-second-conversion"));
    }

    // Copy of the private OrderSubstitutionInvoiceTests.SyntheticInvoicePolicy: synthetic invoice admission only.
    private sealed class ReplacementInvoicePolicy(GenuineFiniteDispatchTestData data, ActorContext finance) : IInvoiceAdmissionReader, IInvoiceReleaseWriter
    {
        public Task BindPostedAsync(IClientSessionHandle tx, ActorContext actor, InvoiceTerms terms, BsonDocument invoice, CancellationToken ct) =>
            LegacyInvoiceRelease.AnchorAsync(data.Database, tx, invoice, ct);
        public void RequireCurrent(IClientSessionHandle tx, ActorContext actor, InvoiceTerms terms) { }
        private readonly ConcurrentDictionary<IClientSessionHandle, (long Transaction, BsonDocument Row)> captured = new();
        public IMongoDatabase Database => data.Database;
        private IMongoCollection<BsonDocument> Rows => data.Rows("fixtureR02InvoiceApproval");
        internal Task SeedAsync(Money tax) => Rows.InsertOneAsync(new BsonDocument { { "_id", 1L }, { "revision", 1L }, { "fence", 0L },
            { "approved", true }, { "expiresAt", data.Clock.UtcNow.AddMinutes(30).UtcDateTime }, { "tax", InvoiceBson.Money(tax) } });
        public async Task<InvoiceTerms> ReadAndFenceAsync(IClientSessionHandle tx, ActorContext actor, ImmutableArray<InvoiceReceiptSource> sources, DateOnly date, CancellationToken ct) {
            if (actor != finance || !tx.IsInTransaction) throw InvoicePolicy.Invalid();
            var row = await Rows.Find(tx, new BsonDocument("_id", 1L)).SingleAsync(ct);
            if (!row["approved"].AsBoolean || ShipmentReceiptRecords.Time(row["expiresAt"]) <= data.Clock.UtcNow) throw InvoicePolicy.Invalid();
            Assert.Single(sources); Assert.Single(sources[0].Snapshot["receipt"]["lines"].AsBsonArray);
            captured[tx] = (tx.WrappedCoreSession.CurrentTransaction.TransactionNumber, row.DeepClone().AsBsonDocument);
            return new(new(1, row["revision"].AsInt64), new(2, 1), new(3, 1), new(4, 1), new(5, 1), new(6, 1), "receipt",
                date, date, "issue_date", 14, "calendar_days", [], [], "half_even", "invoice_ar", "invoice_revenue", "invoice_tax", "invoice_charges",
                "Synthetic R02 invoice admission only; not operational policy approval", ShipmentReceiptRecords.Time(row["expiresAt"]),
                [.. sources.SelectMany(source => source.Snapshot["receipt"]["lines"].AsBsonArray.Select(line => new InvoiceApprovedLine(
                    source.Snapshot["receipt"]["id"].AsInt64, line["skuId"].AsInt64, InvoiceBson.Money(row["tax"]), new(0m), OrderLineBson.Revision(line))))]);
        }
        public async Task CompleteAsync(IClientSessionHandle tx, ActorContext actor, InvoiceTerms terms, CancellationToken ct) {
            if (actor != finance || !tx.IsInTransaction || !captured.TryGetValue(tx, out var held) ||
                held.Transaction != tx.WrappedCoreSession.CurrentTransaction.TransactionNumber || terms.Policy.Revision != held.Row["revision"].AsInt64 ||
                terms.ValidUntil <= data.Clock.UtcNow) throw InvoicePolicy.Invalid();
            if ((await Rows.UpdateOneAsync(tx, held.Row, Builders<BsonDocument>.Update.Inc("fence", 1L), cancellationToken: ct)).ModifiedCount != 1) throw InvoicePolicy.Invalid();
            held.Row["fence"] = checked(held.Row["fence"].AsInt64 + 1); captured[tx] = held;
        }
    }
}
