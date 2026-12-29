using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform.Identity;
using S = UnitToko.Platform.Mongo.Migrations.StockSourceSetupSchemas;

namespace UnitToko.Platform.Mongo.Migrations;

/// <summary>J09 (migration 124): the second person's decision on a staged bank statement import. One row per import (unique
/// `importId`), written once and never changed. An import with no row here is awaiting a decision; only an approved import can be
/// the source of a new bank receipt or bank match. The import row itself is not changed by a decision.</summary>
internal static class BankStatementDecisionSchemas
{
    internal const string Collection = "bankStatementDecisions", Approve = "billing.bank-statement.approve", Reject = "billing.bank-statement.reject";
    internal static readonly (string Name, BsonDocument Key, bool Unique)[] Keys = [
        ("ux_bankStatementDecisions_import", new BsonDocument("importId", 1), true),
        ("ux_bankStatementDecisions_request", new BsonDocument { { "actorId", 1 }, { "requestKey", 1 } }, true)];

    internal static BsonDocument Validator()
    {
        var hash = PaymentSubmissionSchemas.Hash();
        var fields = new BsonDocument { { "_id", S.Number(1) }, { "schemaVersion", new BsonDocument { { "bsonType", "int" }, { "enum", new BsonArray { 1 } } } },
            { "importId", S.Number(1) }, { "scope", ReceivingAccountSchemas.Scope() }, { "decision", S.Choice("approved", "rejected") },
            { "importHash", hash }, { "stagedBy", S.Number(1) }, { "actorId", S.Number(1) }, { "actorGrantVersion", S.Number(1) },
            { "operation", S.Choice(Approve, Reject) }, { "requestKey", S.Text(128) }, { "bodyHash", hash }, { "snapshotHash", hash },
            { "recordedAt", new BsonDocument("bsonType", "date") }, { "fence", S.Number(0, long.MaxValue - 1) } };
        S.Metadata(fields);
        return new("$and", new BsonArray { new BsonDocument("$jsonSchema", S.Object(fields)), S.DateRange("recordedAt"),
            // The stager can never be the decider, even if a writer bypasses the service.
            new BsonDocument("$expr", new BsonDocument("$ne", new BsonArray { "$stagedBy", "$actorId" })),
            new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray { "$operation",
                new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$decision", "approved" }), Approve, Reject }) })) });
    }

    internal static async Task RequireStorageAsync(IMongoDatabase database, CancellationToken ct)
    {
        var definition = await AccountContactStorage.DefinitionAsync(database, Collection, ct);
        var indexes = definition is null ? [] : (await (await database.GetCollection<BsonDocument>(Collection).Indexes.ListAsync(ct)).ToListAsync(ct)).ToArray();
        if (definition is null || !AccountContactStorage.SafeDefinition(definition, Validator()) || !AccountContactStorage.SafeIndexes(indexes, Keys) ||
            Keys.Any(key => !indexes.Any(index => AccountContactStorage.Matches(index, key))))
            throw new UnitToko.Platform.Mongo.PersistenceConflictException("bank_statement_integrity_unavailable", "The complete statement provenance is unavailable");
    }
}
