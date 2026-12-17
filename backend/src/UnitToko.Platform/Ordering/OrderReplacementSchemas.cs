using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo.Migrations;
using S = UnitToko.Platform.Mongo.Migrations.StockSourceSetupSchemas;

namespace UnitToko.Platform.Ordering;

/// <summary>Migration 124: one after-sales replacement decision per inspected return (`_id` = returnId). Staff approval writes it in
/// state `approved` with `confirmation` null; only the buyer's later confirmation may set `confirmation` and state `confirmed`.
/// The row carries no price, terms, invoice, credit or payment field: a replacement is settled by goods, never by money.</summary>
internal static class OrderReplacementSchemas
{
    internal const string Collection = "orderReplacementDecisions";
    internal static readonly (string Name, BsonDocument Key, bool Unique)[] Keys = [
        ("ux_order_replacement_key", new BsonDocument { { "actorId", 1 }, { "requestKey", 1 } }, true)];

    // Version 124 widens only the order stock-source transition kind; migration 114's contract
    // (OrderSubstitutionSchemas.StockSourceValidator) stays as it was for historical callers.
    internal static BsonDocument StockSourceValidator(string name) {
        var schema = OrderStockSourceSchemas.Validator(name);
        if (name == OrderStockSourceRecords.Transitions) schema["$jsonSchema"]["properties"]["sourceKind"]["enum"].AsBsonArray.Add("substitution").Add("replacement");
        return OrderLineageSchemas.Expand(schema);
    }

    internal static BsonDocument Validator() {
        var hash = PaymentSubmissionSchemas.Hash(); var date = new BsonDocument("bsonType", "date");
        BsonDocument Nullable(BsonDocument value) => new("anyOf", new BsonArray { value, new BsonDocument("bsonType", "null") });
        BsonDocument Ids(int max) => new() { { "bsonType", "array" }, { "minItems", 1 }, { "maxItems", max }, { "uniqueItems", true }, { "items", S.Number(1) } };
        var source = S.Object(new() { { "caseId", S.Number(1) }, { "returnId", S.Number(1) }, { "invoiceId", S.Number(1) }, { "invoiceHash", hash },
            { "resolutionHash", hash }, { "makerId", S.Number(1) }, { "requestedBy", S.Number(1) }, { "receiptIds", Ids(100) }, { "inspectedBaseUnits", S.Number(1) } });
        // Filled only by the buyer's confirmation (slice 2); the approval hash never covers it.
        var confirmation = S.Object(new() { { "actorId", S.Number(1) }, { "actorGrantVersion", S.Number(1) }, { "confirmedAt", date },
            { "requestKey", S.Text(128) }, { "bodyHash", hash }, { "expectedRevision", S.Number(1, 102) }, { "revision", S.Number(2, 103) },
            { "dispatchSequence", S.Number(0) }, { "reservationIds", Ids(100) },
            { "allocations", new BsonDocument { { "bsonType", "array" }, { "minItems", 1 }, { "maxItems", 100 },
                { "items", OrderLineageSchemas.Expand(OrderSubmissionSchemas.Allocation()) } } }, { "reason", S.Text(1000) }, { "correlationId", S.Text(128) },
            { "auditId", S.Number(1) }, { "confirmationHash", hash } });
        var fields = new BsonDocument { { "_id", S.Number(1) }, { "schemaVersion", new BsonDocument { { "bsonType", "int" }, { "enum", new BsonArray { 1 } } } },
            { "kind", S.Choice(OrderReplacementBson.Kind) }, { "state", S.Choice("approved", "confirmed") }, { "source", source },
            { "orderId", S.Number(1) }, { "suborderId", S.Number(1) }, { "orderSnapshot", hash }, { "createdBy", S.Number(1) },
            { "buyingOrganizationId", S.Number(1) }, { "branchId", S.Number(1) }, { "divisionId", Nullable(S.Number(1)) },
            { "fulfillmentOrganizationId", S.Number(1) }, { "shopId", S.Number(1) }, { "warehouseId", Nullable(S.Number(1)) }, { "channelId", S.Number(1) },
            { "skuId", S.Number(1) }, { "lineRevision", S.Number(0) }, { "definitionId", S.Number(1) }, { "baseUnitsPerPackage", S.Number(1) },
            { "packages", S.Number(1, 1000000) },
            { "people", new BsonDocument { { "bsonType", "array" }, { "minItems", 2 }, { "maxItems", 4 }, { "items", ReceivingAccountSchemas.Person() } } },
            { "actorId", S.Number(1) }, { "actorGrantVersion", S.Number(1) }, { "approvedAt", date }, { "requestKey", S.Text(128) },
            { "bodyHash", hash }, { "recordHash", hash }, { "confirmation", Nullable(confirmation) } };
        S.Metadata(fields);
        BsonDocument Eq(BsonValue left, BsonValue right) => new("$eq", new BsonArray { left, right });
        return new("$and", new BsonArray { new BsonDocument("$jsonSchema", S.Object(fields)), S.DateRange("approvedAt"),
            new BsonDocument("$expr", new BsonDocument("$and", new BsonArray { Eq("$_id", "$source.returnId"),
                Eq(Eq("$state", "approved"), Eq("$confirmation", BsonNull.Value)) })) });
    }

    internal static async Task RequireStorageAsync(IMongoDatabase database, CancellationToken ct) {
        var definition = await AccountContactStorage.DefinitionAsync(database, Collection, ct);
        var indexes = definition is null ? [] : (await (await database.GetCollection<BsonDocument>(Collection).Indexes.ListAsync(ct)).ToListAsync(ct)).ToArray();
        if (definition is null || !AccountContactStorage.SafeDefinition(definition, Validator()) || !AccountContactStorage.SafeIndexes(indexes, Keys) ||
            Keys.Any(key => !indexes.Any(index => AccountContactStorage.Matches(index, key)))) throw OrderReplacementBson.Unavailable();
    }
}
